using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim.Tests;

[TestFixture]
public class ScenePlanTests
{
    static readonly SimData Data = SimData.LoadDefault();

    static ScenePlan Plan(ShipScene scene, ShipDamageState? prior = null, Dictionary<string, string>? options = null)
        => ScenePlan.Build(scene, prior, SandSimOptions.Parse(options, 1), Data.Materials);

    [Test]
    public void ConformanceShip_EveryBlockIsAComponent_OnAGridRoundTheShip()
    {
        var plan = Plan(TestScenes.Conformance());
        Assert.That(plan.CellM, Is.EqualTo(0.15), "CellHintM 0.25, capped at the 0.15 m default");
        Assert.That(plan.MarginM, Is.EqualTo(1.0));
        Assert.That(plan.Blocks, Has.Count.EqualTo(8));
        Assert.That(plan.Blocks, Has.All.Matches<PlannedBlock>(b => b.Placed && b.ComponentId > 0));
        Assert.That(plan.Spec.Components.Select(c => c.Tag), Is.EqualTo(Enumerable.Range(0, 8).Select(i => "b" + i)));
        Assert.That(plan.Spec.Validate(), Is.Empty);
        Assert.That(plan.Spec.OriginXM, Is.LessThanOrEqualTo(-5 - 1.0 + 1e-9));
        Assert.That(plan.Spec.OriginXM + plan.Spec.WidthM, Is.GreaterThanOrEqualTo(5 + 1.0 - 1e-9));
        Assert.That(plan.Spec.OriginYM, Is.LessThanOrEqualTo(-2 - 1.0 + 1e-9));
        Assert.That(plan.Spec.OriginYM + plan.Spec.HeightM, Is.GreaterThanOrEqualTo(2 + 1.0 - 1e-9));
        Assert.That(plan.ContentBoundsM, Is.EqualTo(new Rect2d(-5, -2, 10, 4)));
        Assert.That(plan.ArmorSlots, Is.EquivalentTo(new[] { "plate.aft", "plate.fore", "plate.port", "plate.starboard" }));
        Assert.That(plan.ReportedSlots, Is.EqualTo(new[] { "middle", "nose", "plate.aft", "plate.fore", "plate.port", "plate.starboard", "tail" }),
            "with no prior state, armour plates are reported too");
    }

    [Test]
    public void Shapes_BecomeSandSimOps_InPaintOrder()
    {
        var plan = Plan(TestScenes.Conformance());
        var ops = plan.Spec.Ops;
        // the ring tail: a wall disc and a vacuum hollow of radius r - t
        var tail = ops.Where(o => o.Label != null && o.Label.StartsWith("tail")).ToList();
        Assert.That(tail.Select(o => (o.Op, o.Material)), Is.EqualTo(new[] { ("disc", "glass"), ("disc", "vacuum") }));
        Assert.That(tail[0].RadiusM, Is.EqualTo(1));
        Assert.That(tail[1].RadiusM, Is.EqualTo(0.95).Within(1e-12));
        Assert.That(tail[1].Component, Is.Null);
        // the armour plates come last, so the hull skin is what a hit meets first
        int firstArmor = ops.FindIndex(o => o.Label != null && o.Label.StartsWith("plate."));
        Assert.That(ops.Skip(firstArmor).All(o => o.Label!.StartsWith("plate.")), Is.True);
        Assert.That(ops.Where(o => o.Label == "nose").Single().Bond, Is.EqualTo("structure"));
    }

    [Test]
    public void CellSize_CanBeSet_AndTheGridIsCoarsenedToMaxCells()
    {
        Assert.That(Plan(TestScenes.Conformance(), options: new() { ["sand.cellM"] = "0.1" }).CellM, Is.EqualTo(0.1));
        var coarse = Plan(TestScenes.Conformance(), options: new() { ["sand.maxCells"] = "1000" });
        Assert.That(coarse.CellM, Is.GreaterThan(0.25));
        Assert.That(coarse.Spec.WidthCells * coarse.Spec.HeightCells, Is.LessThanOrEqualTo(1000));
        Assert.That(coarse.Spec.Validate(), Is.Empty);
    }

    [Test]
    public void RealKeys_ContentsFillTheTankHollow_AtStorageTemperature_AndArmourFollowsTheSlantedNose()
    {
        var plan = Plan(TestScenes.RealKeys());
        var byIndex = plan.Blocks.ToDictionary(b => b.Index);
        Assert.That(byIndex[0].Material.Name, Is.EqualTo("steel"));
        Assert.That(byIndex[1].Material.Name, Is.EqualTo("lox"));
        Assert.That(byIndex[1].Stored, Is.True);
        Assert.That(byIndex[2].Material, Is.EqualTo(new SandSimMaterial("steel", "steel", MaterialMatch.Dominant)));
        Assert.That(byIndex[3].Material.Match, Is.EqualTo(MaterialMatch.Density));
        Assert.That(byIndex[3].Material.Name, Is.EqualTo("ceramic"));
        Assert.That(byIndex[4].Material.Name, Is.EqualTo("aluminium"));

        var lox = plan.Spec.Ops.Single(o => o.Component == "b1");
        Assert.That((lox.Op, lox.XM, lox.YM, lox.WM, lox.HM), Is.EqualTo(("rect", -2.9, -0.9, 1.8, 1.8)).Using<(string, double, double, double, double)>(Close));
        Assert.That(lox.TemperatureK, Is.EqualTo(90).Within(1e-3), "liquid oxygen is placed below its boiling point");
        Assert.That(lox.Bond, Is.EqualTo("none"));
        var wall = plan.Spec.Ops.Single(o => o.Component == "b0");
        Assert.That((wall.Op, wall.ThicknessM), Is.EqualTo(("shell", 0.1)));
        Assert.That(plan.Spec.Ops.IndexOf(lox), Is.LessThan(plan.Spec.Ops.IndexOf(wall)), "contents first, the wall over them");

        // slanted nose plates: one thin box per cell along the edge, not the whole bounding box
        var nose = plan.Spec.Ops.Where(o => o.Component == "b7").ToList();
        Assert.That(nose, Has.Count.EqualTo(15), "1.5 m run at 0.1 m cells");
        Assert.That(nose.Sum(o => o.WM * o.HM), Is.EqualTo(Math.Sqrt(2 * 1.5 * 1.5) * 0.02).Within(1e-9), "the boxes hold the plate's area");
        Assert.That(nose, Has.All.Matches<global::SandSim.Core.Harness.SceneOpSpec>(o => o.WM <= 0.1 + 1e-9 && o.HM < 0.03));
        Assert.That(plan.Spec.Validate(), Is.Empty);
    }

    static bool Close((string, double, double, double, double) a, (string, double, double, double, double) b)
        => a.Item1 == b.Item1 && Math.Abs(a.Item2 - b.Item2) < 1e-9 && Math.Abs(a.Item3 - b.Item3) < 1e-9
           && Math.Abs(a.Item4 - b.Item4) < 1e-9 && Math.Abs(a.Item5 - b.Item5) < 1e-9;

    [Test]
    public void ArmorSegment_IsTheOutlineEdgeInsideThePieceBox()
    {
        var scene = TestScenes.RealKeys();
        var block = scene.Slices[0].Blocks.Single(b => b.SlotId == "armor.3");
        var seg = ScenePlan.ArmorSegment(block, scene.Slices[0].ArmorOutlineM);
        Assert.That(seg, Is.Not.Null);
        Assert.That(seg!.Value.A, Is.EqualTo(new Vec2d(3, -1.5)));
        Assert.That(seg.Value.B, Is.EqualTo(new Vec2d(4.5, 0)));
        var straight = scene.Slices[0].Blocks.Single(b => b.SlotId == "armor.0");
        Assert.That(ScenePlan.ArmorSegment(straight, scene.Slices[0].ArmorOutlineM), Is.Null, "a straight plate is its box");
    }

    [Test]
    public void PriorHealth_PerSlot_DestroyedSlotsAreLeftOut_UnknownSlotsIgnored_ValuesClamped()
    {
        var prior = TestScenes.Health(new Dictionary<string, float> { ["nose"] = 0f, ["middle"] = 1.5f, ["tail"] = float.NaN, ["ghost"] = 0.2f });
        var plan = Plan(TestScenes.Conformance(), prior);
        Assert.That(plan.PriorBySlot["nose"], Is.EqualTo(0f));
        Assert.That(plan.PriorBySlot["middle"], Is.EqualTo(1f));
        Assert.That(plan.PriorBySlot["tail"], Is.EqualTo(1f));
        Assert.That(plan.PriorBySlot.ContainsKey("ghost"), Is.False);
        Assert.That(plan.Blocks.Single(b => b.Block.SlotId == "nose").Placed, Is.False, "a destroyed part is not in the world");
        Assert.That(plan.Spec.Components, Has.Count.EqualTo(7));

        var weak = Plan(TestScenes.Conformance(), TestScenes.Health(new Dictionary<string, float> { ["middle"] = 0.5f }));
        var full = Plan(TestScenes.Conformance());
        var middleWeak = weak.Blocks.First(b => b.Block.SlotId == "middle").BondScale;
        var middleFull = full.Blocks.First(b => b.Block.SlotId == "middle").BondScale;
        Assert.That(middleWeak, Is.EqualTo(middleFull * 0.5f).Within(1e-6), "a damaged slot is weaker");
    }

    [Test]
    public void Strength_ComesFromTheProfile()
    {
        var plan = Plan(TestScenes.Conformance());
        // "parts": 300 MPa tensile, mapped by density (2000) to glass (40 MPa in SandSim)
        var nose = plan.Blocks.Single(b => b.Block.SlotId == "nose");
        Assert.That(nose.Material.Name, Is.EqualTo("glass"));
        Assert.That(nose.BondScale, Is.EqualTo(300e6f / 40e6f).Within(1e-4));
        var off = Plan(TestScenes.Conformance(), options: new() { ["sand.strengthFromProfile"] = "false" });
        Assert.That(off.Blocks.Single(b => b.Block.SlotId == "nose").BondScale, Is.EqualTo(1f));
    }

    [Test]
    public void TheBuiltWorld_HoldsTheBlocks_WithTheirMaterials_AndScaledBonds()
    {
        var engine = TestScenes.Engine();
        using var scene = (SandSimDamageScene)engine.PrepareScene(TestScenes.RealKeys(), null);
        Assert.That(scene.Error, Is.Null);
        var sim = scene.Harness!.Sim;
        var w = sim.W;
        int CompOf(int index) => scene.Plan!.Blocks.Single(b => b.Index == index).ComponentId;
        var loxCells = Enumerable.Range(0, w.N).Where(i => w.Comp[i] == CompOf(1)).ToList();
        Assert.That(loxCells, Is.Not.Empty);
        Assert.That(loxCells.Select(i => sim.Mats[w.Mat[i]].Name).Distinct(), Is.EqualTo(new[] { "lox" }));
        Assert.That(loxCells.Select(i => w.Kind[i]).Distinct(), Is.EqualTo(new[] { CellKind.Liquid }), "stored LOX is liquid");
        var engineCells = Enumerable.Range(0, w.N).Where(i => w.Comp[i] == CompOf(2)).ToList();
        Assert.That(engineCells.Select(i => sim.Mats[w.Mat[i]].Name).Distinct(), Is.EqualTo(new[] { "steel" }));
        float expected = (float)(480e6 / sim.Mats[sim.Mats.IdOf("steel")].TensilePa);
        Assert.That(engineCells.Max(i => w.BondScale[i]), Is.EqualTo(expected).Within(1e-4));
        Assert.That(scene.Simulated, Has.Count.EqualTo(scene.Plan!.Blocks.Count(b => b.Placed)), "every placed block got matter");
    }

    [Test]
    public void ScenesItCannotUse_Throw_ForThePlan_ButNotFromTheEngine()
    {
        var empty = new ShipScene("d", 1, "h", Array.Empty<MaterialProfile>(), Array.Empty<SceneSlice>(), 0.1);
        Assert.Throws<ArgumentException>(() => Plan(empty));
        var flat = new ShipScene("d", 1, "h", Array.Empty<MaterialProfile>(),
            new[] { new SceneSlice("plan", 1, 1, 1, Array.Empty<Vec2d>(), new[] { new SceneBlock("a", BlockShape.Rectangle, new Rect2d(0, 0, 0, 1), "x", BondKind.Welded, BlockContents.Solid, 1) }) }, 0.1);
        Assert.Throws<ArgumentException>(() => Plan(flat));

        var engine = TestScenes.Engine();
        foreach (var bad in new[] { empty, flat, null! })
        {
            IDamageScene prepared = null!;
            Assert.DoesNotThrow(() => prepared = engine.PrepareScene(bad, null));
            var result = engine.Resolve(prepared, TestScenes.Batch(TestScenes.Slug(TestScenes.FromFore)), DamageBudget.Unlimited);
            Assert.That(result.Status, Is.EqualTo(DamageStatus.Failed));
            Assert.That(result.Message, Is.Not.Empty);
            Assert.That(result.EngineId, Is.EqualTo("sandsim"));
            prepared.Dispose();
        }
    }
}
