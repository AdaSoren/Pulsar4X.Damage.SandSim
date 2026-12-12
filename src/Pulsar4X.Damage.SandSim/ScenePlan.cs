using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;
using SandSim.Core.Materials;
using PBond = Pulsar4X.Damage.Abstractions.BondKind;

namespace Pulsar4X.Damage.SandSim;

/// <summary>One <see cref="SceneBlock"/> of the plan slice and what became of it in the SandSim scene.</summary>
/// <param name="Index">Position in the slice's block list.</param>
/// <param name="Tag">SandSim component tag ("b&lt;index&gt;"); its component id is <see cref="ComponentId"/>.</param>
/// <param name="ComponentId">1-based SandSim component id, 0 when the block is not placed.</param>
/// <param name="Placed">False when the block is not in the SandSim scene (its slot was destroyed before, or it has no area).</param>
/// <param name="BondScale">Factor the block's bond strength is scaled by (profile strength, prior health).</param>
/// <param name="Stored">Loose stored goods (what a tank or hold holds): painted unbonded into the hollow of its slot's wall.</param>
public sealed record PlannedBlock(int Index, string Tag, int ComponentId, SceneBlock Block, SandSimMaterial Material, bool Placed,
    float BondScale, bool Stored)
{
    /// <summary>
    /// A contents block (cargo, fuel or crew, see <see cref="ScenePlan.IsContents"/>): simulated like any other block, but left out
    /// of its slot's structural health while the slot has a structural block on the grid.
    /// </summary>
    public bool Contents => ScenePlan.IsContents(Block.Contents);
}

/// <summary>
/// A <see cref="ShipScene"/>'s first (plan) slice turned into a SandSim <see cref="SceneSpec"/>: a grid round the ship with a
/// margin, one SandSim component per placed block, materials mapped by <see cref="MaterialMapper"/>.
/// Ship frame and SandSim world frame are the same (x fore, y port, metres); SandSim's +y is up, so port is up in its views.
/// </summary>
public sealed class ScenePlan
{
    public required SceneSpec Spec { get; init; }
    public required IReadOnlyList<PlannedBlock> Blocks { get; init; }
    public required double CellM { get; init; }
    public required double MarginM { get; init; }
    /// <summary>Bounding box of every block and the outline, ship frame.</summary>
    public required Rect2d ContentBoundsM { get; init; }
    /// <summary>Prior health per slot of the scene (1 when the prior state does not name it), 0..1.</summary>
    public required IReadOnlyDictionary<string, float> PriorBySlot { get; init; }
    public required string SliceId { get; init; }
    /// <summary>The scene's material profiles by key.</summary>
    public required IReadOnlyDictionary<string, MaterialProfile> Profiles { get; init; }
    /// <summary>The keys of <see cref="ShipScene.Materials"/> in the scene's order (replay keyframes index into it).</summary>
    public IReadOnlyList<string> MaterialKeys { get; init; } = Array.Empty<string>();
    public List<string> Notes { get; } = new();

    /// <summary>Slot ids of the scene in ordinal order.</summary>
    public IEnumerable<string> Slots => PriorBySlot.Keys.OrderBy(k => k, StringComparer.Ordinal);

    /// <summary>
    /// The slots a result reports, in ordinal order: every component slot, and the armour plates ("armor.&lt;edge&gt;[.&lt;piece&gt;]",
    /// slots all of whose blocks are <see cref="BlockContents.Armor"/>) that <see cref="SandSimOptions.ReportArmor"/> lets through,
    /// each under its own slot id. Pulsar applies the component slots and skips slot ids that are not components
    /// (DamageResultApplier), so armour damage reaches the result (replay viewer, logs) without a channel of its own.
    /// </summary>
    public required IReadOnlyList<string> ReportedSlots { get; init; }

    /// <summary>Slots all of whose blocks are armour plates.</summary>
    public required IReadOnlySet<string> ArmorSlots { get; init; }

    /// <summary>
    /// The default cell size when "sand.cellM" is not set: the scene's CellHintM, but no coarser than this, metres. 0.15 m puts the
    /// nose sensors of Pulsar's Xerxes and Tynan (0.18–0.22 m) on the grid (0.2 m misses the Tynan's) at about 1.5–2.5 s of wall
    /// time per hit on one thread; 0.1 m costs 5–12 s per hit.
    /// </summary>
    public const double DefaultMaxCellM = 0.15;

    /// <summary>
    /// The base cell size before sand.maxCells coarsens it: "sand.cellM" when set; otherwise the scene's CellHintM capped at
    /// <see cref="DefaultMaxCellM"/>. (Pulsar's hint is the ship's depth / 8, about 1 m on a destroyer, which leaves most small
    /// components with no cell at all.)
    /// </summary>
    public static double BaseCellM(ShipScene scene, SandSimOptions options)
    {
        if (options.CellM > 0) return options.CellM;
        double hint = scene.CellHintM > 0 && double.IsFinite(scene.CellHintM) ? scene.CellHintM : DefaultMaxCellM;
        return Math.Min(hint, DefaultMaxCellM);
    }

    /// <summary>
    /// Contents: <see cref="BlockContents.Cargo"/>, <see cref="BlockContents.Fuel"/> and <see cref="BlockContents.Crew"/>, what a
    /// component holds rather than what it is built of. Coolant is not contents: Pulsar's coolant zones are a coolant loop's pipework
    /// (stainless steel, copper, nickel) carrying the component's own mass, so they stay structural.
    /// </summary>
    public static bool IsContents(BlockContents contents) => contents is BlockContents.Cargo or BlockContents.Fuel or BlockContents.Crew;

    /// <summary>
    /// Builds the plan. Throws <see cref="ArgumentException"/> on a scene it cannot use (no slice, no blocks with area, bad numbers).
    /// </summary>
    public static ScenePlan Build(ShipScene scene, ShipDamageState? prior, SandSimOptions options, MaterialTable sandMaterials)
    {
        if (scene == null) throw new ArgumentException("scene is null");
        if (scene.Slices == null || scene.Slices.Count == 0 || scene.Slices[0] == null) throw new ArgumentException("scene has no slice");
        var slice = scene.Slices[0];
        var blocks = slice.Blocks ?? Array.Empty<SceneBlock>();
        var profiles = new Dictionary<string, MaterialProfile>(StringComparer.Ordinal);
        foreach (var m in scene.Materials ?? Array.Empty<MaterialProfile>())
            if (m?.Key != null) profiles[m.Key] = m;

        // Prior health by slot: what the state names (clamped), 1 for the rest; unknown slots in the state are ignored.
        var priorBySlot = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var b in blocks)
        {
            if (b == null || b.SlotId == null) continue;
            float h = 1f;
            if (prior?.HealthBySlot != null && prior.HealthBySlot.TryGetValue(b.SlotId, out float p))
                h = float.IsNaN(p) ? 1f : Math.Clamp(p, 0f, 1f);
            priorBySlot[b.SlotId] = h;
        }

        // The area to cover: every block with a usable box, the outline, and the slice rectangle.
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Grow(double x0, double y0, double x1, double y1)
        {
            if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1)) return;
            minX = Math.Min(minX, x0); minY = Math.Min(minY, y0); maxX = Math.Max(maxX, x1); maxY = Math.Max(maxY, y1);
        }
        foreach (var b in blocks)
            if (b != null && Usable(b.BoundsM)) Grow(b.BoundsM.X, b.BoundsM.Y, b.BoundsM.MaxX, b.BoundsM.MaxY);
        if (!(minX < maxX) || !(minY < maxY))
            throw new ArgumentException("the slice has no block with an area");
        foreach (var v in slice.ArmorOutlineM ?? Array.Empty<Vec2d>())
            Grow(v.X, v.Y, v.X, v.Y);
        if (slice.WidthM > 0 && slice.HeightM > 0 && double.IsFinite(slice.WidthM) && double.IsFinite(slice.HeightM))
            Grow(-slice.WidthM / 2, -slice.HeightM / 2, slice.WidthM / 2, slice.HeightM / 2);

        double cell = BaseCellM(scene, options);
        double margin = 0;
        int nx = 0, ny = 0;
        for (int guard = 0; guard < 64; guard++)
        {
            margin = options.MarginM > 0 ? options.MarginM : Math.Max(4 * cell, 1.0);
            nx = (int)Math.Ceiling((maxX - minX + 2 * margin) / cell - 1e-9);
            ny = (int)Math.Ceiling((maxY - minY + 2 * margin) / cell - 1e-9);
            if ((long)nx * ny <= options.MaxCells) break;
            cell *= Math.Sqrt((double)nx * ny / options.MaxCells) * 1.01;
        }
        if ((long)nx * ny > options.MaxCells) throw new ArgumentException("the ship does not fit in sand.maxCells");
        double originX = minX - margin, originY = minY - margin;
        // Centre the content in the whole-cell grid.
        originX -= (nx * cell - (maxX - minX + 2 * margin)) / 2;
        originY -= (ny * cell - (maxY - minY + 2 * margin)) / 2;

        var spec = new SceneSpec
        {
            Id = "pulsar:" + (scene.DesignId ?? "ship"),
            Description = $"Pulsar4X ship {scene.DesignId} (scene {scene.SceneHash})",
            WidthM = nx * cell,
            HeightM = ny * cell,
            CellSizeM = cell,
            OriginXM = originX,
            OriginYM = originY,
            Gravity = new GravitySpec { Kind = GravityKind.None },
            Exterior = "vacuum",
            DefaultTemperatureK = 293,
        };

        var planned = new List<PlannedBlock>();
        var opsByGroup = new List<(int Group, int Order, SceneOpSpec Op)>();
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (b == null) continue;
            profiles.TryGetValue(b.MaterialKey ?? "", out var profile);
            var mat = MaterialMapper.Map(b.MaterialKey, profile);
            bool stored = b.Bond == PBond.Loose && b.Contents is BlockContents.Fuel or BlockContents.Cargo or BlockContents.Coolant
                or BlockContents.Explosive or BlockContents.Empty;
            string tag = "b" + i.ToString(CultureInfo.InvariantCulture);
            float priorHealth = b.SlotId != null && priorBySlot.TryGetValue(b.SlotId, out float ph) ? ph : 1f;
            bool place = b.SlotId != null && priorHealth > 0 && Usable(b.BoundsM);
            var ops = place ? OpsFor(b, i, blocks, slice, mat, stored, tag, sandMaterials, cell) : new List<(int, SceneOpSpec)>();
            if (ops.Count == 0) place = false;

            float scale = 1f;
            int sandId = sandMaterials.IdOf(mat.Placed);
            if (options.StrengthFromProfile && !stored && sandId > 0)
                scale *= MaterialMapper.StrengthRatio(profile, sandMaterials[sandId].TensilePa);
            if (options.PriorWeakens && priorHealth < 1f)
                scale *= Math.Max(0.05f, priorHealth);

            int componentId = 0;
            if (place)
            {
                spec.Components.Add(new SceneComponentSpec { Tag = tag });
                componentId = spec.Components.Count;
                foreach (var (group, op) in ops)
                    opsByGroup.Add((group, opsByGroup.Count, op));
            }
            planned.Add(new PlannedBlock(i, tag, componentId, b, mat, place, scale, stored));
        }
        // Later ops overwrite earlier ones: solid parts, ring walls with their hollows, contents, box walls, armour last.
        foreach (var (_, _, op) in opsByGroup.OrderBy(o => o.Group).ThenBy(o => o.Order))
            spec.Ops.Add(op);

        var problems = spec.Validate();
        if (problems.Count > 0)
            throw new ArgumentException("the SandSim scene is not valid: " + string.Join("; ", problems.Take(5)));

        // Armour plates: slots all of whose blocks are armour. Reported per sand.reportArmor (auto: when no prior state is given,
        // or the prior state names the plate).
        var armorSlots = new HashSet<string>(
            priorBySlot.Keys.Where(slot => blocks.All(b => b == null || b.SlotId != slot || b.Contents == BlockContents.Armor)),
            StringComparer.Ordinal);
        bool ReportArmor(string slot) => options.ReportArmor ?? (prior?.HealthBySlot == null || prior.HealthBySlot.ContainsKey(slot));
        var reported = priorBySlot.Keys.Where(slot => !armorSlots.Contains(slot) || ReportArmor(slot))
            .OrderBy(k => k, StringComparer.Ordinal).ToList();

        var plan = new ScenePlan
        {
            ReportedSlots = reported,
            ArmorSlots = armorSlots,
            Spec = spec,
            Blocks = planned,
            CellM = cell,
            MarginM = margin,
            ContentBoundsM = new Rect2d(minX, minY, maxX - minX, maxY - minY),
            PriorBySlot = priorBySlot,
            SliceId = slice.SliceId ?? "plan",
            Profiles = profiles,
            MaterialKeys = (scene.Materials ?? Array.Empty<MaterialProfile>()).Select(m => m?.Key ?? "").ToList(),
        };
        int unplaced = planned.Count(p => !p.Placed && priorBySlot.GetValueOrDefault(p.Block.SlotId ?? "", 1f) > 0);
        if (unplaced > 0) plan.Notes.Add($"{unplaced} block(s) without area left out");
        if (scene.Slices.Count > 1) plan.Notes.Add($"only the first slice of {scene.Slices.Count} is used");
        return plan;
    }

    const int GroupSolid = 0, GroupRing = 1, GroupContents = 2, GroupShell = 3, GroupArmor = 4;

    static bool Usable(Rect2d r) => double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.Width) && double.IsFinite(r.Height)
                                     && r.Width > 0 && r.Height > 0;

    /// <summary>The SandSim ops for one block, each with its paint group.</summary>
    static List<(int Group, SceneOpSpec Op)> OpsFor(SceneBlock b, int index, IReadOnlyList<SceneBlock> all, SceneSlice slice,
        SandSimMaterial mat, bool stored, string tag, MaterialTable sandMaterials, double cellM)
    {
        var ops = new List<(int, SceneOpSpec)>();
        var r = b.BoundsM;
        string bond = stored ? "none"
            : b.Bond == PBond.Loose ? "free"
            : "structure"; // Welded and Bolted (Pass 1: bolted parts are bonded like structure)
        double? temperature = null;
        int id = sandMaterials.IdOf(mat.Placed);
        if (id > 0 && sandMaterials[id].PaintTemperatureK is float paintK)
            temperature = paintK; // cryogens (lox 90 K, lh2 20 K) and water are placed at their storage temperature
        SceneOpSpec Op(string kind) => new() { Op = kind, Component = tag, Material = mat.Placed, Bond = bond, TemperatureK = temperature, Label = b.SlotId };

        if (b.Contents == BlockContents.Armor)
        {
            var seg = ArmorSegment(b, slice.ArmorOutlineM);
            if (seg is { } s)
                foreach (var piece in SlantedPlate(s.A, s.B, Math.Max(b.ThicknessM, 1e-4), cellM))
                {
                    var op = Op("rect");
                    (op.XM, op.YM, op.WM, op.HM) = (piece.X, piece.Y, piece.Width, piece.Height);
                    ops.Add((GroupArmor, op));
                }
            else
            {
                var op = Op("rect");
                (op.XM, op.YM, op.WM, op.HM) = (r.X, r.Y, r.Width, r.Height);
                ops.Add((GroupArmor, op));
            }
            return ops;
        }

        if (stored)
        {
            // What a tank or hold holds fills the hollow of its slot's wall, not the wall itself.
            var wall = all.FirstOrDefault(o => o != null && !ReferenceEquals(o, b) && o.SlotId == b.SlotId
                                               && o.Shape is BlockShape.CircleShell or BlockShape.RectangleShell && Usable(o.BoundsM));
            if (wall is { Shape: BlockShape.CircleShell })
            {
                double rad = (wall.RadiusM > 0 ? wall.RadiusM : Math.Min(wall.BoundsM.Width, wall.BoundsM.Height) / 2) - Math.Max(0, wall.ThicknessM);
                if (rad <= 0) return ops;
                var op = Op("disc");
                (op.XM, op.YM, op.RadiusM) = (wall.BoundsM.Center.X, wall.BoundsM.Center.Y, rad);
                ops.Add((GroupContents, op));
                return ops;
            }
            var box = r;
            if (wall != null)
            {
                double t = Math.Max(0, wall.ThicknessM);
                var inner = new Rect2d(wall.BoundsM.X + t, wall.BoundsM.Y + t, wall.BoundsM.Width - 2 * t, wall.BoundsM.Height - 2 * t);
                double x0 = Math.Max(box.X, inner.X), y0 = Math.Max(box.Y, inner.Y);
                double x1 = Math.Min(box.MaxX, inner.MaxX), y1 = Math.Min(box.MaxY, inner.MaxY);
                if (!(x1 > x0) || !(y1 > y0)) return ops;
                box = new Rect2d(x0, y0, x1 - x0, y1 - y0);
            }
            if (b.Shape is BlockShape.Circle or BlockShape.CircleShell)
            {
                var op = Op("disc");
                (op.XM, op.YM, op.RadiusM) = (box.Center.X, box.Center.Y, Math.Min(box.Width, box.Height) / 2);
                ops.Add((GroupContents, op));
            }
            else
            {
                var op = Op("rect");
                (op.XM, op.YM, op.WM, op.HM) = (box.X, box.Y, box.Width, box.Height);
                ops.Add((GroupContents, op));
            }
            return ops;
        }

        switch (b.Shape)
        {
            case BlockShape.Circle:
            {
                var op = Op("disc");
                (op.XM, op.YM, op.RadiusM) = (r.Center.X, r.Center.Y, b.RadiusM > 0 ? b.RadiusM : Math.Min(r.Width, r.Height) / 2);
                ops.Add((GroupSolid, op));
                break;
            }
            case BlockShape.CircleShell:
            {
                double rad = b.RadiusM > 0 ? b.RadiusM : Math.Min(r.Width, r.Height) / 2;
                double t = b.ThicknessM > 0 ? b.ThicknessM : rad;
                var wall = Op("disc");
                (wall.XM, wall.YM, wall.RadiusM) = (r.Center.X, r.Center.Y, rad);
                ops.Add((GroupRing, wall));
                if (rad - t > 0)
                {
                    // The hollow: a vacuum disc (no component) painted over the inside of the wall.
                    var hollow = new SceneOpSpec { Op = "disc", Material = "vacuum", XM = r.Center.X, YM = r.Center.Y, RadiusM = rad - t, Label = b.SlotId + " hollow" };
                    ops.Add((GroupRing, hollow));
                }
                break;
            }
            case BlockShape.RectangleShell:
            {
                var op = Op(b.ThicknessM > 0 && 2 * b.ThicknessM < Math.Min(r.Width, r.Height) ? "shell" : "rect");
                (op.XM, op.YM, op.WM, op.HM) = (r.X, r.Y, r.Width, r.Height);
                if (op.Op == "shell") op.ThicknessM = b.ThicknessM;
                ops.Add((GroupShell, op));
                break;
            }
            default:
            {
                var op = Op("rect");
                (op.XM, op.YM, op.WM, op.HM) = (r.X, r.Y, r.Width, r.Height);
                ops.Add((GroupSolid, op));
                break;
            }
        }
        return ops;
    }

    /// <summary>
    /// For a slanted armour piece (its box is thicker than the plate both ways): the stretch of outline edge it covers, found by
    /// clipping each outline edge to the box. Null for a straight plate (the box is the plate) or when no edge crosses the box.
    /// </summary>
    internal static (Vec2d A, Vec2d B)? ArmorSegment(SceneBlock b, IReadOnlyList<Vec2d>? outline)
    {
        var r = b.BoundsM;
        double t = Math.Max(b.ThicknessM, 0);
        if (outline == null || outline.Count < 2 || Math.Min(r.Width, r.Height) <= t * 1.5 + 1e-9)
            return null;
        (Vec2d, Vec2d)? best = null;
        double bestLen = 0;
        for (int i = 0; i < outline.Count; i++)
        {
            var p = outline[i];
            var q = outline[(i + 1) % outline.Count];
            if (Clip(p, q, r, out var a, out var c))
            {
                double len = (c - a).Length;
                if (len > bestLen) { bestLen = len; best = (a, c); }
            }
        }
        return bestLen > 1e-9 ? best : null;
    }

    /// <summary>Liang–Barsky clip of segment p→q to rectangle r.</summary>
    static bool Clip(Vec2d p, Vec2d q, Rect2d r, out Vec2d a, out Vec2d b)
    {
        double t0 = 0, t1 = 1, dx = q.X - p.X, dy = q.Y - p.Y;
        a = b = default;
        bool Edge(double pp, double qq)
        {
            if (Math.Abs(pp) < 1e-15) return qq >= -1e-9;
            double t = qq / pp;
            if (pp < 0) { if (t > t1) return false; if (t > t0) t0 = t; }
            else { if (t < t0) return false; if (t < t1) t1 = t; }
            return true;
        }
        if (!Edge(-dx, p.X - r.X) || !Edge(dx, r.MaxX - p.X) || !Edge(-dy, p.Y - r.Y) || !Edge(dy, r.MaxY - p.Y)) return false;
        a = new Vec2d(p.X + t0 * dx, p.Y + t0 * dy);
        b = new Vec2d(p.X + t1 * dx, p.Y + t1 * dy);
        return t1 > t0;
    }

    /// <summary>
    /// A slanted plate t thick along a→b as a row of small boxes, one per step along the run's main axis, each as tall (or wide)
    /// as the plate's cut through that axis (t / cos), so the boxes hold the plate's area.
    /// </summary>
    internal static IEnumerable<Rect2d> SlantedPlate(Vec2d a, Vec2d b, double t, double cellM)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
        if (!(len > 0)) yield break;
        bool alongX = Math.Abs(dx) >= Math.Abs(dy);
        double run = alongX ? Math.Abs(dx) : Math.Abs(dy);
        double cut = t * len / run; // the plate's thickness measured across the main axis
        // One box per cell along the main axis: a cell keeps the share of the plate that crosses it.
        int n = Math.Clamp((int)Math.Ceiling(run / cellM - 1e-9), 1, 4096);
        double step = run / n;
        for (int k = 0; k < n; k++)
        {
            double f = (k + 0.5) / n;
            double cx = a.X + dx * f, cy = a.Y + dy * f;
            yield return alongX
                ? new Rect2d(cx - step / 2, cy - cut / 2, step, cut)
                : new Rect2d(cx - cut / 2, cy - step / 2, cut, step);
        }
    }
}
