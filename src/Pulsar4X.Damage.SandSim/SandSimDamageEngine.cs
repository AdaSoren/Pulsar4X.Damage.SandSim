using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Pulsar4X.Damage.Abstractions;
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
/// phase, gas and colour layers of the workbench's Game view. Blast hits are not declared (<see cref="DamageCaps.Blast"/>), so Pulsar
/// resolves them with its simple engine: SandSim's blast deposits detonation gas that its zero-G exterior sink sweeps away outside
/// the hull, and its panel check did not load the plan's walls even for a burst inside the hull (see the README).</para>
/// </summary>
public sealed class SandSimDamageEngine : IDamageEngine, IDamageEngineConfigurable
{
    public const string EngineId = "sandsim";

    /// <summary>The adapter version and the SandSim commit it was built against (claude-v2-c).</summary>
    public const string EngineVersion = "0.3.0+sandsim.1c85ab4";

    /// <summary>What the engine does. Kinetic and beam hits (not blasts); starts from Pulsar's health; resolves off the calling thread; records replays.</summary>
    public const DamageCaps EngineCaps = DamageCaps.Kinetic | DamageCaps.Beam | DamageCaps.PriorHealth | DamageCaps.Deferred | DamageCaps.Deterministic
                                         | DamageCaps.Replay;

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
            switch (e)
            {
                case KineticHit hit:
                {
                    MaterialProfile? projectile = hit.ProjectileMaterialKey != null && plan.Profiles.TryGetValue(hit.ProjectileMaterialKey, out var p) ? p : null;
                    var kp = KineticPlanner.Plan(hit, plan, data.Materials, Options.ProjectileMaterial, projectile, data.Config.SlabDepthM, k);
                    (spec, miss) = (kp.Spec, kp.Miss);
                    window = kp.CrossingS * 1.5 + Options.SettleS;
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
                default:
                    // BlastHit and anything newer: not declared in EngineCaps, so Pulsar does not send them here.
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
            window = Math.Min(Options.MaxEventSimS, window);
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
                var step = harness.Step(Options.StepS);
                if (step.Status == StepStatus.Failed)
                    return Fail($"SandSim step failed during hit {k}: {harness.Sim.LastError}");
                double elapsed = harness.SimTime - t0;
                if (elapsed >= Options.MaxEventSimS - 1e-12)
                    break;
                if (elapsed >= window - 1e-12 && !AnyActive(harness))
                    break;
            }
            replay?.AfterHit(k, eventId, t0, spec, ray, rayUntilS);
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

    static bool AnyActive(ISimHarness harness)
    {
        foreach (var e in harness.Events)
            if (e.State is EventState.Pending or EventState.Running)
                return true;
        return false;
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
