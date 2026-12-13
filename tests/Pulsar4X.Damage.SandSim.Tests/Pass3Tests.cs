using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>Pass 3: beam and blast hits, mixed batches, and the keyframes' phase, gas and colour layers.</summary>
[TestFixture]
public class Pass3Tests
{
    static DamageResult Run(SandSimDamageEngine engine, ShipScene scene, DamageBudget? budget, params DamageEvent[] hits)
        => Run(engine, scene, budget, 42, hits);

    static DamageResult Run(SandSimDamageEngine engine, ShipScene scene, DamageBudget? budget, ulong seed, params DamageEvent[] hits)
    {
        using var prepared = engine.PrepareScene(scene, null);
        return engine.Resolve(prepared, TestScenes.Batch(seed, hits), budget ?? DamageBudget.Unlimited);
    }

    static DamageBudget Replay(ReplayDetail detail, int maxFrames = 0, long maxBytes = 0) => new(Replay: new ReplayBudget(detail, maxFrames, maxBytes));

    static ScenePlan Plan(ShipScene? scene = null)
    {
        var engine = TestScenes.Engine();
        return ScenePlan.Build(scene ?? TestScenes.Conformance(), null, engine.Options, engine.Data.Materials);
    }

    static float Loss(DamageResult r) => r.Components.Sum(c => c.PriorHealth - c.NewHealth);

    static BeamHit Beam(double energyJ = 5e8, double durationS = 1, double radiusM = 0.05, ImpactGeometry? from = null)
        => new(from ?? TestScenes.FromPort, energyJ, durationS, 700, radiusM);

    static BlastHit Blast(double yieldJ = 1e10, double standoffM = 2, ImpactGeometry? from = null)
        => new(from ?? TestScenes.FromPort, yieldJ, standoffM);

    // ---------------------------------------------------------------- caps

    [Test]
    public void Caps_DeclareBeam_NotBlast_AndKeepTheRest()
    {
        var info = SandSimDamageEngine.EngineInfo;
        Assert.That(info.Has(DamageCaps.Kinetic | DamageCaps.Beam), Is.True);
        Assert.That(info.Has(DamageCaps.PriorHealth | DamageCaps.Deferred | DamageCaps.Deterministic | DamageCaps.Replay), Is.True);
        Assert.That(info.Has(DamageCaps.Blast), Is.False, "blasts stay with Pulsar's simple engine (see the README)");
        Assert.That(info.Has(DamageCaps.Breaches) || info.Has(DamageCaps.Debris) || info.Has(DamageCaps.StateBlob), Is.False);
        Assert.That(info.Has(Beam().RequiredCap), Is.True, "Pulsar keeps beam hits on this engine");
        Assert.That(info.Has(Blast().RequiredCap), Is.False, "and sends blast hits to the simple engine");
        Assert.That(SandSimDamageEngine.EngineVersion, Does.StartWith("0.3.0+sandsim."));
    }

    [Test]
    public void ABlastSentAnyway_IsSkippedAndNoted_AndTheRestOfTheBatchRuns()
    {
        var r = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Blast(1e12, 0.5), Beam(5e9));
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        Assert.That(r.Message, Does.Contain("1/2 hit(s) simulated").And.Contain("hit 0: BlastHit is not supported"));
        Assert.That(r.Components, Is.Not.Empty, "the beam still did its damage");
    }

    // ---------------------------------------------------------------- beam mapping

    [Test]
    public void BeamPlan_MapsTheHit_OntoASandSimLaser()
    {
        var plan = Plan();
        const double slab = 0.01;
        var bp = BeamPlanner.Plan(Beam(5e8, 1, 0.05), plan, slab, 0.01, 3);
        var l = bp.Spec!;
        Assert.That(l, Is.Not.Null, bp.Miss);
        Assert.That(l.Name, Is.EqualTo("beam3"));
        Assert.That(l.DirectionDeg, Is.EqualTo(-90).Within(1e-9), "from port, travelling -y");
        Assert.That(l.BeamWidthM, Is.EqualTo(Math.Max(0.1, plan.CellM)).Within(1e-12), "the full spot diameter, at least a cell");
        Assert.That(l.Continuous, Is.False);
        Assert.That(l.PulseDurationS, Is.EqualTo(0.01).Within(1e-12), "a 1 s pulse compressed to the cap");
        Assert.That(bp.SlabEnergyJ, Is.EqualTo(5e8 * slab / 0.1).Within(1), "the slab's share of the column, slab / 2r");
        Assert.That(l.PowerW * l.PulseDurationS, Is.EqualTo(bp.SlabEnergyJ).Within(1e-3), "energy kept over the compressed pulse");
        Assert.That(l.WavelengthNm, Is.EqualTo(700));
        Assert.That(l.AbsorptivityHint, Is.Null, "SandSim decides");
        Assert.That(l.OriginXM, Is.EqualTo(-0.5).Within(1e-9), "on the hit's line");
        Assert.That(l.OriginYM, Is.GreaterThan(plan.ContentBoundsM.MaxY), "starts before the ship");
        Assert.That(l.OriginYM, Is.LessThan(plan.ContentBoundsM.MaxY + plan.MarginM), "on the grid");
    }

    [Test]
    public void BeamPlan_ShortPulse_NarrowBeam_AndMisses()
    {
        var plan = Plan();
        var shortPulse = BeamPlanner.Plan(Beam(1e6, 0.002, 0.05), plan, 0.01, 0.01, 0);
        Assert.That(shortPulse.PulseS, Is.EqualTo(0.002).Within(1e-12), "a pulse under the cap keeps its length");
        var narrow = BeamPlanner.Plan(Beam(1e6, 0.002, 0.001), plan, 0.01, 0.01, 0);
        Assert.That(narrow.SlabEnergyJ, Is.EqualTo(1e6).Within(1e-6), "a beam narrower than the slab puts all of it in the slab");
        Assert.That(narrow.Spec!.BeamWidthM, Is.EqualTo(plan.CellM).Within(1e-12), "at least a cell wide");
        var wide = BeamPlanner.Plan(Beam(1e6, 0.002, 1), plan, 0.01, 0.01, 0);
        Assert.That(wide.SlabEnergyJ, Is.EqualTo(1e6 * 0.01 / 2).Within(1e-6));

        var away = new ImpactGeometry("plan", new Vec3d(0, 100, 0), new Vec3d(0, 1, 0));
        Assert.That(BeamPlanner.Plan(Beam(from: away), plan, 0.01, 0.01, 0).Spec, Is.Null, "pointing away from the ship");
        Assert.That(BeamPlanner.Plan(Beam(0), plan, 0.01, 0.01, 0).Miss, Is.EqualTo("no energy"));
        Assert.That(BeamPlanner.Plan(Beam(double.NaN), plan, 0.01, 0.01, 0).Spec, Is.Null);
    }

    // ---------------------------------------------------------------- beams in the engine

    [Test]
    public void ABeam_DamagesWhatItHits_AndMoreEnergyDoesMore()
    {
        var weak = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Beam(5e7));
        var strong = Run(TestScenes.Engine(), TestScenes.Conformance(), null, Beam(5e9));
        Assert.That(strong.Status, Is.EqualTo(DamageStatus.Completed), strong.Message);
        Assert.That(strong.Message, Does.Contain("1/1 hit(s) simulated"));
        Assert.That(strong.Components, Is.Not.Empty, strong.Message);
        Assert.That(strong.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port"), "the beam comes in from port");
        Assert.That(strong.Components.Select(c => c.SlotId), Has.None.EqualTo("plate.starboard").And.None.EqualTo("plate.fore"));
        Assert.That(Loss(strong), Is.GreaterThan(Loss(weak)));
        foreach (var c in strong.Components)
            Assert.That(c.NewHealth, Is.InRange(0f, c.PriorHealth));
    }

    [Test]
    public void Beams_AreDeterministic()
    {
        var hits = new DamageEvent[] { Beam(5e9), Beam(2e9, 0.004, 0.2, TestScenes.FromFore) };
        var a = Run(TestScenes.Engine(), TestScenes.Conformance(), null, 7, hits);
        var b = Run(TestScenes.Engine(), TestScenes.Conformance(), null, 7, hits);
        var c = Run(TestScenes.Engine(threads: 4), TestScenes.Conformance(), null, 7, hits);
        Assert.That(a.Components, Is.Not.Empty);
        Assert.That(b.Components, Is.EqualTo(a.Components));
        Assert.That(c.Components, Is.EqualTo(a.Components), "the thread count does not change the result");
    }

    [Test]
    public void MixedBatch_KineticAndBeam_BothRun_InOrder_Deterministically()
    {
        var hits = new DamageEvent[] { TestScenes.Slug(TestScenes.FromFore, 2), Beam(5e9), TestScenes.Slug(TestScenes.FromPort, 1) };
        var a = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full), 11, hits);
        var b = Run(TestScenes.Engine(), TestScenes.Conformance(), null, 11, hits);
        Assert.That(a.Status, Is.EqualTo(DamageStatus.Completed), a.Message);
        Assert.That(a.Message, Does.Contain("3/3 hit(s) simulated"));
        Assert.That(b.Components, Is.EqualTo(a.Components), "same result with and without a replay");
        Assert.That(a.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.fore").And.Some.EqualTo("plate.port"));
        var beamOnly = Run(TestScenes.Engine(), TestScenes.Conformance(), null, 11, Beam(5e9));
        Assert.That(Loss(a), Is.GreaterThan(Loss(beamOnly)), "the slugs add to the beam's damage");

        var r = a.Replay!;
        Assert.That(r.Tracks.Select(t => (t.TrackId, t.Kind)), Is.EqualTo(new[] { ("hit0", "projectile"), ("hit1", "beam"), ("hit2", "projectile") }));
        Assert.That(r.Frames.Select(f => f.TimeS), Is.Ordered);
        var beamTrack = r.Tracks[1];
        Assert.That(beamTrack.PositionsM, Has.Count.EqualTo(2), "origin and the far side of the ship");
        Assert.That(beamTrack.PositionsM[1].Y, Is.LessThan(beamTrack.PositionsM[0].Y), "the beam travels -y");
        Assert.That(beamTrack.TimesS[1] - beamTrack.TimesS[0], Is.EqualTo(0.01).Within(1e-9), "over the compressed pulse");
        var beamRays = r.Frames.SelectMany(f => f.Rays ?? Array.Empty<ReplayRay>()).Where(x => x.OriginM == beamTrack.PositionsM[0]).ToList();
        Assert.That(beamRays, Is.Not.Empty, "the beam drawn as a ray while it is on");
        Assert.That(beamRays[0].EndM, Is.EqualTo(beamTrack.PositionsM[1]));
        Assert.That(beamRays[0].EnergyJ, Is.GreaterThan(0));
        Assert.That(r.Moments.Count(m => m.Label.Contains("impact")), Is.EqualTo(3), "one impact per hit");
    }

    [Test]
    public void ABeamPartOfTheWay_HonoursTheWallTimeBudget()
    {
        var engine = TestScenes.Engine();
        var r = Run(engine, TestScenes.Conformance(), new DamageBudget(TimeSpan.FromTicks(1)), Beam(5e9), Beam(5e9, 1, 0.05, TestScenes.FromFore));
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Partial));
        Assert.That(r.Message, Does.Contain("wall-time budget"));
    }

    [Test]
    public void Options_MaxBeamPulseS()
    {
        Assert.That(SandSimOptions.Parse(null, 1).MaxBeamPulseS, Is.EqualTo(0.01));
        var o = SandSimOptions.Parse(new Dictionary<string, string> { ["sand.maxBeamPulseS"] = "0.004" }, 1);
        Assert.That(o.MaxBeamPulseS, Is.EqualTo(0.004));
        Assert.That(o.ToString(), Does.Contain("maxBeamPulseS=0.004"));
        Assert.That(SandSimOptions.Parse(new Dictionary<string, string> { ["sand.maxBeamPulseS"] = "-1" }, 1).Ignored, Does.Contain("sand.maxBeamPulseS"));
    }

    [Test]
    public void ABeamPulse_IsCappedAtTheEventWindow()
    {
        var log = new List<string>();
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.maxBeamPulseS"] = "5", ["sand.maxEventSimS"] = "0.006" }, log: log);
        var r = Run(engine, TestScenes.Conformance(), null, Beam(5e9));
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        var m = System.Text.RegularExpressions.Regex.Match(r.Message!, @"([0-9.]+) ms sim");
        Assert.That(m.Success, Is.True, r.Message);
        Assert.That(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), Is.LessThanOrEqualTo(6.3), "stepped no longer than the event window");
    }

    // ---------------------------------------------------------------- keyframe layers

    static IEnumerable<int> Cells(ReplayKeyframe k) => Enumerable.Range(0, k.Columns * k.Rows);

    [Test]
    public void Keyframes_CarryPhaseGasAndColour_ForEveryCell()
    {
        var r = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full), TestScenes.Slug(TestScenes.FromFore, 2)).Replay!;
        Assert.That(r.Keyframes, Is.Not.Empty);
        foreach (var k in r.Keyframes)
        {
            int n = k.Columns * k.Rows;
            Assert.That(k.CellPhase, Has.Length.EqualTo(n));
            Assert.That(k.CellGas, Has.Length.EqualTo(n));
            Assert.That(k.CellColour, Has.Length.EqualTo(n));
            Assert.That(k.CellPhase!.All(p => p <= (byte)ReplayCellPhase.Gas), Is.True);
            Assert.That(k.CellGas!.All(g => g >= 0 && g <= 1), Is.True);
            foreach (int i in Cells(k))
            {
                var ph = (ReplayCellPhase)k.CellPhase![i];
                if (k.CellMaterial[i] != ReplayRecorder.EmptyCell)
                    Assert.That(ph, Is.EqualTo(ReplayCellPhase.Solid).Or.EqualTo(ReplayCellPhase.Liquid), "a scene material is condensed");
                if (ph == ReplayCellPhase.Vacuum)
                    Assert.That(k.CellColour![i], Is.EqualTo(0u), "vacuum has no colour");
                else
                    Assert.That(k.CellColour![i], Is.Not.EqualTo(0u), "every filled cell has SandSim's colour");
            }
        }
        var first = r.Keyframes[0];
        Assert.That(Cells(first).Count(i => first.CellPhase![i] == (byte)ReplayCellPhase.Solid), Is.GreaterThan(100), "the ship");
        // the conformance ship's armour is steel: SandSim's steel colour #8c96a0
        Assert.That(Cells(first).Any(i => first.CellColour![i] == 0x8c96a0u), Is.True);
    }

    [Test]
    public void Keyframes_ShowDebrisOfAMaterialNoBlockUses()
    {
        // a copper slug: no block of the conformance ship is copper, so its cells are no scene material (255) but still drawn
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.projectileMaterial"] = "copper" });
        var r = Run(engine, TestScenes.Conformance(), Replay(ReplayDetail.Full), TestScenes.Slug(TestScenes.FromFore, 2)).Replay!;
        const uint copper = 0xc87533;
        var cells = r.Keyframes.SelectMany(k => Cells(k).Where(i => k.CellColour![i] == copper).Select(i => (k, i))).ToList();
        Assert.That(cells, Is.Not.Empty, "the slug and its fragments show in SandSim's copper colour");
        Assert.That(cells.All(c => c.k.CellMaterial[c.i] == ReplayRecorder.EmptyCell), Is.True, "copper is no scene material");
        Assert.That(cells.All(c => c.k.CellPhase![c.i] != (byte)ReplayCellPhase.Vacuum), Is.True, "but it is not dropped as empty");
    }

    [Test]
    public void Keyframes_ShowHotMaterial_FromABeam()
    {
        // a strong beam heats the port plate: cells it melts or vaporises are liquid or gas, not dropped
        var r = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full), Beam(5e10, 0.01, 0.1)).Replay!;
        var hot = r.Keyframes.SelectMany(k => Cells(k).Where(i => k.CellPhase![i] is (byte)ReplayCellPhase.Liquid or (byte)ReplayCellPhase.Gas)
            .Select(i => (k, i))).ToList();
        Assert.That(hot, Is.Not.Empty, "molten metal or vapour shows in some keyframe");
        Assert.That(hot.All(c => c.k.CellColour![c.i] != 0), Is.True);
        foreach (var (k, i) in hot.Where(c => c.k.CellPhase![c.i] == (byte)ReplayCellPhase.Gas))
        {
            Assert.That(k.CellMaterial[i], Is.EqualTo(ReplayRecorder.EmptyCell), "gas is no scene material");
            Assert.That(k.CellGas![i], Is.GreaterThan(0f));
        }
    }

    [Test]
    public void GasAmount_FollowsTheWorkbenchRanges()
    {
        static float A(float p, float d) => ReplayRecorder.GasAmount(new ReplayRecorder.CellSample(1, 0, 0, 300, p, d));
        Assert.That(A(1e7f, 0), Is.EqualTo(1f).Within(1e-6), "10 MPa is full");
        Assert.That(A(1e3f, 0), Is.EqualTo(3f / 7f).Within(1e-6), "log scale from 1 Pa");
        Assert.That(A(0.5f, 20000f), Is.EqualTo(1f).Within(1e-6), "no pressure: density on its own range");
        Assert.That(A(0, 0), Is.EqualTo(0f));
        Assert.That(A(float.NaN, float.NaN), Is.EqualTo(0f));
    }

    // ---------------------------------------------------------------- resolution and byte caps

    [Test]
    public void ReplayCaps_AreRaised()
    {
        Assert.That(ReplayRecorder.MaxKeyframeCells, Is.EqualTo(1 << 17));
        Assert.That(ReplayRecorder.DefaultMaxBytes, Is.EqualTo(8L << 20));
        Assert.That(ReplayRecorder.KeyframeCellBytes, Is.EqualTo(14));
    }

    [Test]
    public void Keyframes_AreAtFullResolution_ForASmallShip()
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var grid = s.Harness!.Grid;
        var r = engine.Resolve(s, TestScenes.Batch(TestScenes.Slug(TestScenes.FromFore, 1)), Replay(ReplayDetail.Full)).Replay!;
        Assert.That(r.Keyframes[0].Columns, Is.EqualTo(grid.Width));
        Assert.That(r.Keyframes[0].Rows, Is.EqualTo(grid.Height));
        long bytes = r.Keyframes.Sum(k => (long)k.Columns * k.Rows * ReplayRecorder.KeyframeCellBytes);
        Assert.That(bytes, Is.LessThanOrEqualTo(ReplayRecorder.DefaultMaxBytes));
    }

    [Test]
    public void ACallersMaxBytes_IsHonoured_WithTheNewLayers()
    {
        var hit = TestScenes.Slug(TestScenes.FromFore, 1);
        var full = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full), hit).Replay!;
        foreach (long maxBytes in new long[] { 30_000, 120_000, 600_000 })
        {
            var r = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full, maxBytes: maxBytes), hit).Replay!;
            long bytes = r.Keyframes.Sum(k => (long)k.CellMaterial.Length * ReplayRecorder.KeyframeCellBytes);
            Assert.That(bytes, Is.LessThanOrEqualTo(maxBytes), $"cap {maxBytes}");
            Assert.That(r.Keyframes, Is.Not.Empty, $"cap {maxBytes}: downsampled to fit");
            Assert.That(r.Keyframes.All(k => k.CellPhase!.Length == k.CellMaterial.Length && k.CellColour!.Length == k.CellMaterial.Length), Is.True);
        }
        var small = Run(TestScenes.Engine(), TestScenes.Conformance(), Replay(ReplayDetail.Full, maxBytes: 30_000), hit).Replay!;
        Assert.That(small.Keyframes[0].Columns, Is.LessThan(full.Keyframes[0].Columns));
    }
}
