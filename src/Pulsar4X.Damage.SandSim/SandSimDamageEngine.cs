using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Native;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// Pulsar4X damage engine "sandsim": resolves hits on a ship by simulating them in SandSim, a 2D material simulation, on the
/// ship's plan slice. Loaded by Pulsar's plugin loader through its public parameterless constructor; Pulsar then calls
/// <see cref="Configure"/> once before anything else.
/// <para>Pass 1: kinetic hits only. Each hit is a projectile launched along its path in the plan; the world is stepped until the
/// hit has crossed the ship and settled (bounded by sand.maxEventSimS), then the health of every block is read back from
/// SandSim and combined per slot (mass-weighted over the slot's blocks that are on the grid, contents left out of a slot with
/// structure, times the prior health). Armour plates are reported under their own slot ids.</para>
/// <para>Pass 2: a replay (<see cref="DamageCaps.Replay"/>) when the budget asks for one, built by <see cref="ReplayRecorder"/>
/// from the frames SandSim records anyway.</para>
/// <para>Pass 3: beam hits (a SandSim laser pulse, <see cref="BeamPlanner"/>), in any mix with kinetic hits; keyframes carry the
/// phase, gas and colour layers of the workbench's Game view.</para>
/// <para>0.4.0 (SandSim 0e351fe): blasts (<see cref="DamageCaps.Blast"/>). A <see cref="BlastHit"/> becomes a SandSim blast
/// (<see cref="BlastPlanner"/>; a contact charge, HESH, spalls the hull plate's inner face), and a <see cref="KineticHit"/> with an
/// <see cref="KineticHit.InternalBurst"/> (APHE) is followed through the hull and goes off inside with its fragments
/// (<see cref="ApheTracker"/>, <see cref="InternalBurstPlanner"/>).</para>
/// <para>0.5.0 (SandSim ddc1f1e): SandSim records event frames only when a replay is asked for (same damage either way), "auto"
/// threads are capped at 6, and SandSim's own speed-ups (dust pass, gas finish).</para>
/// </summary>
public sealed class SandSimDamageEngine : IDamageEngine, IDamageEngineConfigurable
{
    public const string EngineId = "sandsim";

    /// <summary>The adapter version and the SandSim commit it was built against (claude-v2-c).</summary>
    public const string EngineVersion = "0.5.0+sandsim.ddc1f1e";

    /// <summary>
    /// What the engine does. Kinetic, beam and blast hits (including APHE rounds' internal bursts and HESH contact charges); starts
    /// from Pulsar's health; resolves off the calling thread; records replays.
    /// </summary>
    public const DamageCaps EngineCaps = DamageCaps.Kinetic | DamageCaps.Beam | DamageCaps.Blast | DamageCaps.PriorHealth | DamageCaps.Deferred
                                         | DamageCaps.Deterministic | DamageCaps.Replay;

    public static DamageEngineInfo EngineInfo { get; } = new(EngineId, EngineVersion, "SandSim (2D material simulation)", EngineCaps, DamageCost.Slow);

    public DamageEngineInfo Info => EngineInfo;

    /// <summary>The context Pulsar configured the engine with (<see cref="DamageEngineContext.Default"/> until then).</summary>
    public DamageEngineContext Context { get; private set; } = DamageEngineContext.Default;

    /// <summary>The options read from <see cref="Context"/>.</summary>
    public SandSimOptions Options { get; private set; } = SandSimOptions.Parse(null, 1);

    /// <summary>True once <see cref="Configure"/> has been called.</summary>
    public bool Configured { get; private set; }

    readonly object _dataLock = new();
    SimData? _data;

    /// <summary>Cheap: Pulsar makes a throwaway instance to read <see cref="Info"/>. SandSim's data is loaded on first use.</summary>
    public SandSimDamageEngine()
    {
    }

    public void Configure(DamageEngineContext context)
    {
        Context = context ?? DamageEngineContext.Default;
        Options = SandSimOptions.Parse(Context.Options, Context.ThreadCount);
        Configured = true;
        lock (_dataLock)
            _data = null;
        if (Options.Ignored.Count > 0)
            Log("ignored options: " + string.Join(", ", Options.Ignored));
        Log("configured: " + Options);
    }

    /// <summary>SandSim's material table and solver settings (the Data folder beside SandSim.Core.dll), with the options applied.</summary>
    public SimData Data
    {
        get
        {
            lock (_dataLock)
            {
                if (_data == null)
                {
                    var data = SimData.LoadDefault(dataDir: string.IsNullOrEmpty(Options.DataDir) ? null : Options.DataDir);
                    Options.ApplyTo(data.Config);
                    _data = data;
                    Log(NativeStatus());
                }
                return _data;
            }
        }
    }

    /// <summary>Whether SandSim's C core (libsandsim_c) loaded, for the log.</summary>
    public static string NativeStatus() => CNative.Available ? "C core: " + CNative.BuildInfo : "C core unavailable, C# kernels: " + CNative.Why;

    public IDamageScene PrepareScene(ShipScene scene, ShipDamageState? prior)
    {
        try
        {
            if (scene == null)
                return SandSimDamageScene.Failed("", "scene is null");
            var data = Data;
            var plan = ScenePlan.Build(scene, prior, Options, data.Materials);
            var prepared = SandSimDamageScene.Create(scene.SceneHash ?? "", plan, data, Options);
            foreach (string note in plan.Notes)
                Log($"scene {scene.SceneHash}: {note}");
            return prepared;
        }
        catch (Exception e)
        {
            // No exception reaches Pulsar: the scene carries the reason and its resolve fails (Pulsar then uses simple).
            Log($"scene {scene?.SceneHash} could not be built: {e.GetType().Name}: {e.Message}");
            return SandSimDamageScene.Failed(scene?.SceneHash, $"{e.GetType().Name}: {e.Message}");
        }
    }

    public DamageResult Resolve(IDamageScene scene, DamageBatch batch, DamageBudget budget)
        => ResolveCore(scene, batch, budget, CancellationToken.None);

    /// <summary>Resolves on a thread-pool thread. A cancelled token gives a <see cref="DamageStatus.Cancelled"/> result (never a faulted task).</summary>
    public Task<DamageResult> ResolveAsync(IDamageScene scene, DamageBatch batch, DamageBudget budget, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(DamageResult.Empty(EngineId, DamageStatus.Cancelled, "cancelled before it started"));
        return Task.Run(() => ResolveCore(scene, batch, budget, cancellationToken), CancellationToken.None);
    }

    /// <summary>The engine keeps nothing beyond the health Pulsar holds.</summary>
    public ShipDamageState? CaptureState(IDamageScene scene) => null;

    DamageResult ResolveCore(IDamageScene scene, DamageBatch batch, DamageBudget? budget, CancellationToken ct)
    {
        try
        {
            if (scene is not SandSimDamageScene s)
                return Fail("the scene was not prepared by the SandSim engine");
            if (s.Error != null)
                return Fail(s.Error);
            if (batch == null)
                return Fail("batch is null");
            lock (s.Gate)
            {
                if (s.Disposed || s.Harness == null || s.Plan == null)
                    return Fail("the scene is disposed");
                return Run(s, batch, budget ?? DamageBudget.Unlimited, ct);
            }
        }
        catch (Exception e)
        {
            Log($"resolve failed: {e.GetType().Name}: {e.Message}");
            return Fail($"{e.GetType().Name}: {e.Message}");
        }
    }

    DamageResult Run(SandSimDamageScene s, DamageBatch batch, DamageBudget budget, CancellationToken ct)
    {
        var harness = s.Harness!;
        var plan = s.Plan!;
        var data = Data;
        var clock = Stopwatch.StartNew();
        TimeSpan? limit = budget.MaxWallTime;
        if (Options.MaxWallS > 0)
        {
            var own = TimeSpan.FromSeconds(Options.MaxWallS);
            limit = limit == null || own < limit ? own : limit;
        }
        var notes = new List<string>();
        var events = batch.Events ?? Array.Empty<DamageEvent>();
        double simStart = harness.SimTime;
        int launched = 0;
        bool partial = false;
        var replay = ReplayRecorder.For(s, budget, Options.DestroyedBelow, events.Count, data.Materials);
        // 0.5.0: SandSim records event frames (crop renders, body states, a full-grid background per launch, replay snapshots)
        // only for the replay; without one it keeps only what the damage needs (the same health and state, see
        // SandSimHarness.RecordFrames).
        harness.RecordFrames = replay != null;

        for (int k = 0; k < events.Count && !partial; k++)
        {
            if (ct.IsCancellationRequested)
                return Cancelled();
            var e = events[k];
            EventSpec? spec;
            string? miss;
            double window;
            ReplayRay? ray = null;
            double rayUntilS = 0;
            InternalBurstSpec? burst = null;
            switch (e)
            {
                case KineticHit hit:
                {
                    MaterialProfile? projectile = hit.ProjectileMaterialKey != null && plan.Profiles.TryGetValue(hit.ProjectileMaterialKey, out var p) ? p : null;
                    var kp = KineticPlanner.Plan(hit, plan, data.Materials, Options.ProjectileMaterial, projectile, data.Config.SlabDepthM, k);
                    (spec, miss) = (kp.Spec, kp.Miss);
                    window = kp.CrossingS * 1.5 + Options.SettleS;
                    burst = hit.InternalBurst;
                    break;
                }
                case BeamHit beam:
                {
                    var bp = BeamPlanner.Plan(beam, plan, data.Config.SlabDepthM, Math.Min(Options.MaxBeamPulseS, Options.MaxEventSimS), k);
                    (spec, miss) = (bp.Spec, bp.Miss);
                    window = bp.PulseS + Options.SettleS;
                    if (bp.Spec is { } l)
                    {
                        var to = ReplayRecorder.BeamEnd(l, plan);
                        ray = new ReplayRay(new Vec3d(l.OriginXM, l.OriginYM, 0), new Vec3d(to.X, to.Y, 0), bp.SlabEnergyJ);
                        rayUntilS = bp.PulseS;
                    }
                    break;
                }
                case BlastHit blast:
                {
                    var bp = BlastPlanner.Plan(blast, plan, data.Config.SlabDepthM, k, s.FirstSolid);
                    (spec, miss) = (bp.Spec, bp.Miss);
                    window = Options.BlastWatchS + Options.SettleS;
                    if (bp.Spec is { } b)
                    {
                        // The replay draws the burst's line to the hull while it is watched.
                        ray = new ReplayRay(new Vec3d(b.CenterXM, b.CenterYM, 0), new Vec3d(bp.SurfaceM.X, bp.SurfaceM.Y, 0), bp.SlabEnergyJ);
                        rayUntilS = Options.BlastWatchS;
                    }
                    break;
                }
                default:
                    // Anything newer than this engine: not declared in EngineCaps, so Pulsar does not send it here.
                    notes.Add($"hit {k}: {e?.GetType().Name ?? "null"} is not supported, skipped");
                    continue;
            }
            if (spec == null)
            {
                notes.Add($"hit {k}: {miss}");
                continue;
            }
            double t0 = harness.SimTime;
            if (!harness.TryLaunchEvent(spec, out int eventId, out string? error))
            {
                notes.Add($"hit {k}: SandSim refused it: {error}");
                continue;
            }
            launched++;
            ApheTracker? aphe = null;
            if (burst != null && spec is ProjectileSpec penetrator)
            {
                aphe = ApheTracker.Start(harness.Sim, eventId, burst, penetrator, plan, s.FirstSolid);
                if (aphe == null)
                    notes.Add($"hit {k}: SandSim made no penetrator body to follow; the round's burst was dropped");
            }
            var extras = new List<ReplayExtra>();
            // Simulated-time cap of the current phase (an APHE burst starts a new one) and the end of the hit's own window.
            double capT = t0 + Options.MaxEventSimS;
            double windowEnd = t0 + Math.Min(Options.MaxEventSimS, window);
            while (true)
            {
                if (ct.IsCancellationRequested)
                    return Cancelled();
                if (limit != null && clock.Elapsed >= limit.Value)
                {
                    partial = true;
                    notes.Add($"wall-time budget {limit.Value.TotalMilliseconds:0} ms reached during hit {k}");
                    break;
                }
                double before = harness.SimTime;
                var step = harness.Step(aphe?.NextStep(before, Options.StepS) ?? Options.StepS);
                if (step.Status == StepStatus.Failed)
                    return Fail($"SandSim step failed during hit {k}: {harness.Sim.LastError}");
                double simT = harness.SimTime;
                string? why = aphe?.Observe(before);
                if (why == null && aphe is { Waiting: true } && simT >= capT - 1e-12)
                    why = "cap";
                if (why != null)
                {
                    FireBurst(harness, plan, data, aphe!, why, k, notes, extras);
                    // The burst gets its own watch and its own simulated-time cap.
                    capT = simT + Options.MaxEventSimS;
                    windowEnd = Math.Min(capT, Math.Max(windowEnd, simT + Options.BlastWatchS + Options.SettleS));
                }
                if (simT >= capT - 1e-12)
                    break;
                if (simT >= windowEnd - 1e-12 && aphe is not { Waiting: true } && !AnyActive(harness))
                    break;
            }
            if (aphe != null && !aphe.Fired && !partial)
                notes.Add(aphe.ContactS == null
                    ? $"hit {k}: the APHE round never touched the hull; its fuze did not arm (no burst)"
                    : $"hit {k}: the APHE round's burst did not happen");
            replay?.AfterHit(k, eventId, t0, spec, ray, rayUntilS, extras);
        }
        if (ct.IsCancellationRequested)
            return Cancelled();

        s.ReadHealth();
        var now = s.SlotHealthFromSim();
        var components = new List<ComponentDamage>();
        foreach (string slot in plan.ReportedSlots)
        {
            float before = s.SlotHealth.GetValueOrDefault(slot, 1f);
            float after = Math.Min(before, now.GetValueOrDefault(slot, before));
            bool destroyed = after < Options.DestroyedBelow || after <= 0;
            if (destroyed) after = 0;
            if (before <= 0 && after <= 0)
                continue; // gone before this batch
            if (Math.Abs(after - before) > 1e-6f || destroyed)
                components.Add(new ComponentDamage(slot, before, after, destroyed));
            s.SlotHealth[slot] = after;
        }

        var recorded = replay?.Build(harness.SimTime - simStart, components);
        string message = string.Create(CultureInfo.InvariantCulture,
            $"{launched}/{events.Count} hit(s) simulated, {(harness.SimTime - simStart) * 1000:0.###} ms sim in {clock.Elapsed.TotalMilliseconds:0} ms, {components.Count} slot(s) changed");
        if (recorded != null)
            message += string.Create(CultureInfo.InvariantCulture,
                $", replay {recorded.Frames.Count} frame(s) {recorded.Keyframes.Count} keyframe(s) {recorded.Moments.Count} moment(s)");
        if (notes.Count > 0)
            message += "; " + string.Join("; ", notes);
        Log($"ship {batch.ShipId}: {message}");
        return new DamageResult(partial ? DamageStatus.Partial : DamageStatus.Completed, EngineId, components,
            Array.Empty<Breach>(), Array.Empty<DebrisBody>(), Replay: recorded, Message: message);
    }

    /// <summary>
    /// Whether an event other than a blast is still pending or running. SandSim keeps a blast "running" for 50 ms of wall checks
    /// (its <c>BlastWatchS</c>); the engine steps a blast for <see cref="SandSimOptions.BlastWatchS"/> instead, and the blast's
    /// event carries on through the next hit's steps.
    /// </summary>
    static bool AnyActive(SandSimHarness harness)
    {
        foreach (var e in harness.Sim.Events)
            if (e.Active && e.Spec is not BlastSpec)
                return true;
        return false;
    }

    /// <summary>Launches an APHE round's burst (<see cref="InternalBurstPlanner"/>) where <paramref name="aphe"/> says it is.</summary>
    static void FireBurst(SandSimHarness harness, ScenePlan plan, SimData data, ApheTracker aphe, string why, int k, List<string> notes,
        List<ReplayExtra> extras)
    {
        aphe.MarkFired();
        double finest = plan.CellM / (1 << Math.Clamp(data.Config.MaxRung, 0, 20));
        var bp = InternalBurstPlanner.Plan(aphe.Burst, aphe.PositionM, aphe.VelocityMs, aphe.Line, plan.CellM, data.Config.SlabDepthM, finest, k);
        double now = harness.SimTime;
        var at = new Vec3d(aphe.PositionM.X, aphe.PositionM.Y, 0);
        string when = aphe.ContactS is double c
            ? string.Create(CultureInfo.InvariantCulture, $", {(now - c) * 1000:0.###} ms after contact")
            : "";
        extras.Add(new ReplayExtra(now, $"hit {k}: burst ({why}{when})", null, "blast", at, bp.SlabEnergyJ));
        if (bp.Blast != null && !harness.TryLaunchEvent(bp.Blast, out _, out string? error))
            notes.Add($"hit {k}: SandSim refused the burst: {error}");
        int fragments = 0, refused = 0;
        foreach (var f in bp.Fragments)
        {
            if (harness.TryLaunchEvent(f, out int id, out _))
            {
                fragments++;
                extras.Add(new ReplayExtra(now, null, id, "fragment", new Vec3d(f.StartXM, f.StartYM, 0), 0.5 * f.MassKg!.Value * f.SpeedMs * f.SpeedMs));
            }
            else
                refused++;
        }
        string refusedNote = refused > 0 ? $", {refused} refused" : "";
        notes.Add(string.Create(CultureInfo.InvariantCulture,
            $"hit {k}: burst ({why}{when}) at ({aphe.PositionM.X:0.##}, {aphe.PositionM.Y:0.##}) m, {bp.SlabEnergyJ:0.###e0} J and {fragments} fragment slug(s) in the slab{refusedNote}"));
    }

    static DamageResult Fail(string message) => DamageResult.Empty(EngineId, DamageStatus.Failed, message);

    static DamageResult Cancelled() => DamageResult.Empty(EngineId, DamageStatus.Cancelled, "cancelled");

    void Log(string line)
    {
        try
        {
            Context.Log?.Invoke("[sandsim] " + line);
        }
        catch
        {
            // a log sink that throws must not break a resolve
        }
    }
}
