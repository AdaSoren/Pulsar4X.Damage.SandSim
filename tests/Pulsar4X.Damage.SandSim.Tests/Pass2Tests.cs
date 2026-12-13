using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>Pass 2: finer default cells, only on-grid blocks judged, contents out of structural health, armour reported, replays.</summary>
[TestFixture]
public class Pass2Tests
{
    static DamageResult Run(SandSimDamageEngine engine, ShipScene scene, ShipDamageState? prior, DamageBudget? budget, params DamageEvent[] hits)
    {
        using var prepared = engine.PrepareScene(scene, prior);
        return engine.Resolve(prepared, TestScenes.Batch(hits), budget ?? DamageBudget.Unlimited);
    }

    static int Comp(SandSimDamageScene s, int index) => s.Plan!.Blocks.Single(b => b.Index == index).ComponentId;

    // ---------------------------------------------------------------- 1. blocks with no cells; the finer default cell size

    /// <summary>
    /// The conformance ship plus a slot "covered" whose small block is painted first and then overwritten by a later block of the
    /// slot "cover" (so it gets no cells), and a second block of "middle" (index 8) hidden the same way under the nose.
    /// </summary>
    static ShipScene WithHiddenBlocks()
    {
        var scene = TestScenes.Conformance("hidden-hash");
        var slice = scene.Slices[0];
        var blocks = new List<SceneBlock>
        {
            new("covered", BlockShape.Rectangle, new Rect2d(-3.5, 1.2, 0.4, 0.4), "parts", BondKind.Bolted, BlockContents.Electronics, 80),
            new("cover", BlockShape.Rectangle, new Rect2d(-3.7, 1.0, 0.8, 0.8), "parts", BondKind.Bolted, BlockContents.Machinery, 200),
        };
        blocks.AddRange(slice.Blocks);
        // a "middle" block entirely under the nose (the nose is painted after it): middle has 1000 kg on the grid and 5000 kg off it
        blocks.Insert(2, new SceneBlock("middle", BlockShape.Rectangle, new Rect2d(2.5, -0.5, 1, 1), "parts", BondKind.Bolted, BlockContents.Machinery, 5000));
        return scene with { Slices = new[] { slice with { Blocks = blocks } } };
    }

    [Test]
    public void ABlockWithNoCells_IsNotCountedAsUnharmed()
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(WithHiddenBlocks(), null);
        int hidden = Comp(s, 2), top = Comp(s, 4), bottom = Comp(s, 5);
        Assert.That(s.Plan!.Blocks.Single(b => b.Index == 2).Placed, Is.True);
        Assert.That(s.Simulated, Does.Not.Contain(hidden), "precondition: the nose overwrites the hidden middle block");
        Assert.That(s.Simulated, Does.Contain(top).And.Contain(bottom));

        s.ComponentHealth[top] = 0.5;
        s.ComponentHealth[bottom] = 0.5;
        var health = s.SlotHealthFromSim();
        Assert.That(health["middle"], Is.EqualTo(0.5f).Within(1e-6),
            "judged by its two blocks on the grid only, not (1000 × 0.5 + 5000 × 1) / 6000 = 0.917");
    }

    [Test]
    public void ASlotWithNoBlockOnTheGrid_KeepsItsPriorHealth()
    {
        var engine = TestScenes.Engine();
        var prior = TestScenes.Health(new Dictionary<string, float> { ["covered"] = 0.7f }, "hidden-hash");
        using var s = (SandSimDamageScene)engine.PrepareScene(WithHiddenBlocks(), prior);
        Assert.That(s.Simulated, Does.Not.Contain(Comp(s, 0)), "precondition: the cover overwrites the covered slot's only block");
        foreach (var id in s.ComponentHealth.Keys.ToList())
            s.ComponentHealth[id] = 0.1; // everything on the grid badly hurt
        var health = s.SlotHealthFromSim();
        Assert.That(health.ContainsKey("covered"), Is.False, "no verdict on a slot with nothing simulated (no division by zero)");
        Assert.That(health["cover"], Is.EqualTo(0.1f).Within(1e-6));

        // Through the engine: a hit through both leaves "covered" at its prior health and unreported.
        var hit = new KineticHit(new ImpactGeometry("plan", new Vec3d(-3.3, 100, 0), new Vec3d(0, -1, 0)), 5, new Vec3d(0, -20000, 0));
        var result = engine.Resolve(s, TestScenes.Batch(hit), DamageBudget.Unlimited);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        Assert.That(result.Components.Select(c => c.SlotId), Has.No.Member("covered"));
        Assert.That(s.SlotHealth["covered"], Is.EqualTo(0.7f));
    }

    [Test]
    public void ZeroMassBlocks_WeighEqually_AndAnEmptyGroupIsSafe()
    {
        var scene = TestScenes.Conformance("zero-mass");
        var slice = scene.Slices[0];
        var blocks = slice.Blocks.Select(b => b.SlotId == "middle" ? b with { MassKg = 0 } : b).ToList();
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(scene with { Slices = new[] { slice with { Blocks = blocks } } }, null);
        s.ComponentHealth[Comp(s, 1)] = 0.2;
        s.ComponentHealth[Comp(s, 2)] = 0.6;
        Assert.That(s.SlotHealthFromSim()["middle"], Is.EqualTo(0.4f).Within(1e-6));
        Assert.That(s.JudgedBlocks(Array.Empty<PlannedBlock>()), Is.Empty);
    }

    [Test]
    public void DefaultCellSize_IsTheHintCappedAt15cm_AndCellMStillOverrides()
    {
        var data = TestScenes.Engine().Data;
        ScenePlan Plan(ShipScene scene, Dictionary<string, string>? o = null) => ScenePlan.Build(scene, null, SandSimOptions.Parse(o, 1), data.Materials);
        Assert.That(ScenePlan.DefaultMaxCellM, Is.EqualTo(0.15));
        Assert.That(Plan(NoseSensorShip()).CellM, Is.EqualTo(0.15), "a ~1 m hint is capped");
        Assert.That(Plan(TestScenes.RealKeys()).CellM, Is.EqualTo(0.1), "a finer hint is kept");
        Assert.That(Plan(TestScenes.Conformance() with { CellHintM = double.NaN }).CellM, Is.EqualTo(0.15), "no usable hint");
        Assert.That(Plan(NoseSensorShip(), new() { ["sand.cellM"] = "0.9766" }).CellM, Is.EqualTo(0.9766), "an explicit cellM wins, coarser too");
        Assert.That(Plan(TestScenes.RealKeys(), new() { ["sand.cellM"] = "0.05" }).CellM, Is.EqualTo(0.05));
        var capped = Plan(NoseSensorShip(), new() { ["sand.maxCells"] = "5000" });
        Assert.That(capped.CellM, Is.GreaterThan(0.15), "still coarsened to sand.maxCells");
        Assert.That(capped.Spec.WidthCells * capped.Spec.HeightCells, Is.LessThanOrEqualTo(5000));
    }

    /// <summary>
    /// A 50 m × 15 m destroyer like Pulsar's Xerxes: 0.98 m CellHintM, big blocks, armour round the hull, and at the nose a sensor
    /// as Pulsar builds it (a 0.22 m shell round two 0.1 m blocks) behind the fore plate.
    /// </summary>
    static ShipScene NoseSensorShip()
    {
        var steel = new MaterialProfile("steel", 7900, 500, 16.3, 1673, 215e6, 505e6, 201, 0.6);
        var parts = new MaterialProfile("parts", 2000, 700, 50, 1200, 200e6, 300e6, 100, 0.3);
        const double t = 0.01;
        var blocks = new List<SceneBlock>
        {
            new("bridge", BlockShape.RectangleShell, new Rect2d(20, -1.5, 3, 3), "steel", BondKind.Welded, BlockContents.Structure, 560, 0.05),
            new("bridge", BlockShape.Rectangle, new Rect2d(20.5, -1, 2, 2), "parts", BondKind.Bolted, BlockContents.Electronics, 600),
            new("hold", BlockShape.RectangleShell, new Rect2d(-10, -4, 12, 8), "steel", BondKind.Welded, BlockContents.Structure, 2000, 0.05),
            // right behind the fore plate: at ~1 m cells the plate (painted last) takes the cell the sensor would have had
            new("sensor", BlockShape.RectangleShell, new Rect2d(24.75, -0.111, 0.222, 0.222), "steel", BondKind.Welded, BlockContents.Structure, 38, 0.011),
            new("sensor", BlockShape.Rectangle, new Rect2d(24.8, -0.09, 0.1, 0.177), "parts", BondKind.Bolted, BlockContents.Solid, 52),
            new("armor.0", BlockShape.Rectangle, new Rect2d(25 - t, -7.5, t, 15), "steel", BondKind.Welded, BlockContents.Armor, 100, t),
            new("armor.1", BlockShape.Rectangle, new Rect2d(-25, 7.5 - t, 50, t), "steel", BondKind.Welded, BlockContents.Armor, 300, t),
            new("armor.2", BlockShape.Rectangle, new Rect2d(-25, -7.5, t, 15), "steel", BondKind.Welded, BlockContents.Armor, 100, t),
            new("armor.3", BlockShape.Rectangle, new Rect2d(-25, -7.5, 50, t), "steel", BondKind.Welded, BlockContents.Armor, 300, t),
        };
        var outline = new[] { new Vec2d(25, 7.5), new Vec2d(-25, 7.5), new Vec2d(-25, -7.5), new Vec2d(25, -7.5) };
        var slice = new SceneSlice("plan", 50, 15, 7.8, outline, blocks);
        return new ShipScene("xerxes-like", 1, "nose-sensor", new[] { steel, parts }, new[] { slice }, 7.8 / 8);
    }

    [Test]
    public void TheFinerDefault_PutsTheNoseSensorOnTheGrid_WhichTheHintLeftOff()
    {
        IEnumerable<string> OnGrid(Dictionary<string, string>? options)
        {
            using var s = (SandSimDamageScene)TestScenes.Engine(options).PrepareScene(NoseSensorShip(), null);
            Assert.That(s.Error, Is.Null);
            return s.Plan!.Blocks.Where(b => s.Simulated.Contains(b.ComponentId)).Select(b => b.Block.SlotId).Distinct().ToList();
        }
        var coarse = OnGrid(new() { ["sand.cellM"] = (7.8 / 8).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.That(coarse, Has.No.Member("sensor"), "at Pulsar's ~1 m hint the sensor gets no cells");
        var fine = OnGrid(null);
        Assert.That(fine, Does.Contain("sensor"), "at the 0.15 m default the sensor is on the grid");

        // and a nose hit reaches it
        var hit = new KineticHit(new ImpactGeometry("plan", new Vec3d(100, 0, 0), new Vec3d(-1, 0, 0)), 10, new Vec3d(-20000, 0, 0));
        var result = Run(TestScenes.Engine(), NoseSensorShip(), null, null, hit);
        Assert.That(result.Components.Select(c => c.SlotId), Does.Contain("sensor"), result.Message);
    }

    // ---------------------------------------------------------------- 2. contents are not structure

    [Test]
    public void Contents_AreCargoFuelAndCrew_NotCoolant()
    {
        Assert.That(ScenePlan.IsContents(BlockContents.Cargo) && ScenePlan.IsContents(BlockContents.Fuel) && ScenePlan.IsContents(BlockContents.Crew), Is.True);
        foreach (var c in new[] { BlockContents.Coolant, BlockContents.Structure, BlockContents.Solid, BlockContents.Machinery, BlockContents.Electronics,
                     BlockContents.Explosive, BlockContents.Armor, BlockContents.Empty })
            Assert.That(ScenePlan.IsContents(c), Is.False, c.ToString());
    }

    [Test]
    public void Contents_StaySimulated_ButDoNotDiluteTheStructure()
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.RealKeys(), null);
        int wall = Comp(s, 0), lox = Comp(s, 1);
        Assert.That(s.Plan!.Blocks.Single(b => b.Index == 1).Contents, Is.True);
        Assert.That(s.Simulated, Does.Contain(lox), "the 3000 kg of LOX is still matter on the grid");
        Assert.That(s.Harness!.Components.Single(c => c.Id == lox).InitialCells, Is.GreaterThan(0));

        s.ComponentHealth[wall] = 0.5;
        Assert.That(s.SlotHealthFromSim()["tank"], Is.EqualTo(0.5f).Within(1e-6), "not (300 × 0.5 + 3000) / 3300 = 0.955");
        s.ComponentHealth[wall] = 1;
        s.ComponentHealth[lox] = 0.1;
        Assert.That(s.SlotHealthFromSim()["tank"], Is.EqualTo(1f), "losing contents is not structural damage");
    }

    [Test]
    public void ASlotOfContentsOnly_IsJudgedByItsContents()
    {
        // The conformance "tail" is a single fuel-tank wall block with BlockContents.Fuel.
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        s.ComponentHealth[Comp(s, 3)] = 0.4;
        Assert.That(s.SlotHealthFromSim()["tail"], Is.EqualTo(0.4f).Within(1e-6));
    }

    [Test]
    public void AHitThroughATank_ReportsTheWallsHealth()
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.RealKeys(), null);
        var hit = new KineticHit(new ImpactGeometry("plan", new Vec3d(-2, 100, 0), new Vec3d(0, -1, 0)), 2, new Vec3d(0, -20000, 0));
        var result = engine.Resolve(s, TestScenes.Batch(hit), DamageBudget.Unlimited);
        var tank = result.Components.Single(c => c.SlotId == "tank");
        Assert.That(tank.NewHealth, Is.LessThan(1f));
        float wall = (float)s.ComponentHealth[Comp(s, 0)];
        Assert.That(tank.NewHealth, Is.EqualTo(wall < 0.01f ? 0f : wall).Within(1e-6), "the wall alone, whatever the LOX did");
    }

    // ---------------------------------------------------------------- 3. armour

    [Test]
    public void ArmourPlates_AreReported_WhenDamaged()
    {
        var engine = TestScenes.Engine();
        var result = Run(engine, TestScenes.Conformance(), null, null, TestScenes.Slug(TestScenes.FromFore, 1));
        var plate = result.Components.SingleOrDefault(c => c.SlotId == "plate.fore");
        Assert.That(plate, Is.Not.Null, result.Message);
        Assert.That(plate!.PriorHealth, Is.EqualTo(1f));
        Assert.That(plate.NewHealth, Is.LessThan(1f));
        Assert.That(result.Components.Select(c => c.SlotId), Has.No.Member("plate.aft").And.No.Member("plate.port"), "only plates whose health changed");
        Assert.That(result.Components.Select(c => c.SlotId), Is.Unique);
    }

    [Test]
    public void ArmourPlates_RespectPriorHealth()
    {
        var engine = TestScenes.Engine();
        var prior = TestScenes.Health(new Dictionary<string, float> { ["plate.fore"] = 0.5f, ["nose"] = 1f });
        var result = Run(engine, TestScenes.Conformance(), prior, null, TestScenes.Slug(TestScenes.FromFore, 1));
        var plate = result.Components.Single(c => c.SlotId == "plate.fore");
        Assert.That(plate.PriorHealth, Is.EqualTo(0.5f));
        Assert.That(plate.NewHealth, Is.LessThan(0.5f));
    }

    [Test]
    public void ReportArmor_Auto_SkipsPlatesAPriorStateDoesNotName_TrueReportsThem_FalseNever()
    {
        // Pulsar's prior state names only its components.
        var prior = TestScenes.Health(new Dictionary<string, float> { ["nose"] = 1f, ["middle"] = 1f, ["tail"] = 1f });
        var hit = TestScenes.Slug(TestScenes.FromFore, 1);
        var auto = Run(TestScenes.Engine(), TestScenes.Conformance(), prior, null, hit);
        Assert.That(auto.Components.Select(c => c.SlotId), Has.No.Member("plate.fore"));
        Assert.That(auto.Components.Select(c => c.SlotId), Does.Contain("nose"));

        var always = Run(TestScenes.Engine(new() { ["sand.reportArmor"] = "true" }), TestScenes.Conformance(), prior, null, hit);
        Assert.That(always.Components.Select(c => c.SlotId), Does.Contain("plate.fore"));
        Assert.That(always.Components.Where(c => c.SlotId != "plate.fore"), Is.EqualTo(auto.Components), "reporting armour changes nothing else");

        var never = Run(TestScenes.Engine(new() { ["sand.reportArmor"] = "false" }), TestScenes.Conformance(), null, null, hit);
        Assert.That(never.Components.Select(c => c.SlotId), Has.No.Member("plate.fore"));
    }

    // ---------------------------------------------------------------- 4. replay

    static DamageBudget Replay(ReplayDetail detail, int maxFrames = 0, long maxBytes = 0) => new(Replay: new ReplayBudget(detail, maxFrames, maxBytes));

    [Test]
    public void ReplayCap_IsAdvertised()
    {
        Assert.That(SandSimDamageEngine.EngineInfo.Has(DamageCaps.Replay), Is.True);
    }

    [Test]
    public void NoReplay_UnlessAsked()
    {
        var engine = TestScenes.Engine();
        var hit = TestScenes.Slug(TestScenes.FromFore, 1);
        Assert.That(Run(engine, TestScenes.Conformance(), null, null, hit).Replay, Is.Null);
        Assert.That(Run(engine, TestScenes.Conformance(), null, Replay(ReplayDetail.None), hit).Replay, Is.Null);
        Assert.That(Run(engine, TestScenes.Conformance(), null, new DamageBudget(TimeSpan.FromSeconds(30)), hit).Replay, Is.Null);
    }

    [Test]
    public void FullReplay_FramesInOrder_EndAtTheReportedHealth_AndNeverRunAhead()
    {
        var engine = TestScenes.Engine();
        var result = Run(engine, TestScenes.Conformance(), null, Replay(ReplayDetail.Full), TestScenes.Slug(TestScenes.FromFore, 1));
        var r = result.Replay;
        Assert.That(r, Is.Not.Null, result.Message);
        var frames = r!.Frames;
        Assert.That(frames.Count, Is.GreaterThan(3));
        Assert.That(frames[0].TimeS, Is.EqualTo(0));
        Assert.That(frames[0].HealthBySlot, Is.Empty, "nothing has happened at 0");
        Assert.That(frames.Select(f => f.TimeS), Is.Ordered);

        // Playing the frames forward from the prior health ends at the reported health, and no slot ever rises.
        var health = new Dictionary<string, float>();
        foreach (var f in frames)
            foreach (var (slot, h) in f.HealthBySlot)
            {
                Assert.That(h, Is.LessThanOrEqualTo(health.GetValueOrDefault(slot, 1f) + 1e-6f), $"{slot} at {f.TimeS}");
                health[slot] = h;
            }
        foreach (var c in result.Components)
            Assert.That(health.GetValueOrDefault(c.SlotId, c.PriorHealth), Is.EqualTo(c.NewHealth).Within(1e-6), c.SlotId);
        Assert.That(health.Keys, Is.SubsetOf(result.Components.Select(c => c.SlotId)), "frames show only what the result reports");

        // Damage shows up no earlier than the impact.
        var impact = r.Moments.Single(m => m.Label.Contains("impact"));
        Assert.That(frames.Where(f => f.TimeS < impact.TimeS - 1e-12).SelectMany(f => f.HealthBySlot), Is.Empty);
        Assert.That(frames.Any(f => Math.Abs(f.TimeS - impact.TimeS) < 1e-12), Is.True, "the impact frame is kept");
        Assert.That(frames.SelectMany(f => f.Rays ?? Array.Empty<ReplayRay>()), Is.Not.Empty, "the projectile's steps");

        var track = r.Tracks.Single();
        Assert.That(track.Kind, Is.EqualTo("projectile"));
        Assert.That(track.TimesS, Is.Ordered);
        Assert.That(track.PositionsM[0].X, Is.GreaterThan(5), "starts fore of the ship");
        Assert.That(track.PositionsM.Select(p => p.X), Is.Ordered.Descending, "flies aft");

        Assert.That(r.Keyframes, Is.Not.Empty);
        Assert.That(r.Keyframes.Select(k => k.TimeS), Is.Ordered);
        int materials = TestScenes.Conformance().Materials.Count;
        foreach (var k in r.Keyframes)
        {
            Assert.That(k.SliceId, Is.EqualTo("plan"));
            Assert.That(k.CellMaterial, Has.Length.EqualTo(k.Columns * k.Rows));
            Assert.That(k.CellIntegrity, Has.Length.EqualTo(k.Columns * k.Rows));
            Assert.That(k.CellMaterial, Has.All.Matches<byte>(m => m == 255 || m < materials));
            Assert.That(k.CellIntegrity, Has.All.InRange(0f, 1f));
            Assert.That(k.BoundsM.X, Is.LessThan(-5));
            Assert.That(k.BoundsM.MaxX, Is.GreaterThan(5));
        }
        // the first keyframe: the steel plates (material 0) and the parts (1) are there, the space round the ship empty
        var first = r.Keyframes[0];
        Assert.That(first.CellMaterial, Does.Contain((byte)0).And.Contain((byte)1).And.Contain((byte)255));
        Assert.That(r.Keyframes[^1].CellIntegrity.Min(), Is.LessThan(first.CellIntegrity.Where((_, i) => first.CellMaterial[i] != 255).Min() + 1e-6f));
    }

    [Test]
    public void Keyframes_RunFromTheBottomRow_InShipCoordinates()
    {
        // WithHiddenBlocks has a "cover" block on the port side only (x -3.7..-2.9, y 1.0..1.8); starboard of it is empty.
        var r = Run(TestScenes.Engine(), WithHiddenBlocks(), null, Replay(ReplayDetail.Keyframes), TestScenes.Slug(TestScenes.FromFore, 1)).Replay!;
        var k = r.Keyframes[0];
        byte At(double x, double y)
        {
            int col = (int)Math.Floor((x - k.BoundsM.X) / (k.BoundsM.Width / k.Columns));
            int row = (int)Math.Floor((y - k.BoundsM.Y) / (k.BoundsM.Height / k.Rows));
            return k.CellMaterial[row * k.Columns + col];
        }
        Assert.That(At(-3.3, 1.4), Is.EqualTo((byte)1), "the cover's parts, port (+y)");
        Assert.That(At(-3.3, -1.4), Is.EqualTo(ReplayRecorder.EmptyCell), "nothing at the mirror image, starboard");
        Assert.That(At(-4.6, 0), Is.EqualTo(ReplayRecorder.EmptyCell), "inside the hull, aft of the tail");
        Assert.That(At(3, 0.5), Is.EqualTo((byte)1), "the nose");
        Assert.That(At(-5.6, 0), Is.EqualTo(ReplayRecorder.EmptyCell), "the margin aft of the ship");
    }

    [Test]
    public void Replay_DoesNotChangeTheResult()
    {
        var hits = new DamageEvent[] { TestScenes.Slug(TestScenes.FromFore, 2), TestScenes.Slug(TestScenes.FromPort, 0.5) };
        var plain = Run(TestScenes.Engine(), TestScenes.RealKeys(), null, null, hits);
        var full = Run(TestScenes.Engine(), TestScenes.RealKeys(), null, Replay(ReplayDetail.Full), hits);
        var keyframes = Run(TestScenes.Engine(), TestScenes.RealKeys(), null, Replay(ReplayDetail.Keyframes), hits);
        Assert.That(plain.Components, Is.Not.Empty);
        Assert.That(full.Components, Is.EqualTo(plain.Components));
        Assert.That(keyframes.Components, Is.EqualTo(plain.Components));
        Assert.That(full.Replay!.Moments.Count(m => m.Label.Contains("impact")), Is.EqualTo(2), "one impact per hit");
        Assert.That(full.Replay.Tracks, Has.Count.EqualTo(2));
        Assert.That(full.Replay.Frames.Select(f => f.TimeS), Is.Ordered);
    }

    [Test]
    public void ReplayDetail_MomentsAndKeyframes()
    {
        var hit = TestScenes.Slug(TestScenes.FromFore, 10);
        var moments = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Replay(ReplayDetail.Moments), hit).Replay!;
        Assert.That(moments.Moments, Is.Not.Empty);
        Assert.That(moments.Moments.Select(m => m.TimeS), Is.Ordered);
        Assert.That(moments.Frames, Is.Empty);
        Assert.That(moments.Keyframes, Is.Empty);
        Assert.That(moments.Tracks, Is.Empty);

        var sparse = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Replay(ReplayDetail.Keyframes), hit).Replay!;
        Assert.That(sparse.Frames, Is.Empty);
        Assert.That(sparse.Keyframes.Count, Is.InRange(2, ReplayRecorder.SparseKeyframes));
        Assert.That(sparse.Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public void ReplayBudgets_AreRespected()
    {
        var hit = TestScenes.Slug(TestScenes.FromFore, 1);
        var few = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Replay(ReplayDetail.Full, maxFrames: 5), hit).Replay!;
        Assert.That(few.Frames.Count, Is.InRange(3, 5));
        Assert.That(few.Keyframes.Count, Is.LessThanOrEqualTo(5));
        Assert.That(few.Tracks.Single().TimesS.Count, Is.LessThanOrEqualTo(5));
        var impact = few.Moments.Single(m => m.Label.Contains("impact"));
        Assert.That(few.Frames.Any(f => Math.Abs(f.TimeS - impact.TimeS) < 1e-12), Is.True, "thinning never drops the impact");
        Assert.That(few.Frames[0].TimeS, Is.EqualTo(0));
        Assert.That(few.Frames.Select(f => f.TimeS), Is.Ordered);

        var full = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Replay(ReplayDetail.Full), hit).Replay!;
        // the thinned frames still end at the same health
        Assert.That(few.Frames.SelectMany(f => f.HealthBySlot).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value),
            Is.EqualTo(full.Frames.SelectMany(f => f.HealthBySlot).GroupBy(kv => kv.Key).ToDictionary(g => g.Key, g => g.Last().Value)));

        const long maxBytes = 40_000;
        var small = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Replay(ReplayDetail.Full, maxBytes: maxBytes), hit).Replay!;
        long kfBytes = small.Keyframes.Sum(k => (long)k.CellMaterial.Length * ReplayRecorder.KeyframeCellBytes);
        Assert.That(kfBytes, Is.LessThanOrEqualTo(maxBytes));
        Assert.That(small.Keyframes, Is.Not.Empty, "downsampled to fit");
        Assert.That(small.Keyframes[0].Columns, Is.LessThan(full.Keyframes[0].Columns));
    }

    [Test]
    public void ThinIndices_KeepsTheMustHaves_AndSpreadsTheRest()
    {
        var keep = ReplayRecorder.ThinIndices(100, 10, new HashSet<int> { 0, 99, 37 });
        Assert.That(keep, Has.Count.EqualTo(10));
        Assert.That(keep, Is.Ordered.And.Unique);
        Assert.That(keep, Does.Contain(0).And.Contain(37).And.Contain(99));
        Assert.That(ReplayRecorder.ThinIndices(5, 10, new HashSet<int>()), Is.EqualTo(new[] { 0, 1, 2, 3, 4 }));
        Assert.That(ReplayRecorder.ThinIndices(50, 2, new HashSet<int> { 0, 20, 49 }), Is.EqualTo(new[] { 0, 20, 49 }), "must-haves beat the cap");
        Assert.That(ReplayRecorder.ThinIndices(0, 5, new HashSet<int> { 0 }), Is.Empty);
    }
}
