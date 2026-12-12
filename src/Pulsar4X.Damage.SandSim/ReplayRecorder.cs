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
/// step as a ray, and a last frame at the end of the resolve carrying the health the result reports.</item>
/// <item>Keyframes (<see cref="ReplayDetail.Keyframes"/> and up): the slice's cell grid (materials as indices into
/// <see cref="ShipScene.Materials"/>, 255 empty; integrity 1 − SandSim's damage), downsampled when the grid is large. Sparse
/// (at most 8) for Keyframes, as many as the budget holds for Full.</item>
/// <item>Tracks (Keyframes and up): each projectile's path, "hit&lt;k&gt;", kind "projectile".</item>
/// <item>Moments (every detail): each impact, and each slot destroyed (time it first reads destroyed).</item>
/// </list>
/// Times are seconds from the start of the resolve.
/// </summary>
internal sealed class ReplayRecorder
{
    public const int DefaultMaxFrames = 240;
    /// <summary>Default size cap of one replay. Pulsar's replay store keeps the last 50 hits, so this bounds it near 100 MB.</summary>
    public const long DefaultMaxBytes = 2L << 20;
    /// <summary>Keyframes larger than this many cells are downsampled (a 0.15 m grid of a 50 m destroyer: 2 × 2 cells each).</summary>
    public const int MaxKeyframeCells = 1 << 14;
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

    readonly List<Sample> _samples = new();
    readonly List<(ReplayKeyframe Keyframe, bool Must)> _keyframes = new();
    readonly List<ReplayTrack> _tracks = new();
    readonly List<ReplayMoment> _moments = new();
    float[] _last;

    sealed record Sample(double TimeS, float[] Health, int Hit, Vec2d? Projectile, double EnergyJ)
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
                long fit = share / (cells * 5 + KeyframeBytes);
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
    public void AfterHit(int hit, int eventId, double startS, ProjectileSpec spec)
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
        var points = new List<Vec3d> { new(spec.StartXM, spec.StartYM, 0) };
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
            _samples.Add(new Sample(t, SlotHealth(health), hit, at, energy));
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

        if (_detail >= ReplayDetail.Keyframes)
        {
            var (tt, pp) = Thin(times, points, _maxFrames);
            _tracks.Add(new ReplayTrack("hit" + hit, "projectile", tt, pp));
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
            var must = new HashSet<int> { 0, ordered.Count - 1 };
            for (int i = 0; i < ordered.Count; i++) if (ordered[i].Must) must.Add(i);
            foreach (int i in ThinIndices(ordered.Count, _keyframeCap, must))
                keyframes.Add(ordered[i].Keyframe);
            used += keyframes.Sum(k => (long)k.CellMaterial.Length * 5 + KeyframeBytes);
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

    /// <summary>A keyframe of a recorded frame: its crop pasted over the event's launch background.</summary>
    ReplayKeyframe? Keyframe(EventFrame f, float[][] background)
    {
        var grid = _harness.Grid;
        int slotMat = Simulation.OverlaySlot(OverlayKind.Material), slotDmg = Simulation.OverlaySlot(OverlayKind.Damage),
            slotComp = Simulation.OverlaySlot(OverlayKind.ComponentId);
        float[]? bm = background[slotMat], bd = background[slotDmg], bc = background[slotComp];
        if (bm == null || bd == null || bc == null || bm.Length < grid.CellCount) return null;
        bool crop = f.W > 0 && f.H > 0 && f.Overlays.Length == Simulation.OverlayCount && f.Overlays[slotMat] != null
                    && f.Overlays[slotDmg] != null && f.Overlays[slotComp] != null;
        (float Mat, float Dmg, float Comp) Cell(int x, int y)
        {
            if (crop && x >= f.X0 && x < f.X0 + f.W && y >= f.Y0 && y < f.Y0 + f.H)
            {
                int j = (y - f.Y0) * f.W + (x - f.X0);
                return (f.Overlays[slotMat][j], f.Overlays[slotDmg][j], f.Overlays[slotComp][j]);
            }
            int i = y * grid.Width + x;
            return (bm[i], bd[i], bc[i]);
        }
        return Build(f.Time - _simStart, grid, Cell);
    }

    /// <summary>A keyframe of the live grid (rendering only reads the world).</summary>
    ReplayKeyframe? LiveKeyframe(double timeS)
    {
        var grid = _harness.Grid;
        var mat = new float[grid.CellCount];
        var dmg = new float[grid.CellCount];
        var comp = new float[grid.CellCount];
        if (!_harness.ReadOverlay(OverlayKind.Material, mat) || !_harness.ReadOverlay(OverlayKind.Damage, dmg)
            || !_harness.ReadOverlay(OverlayKind.ComponentId, comp))
            return null;
        return Build(timeS, grid, (x, y) => (mat[y * grid.Width + x], dmg[y * grid.Width + x], comp[y * grid.Width + x]));
    }

    /// <summary>
    /// The keyframe: rows from the bottom (row 0 is the <see cref="Rect2d.Y"/> row; SandSim's row 0 is the top), each output cell
    /// the most common material of its <see cref="_factor"/>² grid cells and the mean integrity of the filled ones.
    /// </summary>
    ReplayKeyframe Build(double timeS, GridInfo grid, Func<int, int, (float Mat, float Dmg, float Comp)> cell)
    {
        int f = _factor, cols = (grid.Width + f - 1) / f, rows = (grid.Height + f - 1) / f;
        var materials = new byte[cols * rows];
        var integrity = new float[cols * rows];
        var count = new Dictionary<byte, int>();
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                count.Clear();
                double sum = 0;
                int filled = 0;
                for (int dy = 0; dy < f; dy++)
                    for (int dx = 0; dx < f; dx++)
                    {
                        int x = c * f + dx, yUp = r * f + dy;
                        if (x >= grid.Width || yUp >= grid.Height) continue;
                        var (m, d, comp) = cell(x, grid.Height - 1 - yUp);
                        byte index = MaterialIndex((int)m, (int)comp);
                        if (index == EmptyCell) continue;
                        count[index] = count.GetValueOrDefault(index) + 1;
                        sum += 1 - Math.Clamp(float.IsFinite(d) ? d : 1, 0, 1);
                        filled++;
                    }
                int o = r * cols + c;
                if (filled == 0) { materials[o] = EmptyCell; integrity[o] = 0; continue; }
                byte best = EmptyCell;
                int bestN = 0;
                foreach (var (k, n) in count)
                    if (n > bestN || (n == bestN && k < best)) { best = k; bestN = n; }
                materials[o] = best;
                integrity[o] = (float)(sum / filled);
            }
        var bounds = new Rect2d(grid.OriginXM, grid.OriginYM, cols * f * grid.CellSizeM, rows * f * grid.CellSizeM);
        return new ReplayKeyframe(timeS, _plan.SliceId, bounds, cols, rows, materials, integrity);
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
