using System;
using System.Collections.Generic;
using System.Linq;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Materials;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// Builds a <see cref="DamageReplay"/> of one resolve from what SandSim records anyway. SandSim keeps frames of every event while it
/// steps it (component health, moving bodies and the overlays of a crop round the event, over a full-grid background taken at
/// launch); the recorder reads those frames after each hit, and the live overlays once at the end of each hit. It never steps,
/// paints or reads health through the harness, so recording cannot change the simulation or the damage result.
/// <list type="bullet">
/// <item>Frames (<see cref="ReplayDetail.Full"/>): a frame at 0 with nothing changed, one per SandSim frame (thinned evenly to the
/// budget; the frame at or just after each impact is always kept) carrying the slots whose health changed and the projectile's
/// step as a ray (a beam's line while its pulse is on), and a last frame at the end of the resolve carrying the health the result reports.</item>
/// <item>Keyframes (<see cref="ReplayDetail.Keyframes"/> and up): the slice's cell grid, downsampled when the grid is large. Sparse
/// (at most 8) for Keyframes, as many as the budget holds for Full. Per cell: the scene material (an index into
/// <see cref="ShipScene.Materials"/>, 255 when the cell holds no scene material: empty, gas, or debris of a SandSim material no
/// block uses), integrity (1 − SandSim's damage), and the layers of the SandSim workbench's Game view with Material alpha gas:
/// <see cref="ReplayKeyframe.CellPhase"/> (vacuum, solid, liquid or gas, from the cell's SandSim material and temperature as the
/// workbench decides it), <see cref="ReplayKeyframe.CellGas"/> (the amount of gas, 0..1: normalised pressure, or density where
/// there is no pressure, on the workbench's fixed ranges) and <see cref="ReplayKeyframe.CellColour"/> (the SandSim material's
/// colour, 0xRRGGBB, for every non-empty cell, so gas species, molten metal, vapour and debris show in their own colour).</item>
/// <item>Tracks (Keyframes and up): each hit's path, "hit&lt;k&gt;": a projectile's flight (kind "projectile"), a beam's line from
/// its origin across the ship over the pulse (kind "beam").</item>
/// <item>Moments (every detail): each impact, and each slot destroyed (time it first reads destroyed).</item>
/// </list>
/// Times are seconds from the start of the resolve.
/// </summary>
/// <summary>
/// Something a hit set off besides its own event, for the replay: an APHE round's burst (a moment, and a one-point track of kind
/// "blast") or one of its fragment slugs (a track of kind "fragment" following SandSim's body of event <paramref name="EventId"/>).
/// </summary>
/// <param name="SimTimeS">SandSim time it was launched, s.</param>
/// <param name="Moment">Label of the moment to add; null for none.</param>
/// <param name="EventId">SandSim event to follow (a fragment slug); null for a single point.</param>
/// <param name="Kind">Track kind.</param>
/// <param name="At">Where it starts.</param>
/// <param name="EnergyJ">Energy it carries into the slab, J.</param>
internal sealed record ReplayExtra(double SimTimeS, string? Moment, int? EventId, string Kind, Vec3d At, double EnergyJ = 0);

internal sealed class ReplayRecorder
{
    public const int DefaultMaxFrames = 240;
    /// <summary>
    /// Default size cap of one replay, 8 MiB: about nine full-resolution keyframes of a 0.15 m grid of a 50 m ship (Xerxes, 358 × 128
    /// cells at 14 bytes a cell). Pulsar's replay store keeps the last 50 hits, so this bounds it near 400 MB at worst.
    /// </summary>
    public const long DefaultMaxBytes = 8L << 20;
    /// <summary>
    /// Keyframes larger than this many cells are downsampled: 131,072 keeps the 0.15 m grids of ships up to ~90 m (Xerxes 45,824
    /// cells, Tynan 83,956) at full resolution; SandSim's largest default grid (250,000 cells) goes 2 × 2.
    /// </summary>
    public const int MaxKeyframeCells = 1 << 17;
    /// <summary>Bytes per keyframe cell: material 1, integrity 4, phase 1, gas 4, colour 4.</summary>
    public const int KeyframeCellBytes = 14;
    /// <summary>Keyframes kept at <see cref="ReplayDetail.Keyframes"/> detail.</summary>
    public const int SparseKeyframes = 8;
    public const byte EmptyCell = 255;

    // Rough sizes for the byte budget.
    const int FrameBytes = 48, SlotEntryBytes = 24, RayBytes = 64, MomentBytes = 48, TrackPointBytes = 32, KeyframeBytes = 96;

    readonly SandSimDamageScene _scene;
    readonly ScenePlan _plan;
    readonly SandSimHarness _harness;
    readonly ReplayDetail _detail;
    readonly int _maxFrames;
    readonly long _maxBytes;
    readonly double _destroyedBelow;
    readonly double _simStart;
    readonly string[] _slots;
    readonly Dictionary<string, int> _slotIndex = new(StringComparer.Ordinal);
    readonly float[] _start;
    readonly Dictionary<int, double> _componentStart;
    readonly byte[] _materialOfComponent;
    readonly Dictionary<int, byte> _materialOfSand = new();
    readonly int _keyframeCap, _keyframesPerHit;
    readonly int _factor;
    readonly ReplayCellPhase[] _basePhase;
    readonly (float Melt, float Boil)[] _thermal;
    readonly uint[] _colour;

    readonly List<Sample> _samples = new();
    readonly List<(ReplayKeyframe Keyframe, bool Must)> _keyframes = new();
    readonly List<ReplayTrack> _tracks = new();
    readonly List<ReplayMoment> _moments = new();
    float[] _last;

    sealed record Sample(double TimeS, float[] Health, int Hit, Vec2d? Projectile, double EnergyJ, ReplayRay? Ray = null)
    {
        public bool Impact { get; set; }
    }

    ReplayRecorder(SandSimDamageScene scene, ReplayBudget budget, double destroyedBelow, int hits, MaterialTable sandMaterials)
    {
        _scene = scene;
        _plan = scene.Plan!;
        _harness = scene.Harness!;
        _detail = budget.Detail;
        _maxFrames = budget.MaxFrames > 0 ? budget.MaxFrames : DefaultMaxFrames;
        _maxBytes = budget.MaxBytes > 0 ? budget.MaxBytes : DefaultMaxBytes;
        _destroyedBelow = destroyedBelow;
        _simStart = _harness.SimTime;
        _slots = _plan.ReportedSlots.ToArray();
        for (int i = 0; i < _slots.Length; i++) _slotIndex[_slots[i]] = i;
        _start = _slots.Select(s => scene.SlotHealth.GetValueOrDefault(s, 1f)).ToArray();
        _last = (float[])_start.Clone();
        _componentStart = new Dictionary<int, double>(scene.ComponentHealth);

        // SandSim materials as the workbench's Game view sees them: vacuum; gas mixtures and dust always gas; the rest by temperature
        // against their melting and boiling points; and their colours.
        int nMat = sandMaterials.Count;
        _basePhase = new ReplayCellPhase[nMat];
        _thermal = new (float, float)[nMat];
        _colour = new uint[nMat];
        for (int id = 0; id < nMat; id++)
        {
            var md = sandMaterials[id];
            _basePhase[id] = id == 0 || md.IsVacuum ? ReplayCellPhase.Vacuum
                : md.GasMixture != null || md.Particulate ? ReplayCellPhase.Gas
                : ReplayCellPhase.Solid;
            _thermal[id] = (md.MeltK, md.BoilK);
            uint rgb = md.ColorRgba >> 8;
            _colour[id] = rgb == 0 ? 0x010101u : rgb; // 0 means "no colour" to the viewer
        }

        // Cell material → index into the scene's materials: by the cell's component (its block's key), else by SandSim material.
        var indexOfKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _plan.MaterialKeys.Count && i < EmptyCell; i++)
            indexOfKey.TryAdd(_plan.MaterialKeys[i], i);
        int maxComp = _plan.Blocks.Count == 0 ? 0 : _plan.Blocks.Max(b => b.ComponentId);
        _materialOfComponent = new byte[maxComp + 1];
        Array.Fill(_materialOfComponent, EmptyCell);
        foreach (var b in _plan.Blocks)
        {
            if (b.ComponentId <= 0 || !indexOfKey.TryGetValue(b.Block.MaterialKey ?? "", out int index)) continue;
            _materialOfComponent[b.ComponentId] = (byte)index;
            int sandId = sandMaterials.IdOf(b.Material.Placed);
            if (sandId > 0) _materialOfSand.TryAdd(sandId, (byte)index);
        }

        // Keyframes: as many as fit in their share of the bytes (Full) or a sparse few (Keyframes), at a cell size that lets at
        // least two fit.
        var grid = _harness.Grid;
        if (_detail >= ReplayDetail.Keyframes && grid.Width > 0 && grid.Height > 0)
        {
            long share = _detail == ReplayDetail.Full ? _maxBytes * 3 / 4 : _maxBytes * 7 / 8;
            int wanted = Math.Min(_maxFrames, _detail == ReplayDetail.Full ? int.MaxValue : SparseKeyframes);
            int f = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)grid.CellCount / MaxKeyframeCells)));
            for (; f <= 64; f++)
            {
                long cells = (long)((grid.Width + f - 1) / f) * ((grid.Height + f - 1) / f);
                long fit = share / (cells * KeyframeCellBytes + KeyframeBytes);
                if (fit >= Math.Min(2, wanted)) { _keyframeCap = (int)Math.Min(wanted, fit); break; }
            }
            _factor = f;
            _keyframesPerHit = _keyframeCap <= 0 ? 0 : Math.Max(2, (int)Math.Ceiling(_keyframeCap / (double)Math.Max(1, hits)));
        }
    }

    /// <summary>A recorder when <paramref name="budget"/> asks for a replay, else null.</summary>
    public static ReplayRecorder? For(SandSimDamageScene scene, DamageBudget budget, double destroyedBelow, int hits, MaterialTable sandMaterials)
        => budget.Replay is { Detail: > ReplayDetail.None } replay && scene.Plan != null && scene.Harness != null
            ? new ReplayRecorder(scene, replay, destroyedBelow, hits, sandMaterials)
            : null;

    /// <summary>Reads what SandSim recorded of hit <paramref name="hit"/> (event <paramref name="eventId"/>, launched at <paramref name="startS"/>).</summary>
    /// <paramref name="ray"/> is drawn in every frame of the hit up to <paramref name="rayUntilS"/> after its launch (a beam's line).
    /// <paramref name="extras"/>: what else the hit launched (an APHE round's burst and fragment slugs), as moments and tracks.
    public void AfterHit(int hit, int eventId, double startS, EventSpec spec, ReplayRay? ray = null, double rayUntilS = 0,
        IReadOnlyList<ReplayExtra>? extras = null)
    {
        var sim = _harness.Sim;
        double now = _harness.SimTime;
        SimEvent? launched = sim.Events.FirstOrDefault(e => e.Id == eventId);

        // Every frame any event recorded during this hit (the hit's own and the contact events it set off), in time order.
        var frames = new List<EventFrame>();
        foreach (var ev in sim.Events)
            foreach (var f in ev.Frames)
                if (f.Time >= startS - 1e-12 && f.Time <= now + 1e-9)
                    frames.Add(f);
        frames.Sort((a, b) => a.Time.CompareTo(b.Time));

        int projectileId = -1;
        if (launched != null && launched.Frames.Count > 0)
            foreach (var b in launched.Frames[0].Bodies)
                if (b.EventId == eventId && b.Kind == BodyKind.Projectile) { projectileId = b.Id; break; }

        double? contact = launched != null && launched.ContactFrame >= 0 && launched.ContactFrame < launched.Frames.Count
            ? launched.Frames[launched.ContactFrame].Time : null;
        var health = new Dictionary<int, double>(_componentStart);
        var times = new List<double> { startS - _simStart };
        var points = new List<Vec3d> { StartOf(spec) };
        string trackKind = spec switch { LaserSpec => "beam", BlastSpec => "blast", _ => "projectile" };
        if (spec is LaserSpec && ray != null)
        {
            times.Add(startS - _simStart + rayUntilS);
            points.Add(ray.EndM);
        }
        int first = _samples.Count;
        foreach (var f in frames)
        {
            foreach (var h in f.Health)
            {
                if (!_scene.Simulated.Contains(h.ComponentId)) continue;
                double v = double.IsFinite(h.Health) ? Math.Clamp(h.Health, 0, 1) : 0;
                health[h.ComponentId] = health.TryGetValue(h.ComponentId, out double old) ? Math.Min(old, v) : v;
            }
            Vec2d? at = null;
            double energy = 0;
            foreach (var b in f.Bodies)
                if (b.Id == projectileId)
                {
                    at = new Vec2d(b.XM, b.YM);
                    energy = 0.5 * b.MassKg * (b.VxMs * b.VxMs + b.VyMs * b.VyMs);
                    break;
                }
            double t = Math.Min(f.Time, now) - _simStart;
            var beam = ray != null && f.Time <= startS + rayUntilS + 1e-12 ? ray : null;
            _samples.Add(new Sample(t, SlotHealth(health), hit, at, energy, beam));
            if (at is { } p && t > times[^1])
            {
                times.Add(t);
                points.Add(new Vec3d(p.X, p.Y, 0));
            }
        }

        // The impact: SandSim's contact frame, else the first frame with damage.
        int impact = -1;
        for (int i = first; i < _samples.Count && impact < 0; i++)
        {
            bool damaged = false;
            var prev = i > 0 ? _samples[i - 1].Health : _start;
            for (int s = 0; s < _slots.Length && !damaged; s++) damaged = _samples[i].Health[s] < prev[s];
            if (contact is { } c ? _samples[i].TimeS >= c - _simStart - 1e-12 : damaged) impact = i;
        }
        if (impact >= 0)
        {
            _samples[impact].Impact = true;
            _moments.Add(new ReplayMoment(_samples[impact].TimeS, $"hit {hit}: impact"));
        }

        // Extras: a burst is a moment (and a one-point "blast" track); a fragment slug is a track of its own.
        int fragment = 0;
        foreach (var x in extras ?? Array.Empty<ReplayExtra>())
        {
            double tx = Math.Min(x.SimTimeS, now) - _simStart;
            if (x.Moment != null)
                _moments.Add(new ReplayMoment(tx, x.Moment));
            if (_detail < ReplayDetail.Keyframes)
                continue;
            if (x.EventId is not int id)
            {
                _tracks.Add(new ReplayTrack($"hit{hit}.burst", x.Kind, new[] { tx }, new[] { x.At }));
                continue;
            }
            var ev = sim.Events.FirstOrDefault(e => e.Id == id);
            int bodyId = -1;
            if (ev != null && ev.Frames.Count > 0)
                foreach (var b in ev.Frames[0].Bodies)
                    if (b.EventId == id && b.Kind == BodyKind.Projectile) { bodyId = b.Id; break; }
            var ft = new List<double> { tx };
            var fp = new List<Vec3d> { x.At };
            foreach (var f in frames)
            {
                double t = Math.Min(f.Time, now) - _simStart;
                if (t <= ft[^1]) continue;
                foreach (var b in f.Bodies)
                    if (b.Id == bodyId)
                    {
                        ft.Add(t);
                        fp.Add(new Vec3d(b.XM, b.YM, 0));
                        break;
                    }
            }
            var (fT, fP) = Thin(ft, fp, _maxFrames);
            _tracks.Add(new ReplayTrack($"hit{hit}.{x.Kind}{fragment++}", x.Kind, fT, fP));
        }

        if (_detail >= ReplayDetail.Keyframes)
        {
            var (tt, pp) = Thin(times, points, _maxFrames);
            _tracks.Add(new ReplayTrack("hit" + hit, trackKind, tt, pp));
        }

        if (_keyframesPerHit > 0)
        {
            // Keyframes from the hit's own frames (its crop over the grid as it was at launch), then the live grid at the end.
            var own = launched?.Background?.Overlays is { } bg && bg.Length == Simulation.OverlayCount
                ? launched.Frames.Where(f => f.Time >= startS - 1e-12 && f.Time <= now + 1e-9).ToList()
                : new List<EventFrame>();
            var must = new HashSet<int>();
            if (own.Count > 0) must.Add(0);
            if (contact is { } ct)
            {
                int ci = own.FindIndex(f => f.Time >= ct - 1e-12);
                if (ci >= 0) must.Add(ci);
            }
            var pick = ThinIndices(own.Count, Math.Max(0, _keyframesPerHit - 1), must);
            int contactIndex = contact is { } c2 ? own.FindIndex(f => f.Time >= c2 - 1e-12) : -1;
            foreach (int i in pick)
            {
                var kf = Keyframe(own[i], launched!.Background!.Overlays);
                if (kf != null) _keyframes.Add((kf, i == contactIndex));
            }
            var end = LiveKeyframe(now - _simStart);
            if (end != null) _keyframes.Add((end, true));
        }
    }

    /// <summary>The replay of the resolve, ending at <paramref name="endS"/> with the health <paramref name="reported"/>.</summary>
    public DamageReplay Build(double endS, IReadOnlyList<ComponentDamage> reported)
    {
        var final = (float[])(_samples.Count > 0 ? _samples[^1].Health : _start).Clone();
        foreach (var c in reported)
            if (_slotIndex.TryGetValue(c.SlotId, out int i))
                final[i] = c.NewHealth;
        double end = Math.Max(endS, _samples.Count > 0 ? _samples[^1].TimeS : 0);

        // Moments: each slot destroyed, at the first sample that reads it destroyed (else at the end).
        var destroyedAt = new double?[_slots.Length];
        foreach (var s in _samples)
            for (int i = 0; i < _slots.Length; i++)
                if (destroyedAt[i] == null && _start[i] > 0 && s.Health[i] <= 0) destroyedAt[i] = s.TimeS;
        foreach (var c in reported)
            if (c.Destroyed && _slotIndex.TryGetValue(c.SlotId, out int i) && destroyedAt[i] == null && _start[i] > 0)
                destroyedAt[i] = end;
        var moments = new List<ReplayMoment>(_moments);
        for (int i = 0; i < _slots.Length; i++)
            if (destroyedAt[i] is double t)
                moments.Add(new ReplayMoment(t, $"{_slots[i]} destroyed", _slots[i]));
        moments.Sort((a, b) => a.TimeS.CompareTo(b.TimeS));
        if (_detail == ReplayDetail.Moments)
            return new DamageReplay(moments, Array.Empty<ReplayKeyframe>(), Array.Empty<ReplayFrame>(), Array.Empty<ReplayTrack>());

        long used = moments.Count * (long)MomentBytes + _tracks.Sum(t => (long)t.TimesS.Count * TrackPointBytes);

        // Keyframes: thinned evenly to the cap (first, impacts and last kept), in time order.
        var keyframes = new List<ReplayKeyframe>();
        if (_keyframes.Count > 0 && _keyframeCap > 0)
        {
            var ordered = _keyframes.Select((k, i) => (k.Keyframe, k.Must, i)).OrderBy(k => k.Keyframe.TimeS).ThenBy(k => k.i).ToList();
            // The cap comes from the byte budget, so must-haves never exceed it: the last (and the first when the cap allows two),
            // then the impacts in time order while room is left.
            var must = new HashSet<int> { ordered.Count - 1 };
            if (_keyframeCap >= 2) must.Add(0);
            for (int i = 0; i < ordered.Count && must.Count < _keyframeCap; i++) if (ordered[i].Must) must.Add(i);
            foreach (int i in ThinIndices(ordered.Count, _keyframeCap, must))
                keyframes.Add(ordered[i].Keyframe);
            used += keyframes.Sum(k => (long)k.CellMaterial.Length * KeyframeCellBytes + KeyframeBytes);
        }

        var frames = new List<ReplayFrame>();
        if (_detail == ReplayDetail.Full)
        {
            // Frames: 0 (nothing changed yet), the samples thinned evenly (impacts kept), the end (the reported health).
            var all = new List<Sample> { new(0, _start, -1, null, 0) };
            all.AddRange(_samples);
            all.Add(new Sample(end, final, -2, null, 0));
            var must = new HashSet<int> { 0, all.Count - 1 };
            for (int i = 0; i < all.Count; i++) if (all[i].Impact) must.Add(i);
            int cap = Math.Max(_maxFrames, must.Count);
            while (true)
            {
                frames = FramesOf(all, ThinIndices(all.Count, cap, must));
                long bytes = frames.Sum(f => FrameBytes + (long)f.HealthBySlot.Count * SlotEntryBytes + (f.Rays?.Count ?? 0) * RayBytes);
                if (used + bytes <= _maxBytes || cap <= must.Count) break;
                cap = Math.Max(must.Count, cap / 2);
            }
        }
        return new DamageReplay(moments, keyframes, frames, _tracks);
    }

    /// <summary>Frames of the kept samples: each with the slots changed since the last kept one, and the projectile's step as a ray.</summary>
    List<ReplayFrame> FramesOf(List<Sample> all, List<int> keep)
    {
        var frames = new List<ReplayFrame>(keep.Count);
        float[]? prev = null;
        Sample? prevSample = null;
        foreach (int i in keep)
        {
            var s = all[i];
            var changed = new Dictionary<string, float>(StringComparer.Ordinal);
            if (prev != null)
                for (int k = 0; k < _slots.Length; k++)
                    if (Math.Abs(s.Health[k] - prev[k]) > 1e-6f)
                        changed[_slots[k]] = s.Health[k];
            List<ReplayRay>? rays = null;
            if (s.Projectile is { } to && prevSample is { Projectile: { } from } && prevSample.Hit == s.Hit)
                rays = new List<ReplayRay> { new(new Vec3d(from.X, from.Y, 0), new Vec3d(to.X, to.Y, 0), s.EnergyJ) };
            else if (s.Ray != null)
                rays = new List<ReplayRay> { s.Ray };
            frames.Add(new ReplayFrame(s.TimeS, changed, rays));
            prev = s.Health;
            prevSample = s;
        }
        return frames;
    }

    /// <summary>Reported-slot health at this component health, the same way a result reports it (never above the last sample).</summary>
    float[] SlotHealth(Dictionary<int, double> health)
    {
        var now = _scene.SlotHealthFromSim(health);
        var h = new float[_slots.Length];
        for (int i = 0; i < _slots.Length; i++)
        {
            float before = _start[i];
            float after = Math.Min(Math.Min(before, _last[i]), now.GetValueOrDefault(_slots[i], before));
            if (after < _destroyedBelow || after <= 0) after = 0;
            h[i] = before <= 0 ? before : after;
        }
        _last = h;
        return h;
    }

    /// <summary>What a keyframe reads of one SandSim view cell.</summary>
    internal readonly record struct CellSample(float Mat, float Dmg, float Comp, float TempK, float PressurePa, float DensityKgM3);

    /// <summary>The overlays a keyframe reads, in <see cref="CellSample"/> order.</summary>
    static readonly OverlayKind[] KeyframeOverlays =
    {
        OverlayKind.Material, OverlayKind.Damage, OverlayKind.ComponentId, OverlayKind.Temperature, OverlayKind.Pressure, OverlayKind.Density,
    };

    /// <summary>A keyframe of a recorded frame: its crop pasted over the event's launch background.</summary>
    ReplayKeyframe? Keyframe(EventFrame f, float[][] background)
    {
        var grid = _harness.Grid;
        var slots = KeyframeOverlays.Select(Simulation.OverlaySlot).ToArray();
        var bg = slots.Select(k => k >= 0 && k < background.Length ? background[k] : null).ToArray();
        if (bg[0] == null || bg[1] == null || bg[2] == null || bg[0]!.Length < grid.CellCount) return null;
        bool crop = f.W > 0 && f.H > 0 && f.Overlays.Length == Simulation.OverlayCount
                    && f.Overlays[slots[0]] != null && f.Overlays[slots[1]] != null && f.Overlays[slots[2]] != null;
        float[]?[] fr = crop ? slots.Select(k => f.Overlays[k]).ToArray() : new float[]?[slots.Length];
        static float At(float[]? a, int i, float none) => a != null && i < a.Length ? a[i] : none;
        CellSample Cell(int x, int y)
        {
            float[]?[] src;
            int i;
            if (crop && x >= f.X0 && x < f.X0 + f.W && y >= f.Y0 && y < f.Y0 + f.H)
            {
                src = fr;
                i = (y - f.Y0) * f.W + (x - f.X0);
            }
            else
            {
                src = bg;
                i = y * grid.Width + x;
            }
            return new CellSample(At(src[0], i, 0), At(src[1], i, 0), At(src[2], i, 0), At(src[3], i, float.NaN), At(src[4], i, 0), At(src[5], i, 0));
        }
        return Build(f.Time - _simStart, grid, Cell);
    }

    /// <summary>A keyframe of the live grid (rendering only reads the world).</summary>
    ReplayKeyframe? LiveKeyframe(double timeS)
    {
        var grid = _harness.Grid;
        var layers = new float[KeyframeOverlays.Length][];
        for (int k = 0; k < layers.Length; k++)
        {
            layers[k] = new float[grid.CellCount];
            if (!_harness.ReadOverlay(KeyframeOverlays[k], layers[k]))
            {
                if (k < 3) return null;
                Array.Fill(layers[k], k == 3 ? float.NaN : 0f);
            }
        }
        return Build(timeS, grid, (x, y) =>
        {
            int i = y * grid.Width + x;
            return new CellSample(layers[0][i], layers[1][i], layers[2][i], layers[3][i], layers[4][i], layers[5][i]);
        });
    }

    /// <summary>
    /// The phase of one SandSim view cell the way the workbench's Game view decides it (MaterialPhaseTable.PhaseOf with a v2
    /// material table): an empty cell is gas when it holds gas above 1 Pa or 1e-4 kg/m³, else vacuum; a gas mixture (air) or
    /// dust is gas; any other material is solid below its melting point, liquid below its boiling point, gas above (solid when the
    /// cell has no temperature).
    /// </summary>
    internal ReplayCellPhase PhaseOf(in CellSample s)
    {
        int id = float.IsNaN(s.Mat) || s.Mat <= 0 ? 0 : (int)s.Mat;
        var b = id < _basePhase.Length ? _basePhase[id] : ReplayCellPhase.Solid;
        if (b == ReplayCellPhase.Vacuum)
            return IsGasPressure(s.PressurePa) || (float.IsFinite(s.DensityKgM3) && s.DensityKgM3 > GasDensityFloorKgM3)
                ? ReplayCellPhase.Gas : ReplayCellPhase.Vacuum;
        if (b == ReplayCellPhase.Gas || id >= _thermal.Length || !float.IsFinite(s.TempK))
            return b;
        var (melt, boil) = _thermal[id];
        return s.TempK < melt ? ReplayCellPhase.Solid : s.TempK < boil ? ReplayCellPhase.Liquid : ReplayCellPhase.Gas;
    }

    /// <summary>The workbench's gas floors (MaterialPhaseTable): an empty cell holds gas above these.</summary>
    internal const float GasPressureFloorPa = 1, GasDensityFloorKgM3 = 1e-4f;

    static bool IsGasPressure(float p) => float.IsFinite(p) && p > GasPressureFloorPa;

    /// <summary>
    /// The workbench's 0..1 amount of gas in a gas cell (CompositeViews.Render, Game view): the pressure on the Pressure overlay's
    /// fixed range (1 Pa .. 10 MPa, log) when the cell has gas pressure, else the density on the Density overlay's (0.01 ..
    /// 20,000 kg/m³, log).
    /// </summary>
    internal static float GasAmount(in CellSample s)
    {
        if (IsGasPressure(s.PressurePa))
        {
            var (min, max, log) = OverlayColorizer.DefaultRange(OverlayKind.Pressure);
            return (float)OverlayColorizer.Normalise(s.PressurePa, min, max, log);
        }
        if (float.IsFinite(s.DensityKgM3))
        {
            var (min, max, log) = OverlayColorizer.DefaultRange(OverlayKind.Density);
            return (float)OverlayColorizer.Normalise(s.DensityKgM3, min, max, log);
        }
        return 0;
    }

    /// <summary>0xRRGGBB of a SandSim material (never 0 for a real material); 0 for an id outside the table.</summary>
    internal uint ColourOf(int sandMaterial) => sandMaterial > 0 && sandMaterial < _colour.Length ? _colour[sandMaterial] : 0;

    /// <summary>
    /// The keyframe: rows from the bottom (row 0 is the <see cref="Rect2d.Y"/> row; SandSim's row 0 is the top). Each output cell
    /// covers <see cref="_factor"/>² grid cells. When any of them is condensed (solid or liquid): the most common scene material
    /// among those (255 if none is a scene material), the mean integrity of the condensed ones, and the phase and colour of the most
    /// common condensed SandSim material and phase, so a wall one cell thick stays visible. Otherwise, when any holds gas: gas, in the
    /// colour of the most common gas species. The gas amount is the mean over all the grid cells covered (0 for those without gas).
    /// </summary>
    ReplayKeyframe Build(double timeS, GridInfo grid, Func<int, int, CellSample> cell)
    {
        int f = _factor, cols = (grid.Width + f - 1) / f, rows = (grid.Height + f - 1) / f;
        int n = cols * rows;
        var materials = new byte[n];
        var integrity = new float[n];
        var phases = new byte[n];
        var gas = new float[n];
        var colours = new uint[n];
        var count = new Dictionary<byte, int>();
        var condensed = new Dictionary<(int Mat, ReplayCellPhase Phase), int>();
        var gases = new Dictionary<int, int>();
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                count.Clear();
                condensed.Clear();
                gases.Clear();
                double sum = 0, gasSum = 0;
                int solidN = 0, covered = 0;
                for (int dy = 0; dy < f; dy++)
                    for (int dx = 0; dx < f; dx++)
                    {
                        int x = c * f + dx, yUp = r * f + dy;
                        if (x >= grid.Width || yUp >= grid.Height) continue;
                        covered++;
                        var s = cell(x, grid.Height - 1 - yUp);
                        var ph = PhaseOf(s);
                        int mat = float.IsNaN(s.Mat) || s.Mat <= 0 ? 0 : (int)s.Mat;
                        if (ph == ReplayCellPhase.Gas)
                        {
                            gases[mat] = gases.GetValueOrDefault(mat) + 1;
                            gasSum += GasAmount(s);
                            continue;
                        }
                        if (ph == ReplayCellPhase.Vacuum) continue;
                        condensed[(mat, ph)] = condensed.GetValueOrDefault((mat, ph)) + 1;
                        sum += 1 - Math.Clamp(float.IsFinite(s.Dmg) ? s.Dmg : 1, 0, 1);
                        solidN++;
                        byte index = MaterialIndex(mat, (int)s.Comp);
                        if (index != EmptyCell) count[index] = count.GetValueOrDefault(index) + 1;
                    }
                int o = r * cols + c;
                materials[o] = EmptyCell;
                gas[o] = covered > 0 ? (float)(gasSum / covered) : 0;
                if (solidN > 0)
                {
                    byte best = EmptyCell;
                    int bestN = 0;
                    foreach (var (k, m) in count)
                        if (m > bestN || (m == bestN && k < best)) { best = k; bestN = m; }
                    materials[o] = best;
                    integrity[o] = (float)(sum / solidN);
                    var top = condensed.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Mat).ThenBy(kv => kv.Key.Phase).First().Key;
                    phases[o] = (byte)top.Phase;
                    colours[o] = ColourOf(top.Mat);
                }
                else if (gases.Count > 0)
                {
                    int top = gases.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                    phases[o] = (byte)ReplayCellPhase.Gas;
                    colours[o] = ColourOf(top);
                }
            }
        var bounds = new Rect2d(grid.OriginXM, grid.OriginYM, cols * f * grid.CellSizeM, rows * f * grid.CellSizeM);
        return new ReplayKeyframe(timeS, _plan.SliceId, bounds, cols, rows, materials, integrity)
        {
            CellPhase = phases,
            CellGas = gas,
            CellColour = colours,
        };
    }

    /// <summary>Where a hit's track starts: a projectile's start, a beam's origin.</summary>
    static Vec3d StartOf(EventSpec spec) => spec switch
    {
        ProjectileSpec p => new Vec3d(p.StartXM, p.StartYM, 0),
        LaserSpec l => new Vec3d(l.OriginXM, l.OriginYM, 0),
        BlastSpec b => new Vec3d(b.CenterXM, b.CenterYM, 0),
        _ => new Vec3d(0, 0, 0),
    };

    /// <summary>The end of a beam's drawn line: where its line leaves the ship's box (else its origin).</summary>
    internal static Vec2d BeamEnd(LaserSpec l, ScenePlan plan)
    {
        var o = new Vec2d(l.OriginXM, l.OriginYM);
        double a = l.DirectionDeg * Math.PI / 180;
        var d = new Vec2d(Math.Cos(a), Math.Sin(a));
        return KineticPlanner.RayBox(o, d, plan.ContentBoundsM, out _, out double tOut) && tOut > 0 ? o + d * tOut : o;
    }

    byte MaterialIndex(int sandMaterial, int component)
    {
        if (sandMaterial <= 0) return EmptyCell;
        if (component > 0 && component < _materialOfComponent.Length && _materialOfComponent[component] != EmptyCell)
            return _materialOfComponent[component];
        return _materialOfSand.TryGetValue(sandMaterial, out byte index) ? index : EmptyCell;
    }

    /// <summary>
    /// Up to <paramref name="cap"/> of <paramref name="n"/> indices, in order: every one of <paramref name="must"/> and the rest
    /// spread evenly over the whole range (first and last included).
    /// </summary>
    internal static List<int> ThinIndices(int n, int cap, ISet<int> must)
    {
        if (n <= 0) return new List<int>();
        if (n <= cap) return Enumerable.Range(0, n).ToList();
        var keep = new SortedSet<int>(must.Where(i => i >= 0 && i < n));
        int even = cap - keep.Count;
        if (even == 1) keep.Add(n - 1);
        else
            for (int j = 0; j < even; j++)
                keep.Add((int)Math.Round(j * (n - 1) / (double)(even - 1)));
        // Evenly spread picks can land on kept indices: fill up to the cap with the indices furthest from those kept.
        while (keep.Count < Math.Min(cap, n))
        {
            int bestI = -1, bestGap = -1, prev = -1;
            foreach (int k in keep.Append(n))
            {
                if (k - prev > 1 && k - prev > bestGap) { bestGap = k - prev; bestI = prev + (k - prev) / 2; }
                prev = k;
            }
            if (bestI < 0) break;
            keep.Add(bestI);
        }
        return keep.ToList();
    }

    static (List<double>, List<Vec3d>) Thin(List<double> times, List<Vec3d> points, int cap)
    {
        var keep = ThinIndices(times.Count, Math.Max(2, cap), new HashSet<int> { 0, times.Count - 1 });
        return (keep.Select(i => times[i]).ToList(), keep.Select(i => points[i]).ToList());
    }
}
