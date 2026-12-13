using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using BondKind = Pulsar4X.Damage.Abstractions.BondKind;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>0.4.0: blasts (HESH contact charges, gas bursts) and APHE rounds' internal bursts, on SandSim 0e351fe.</summary>
[TestFixture]
public class Pass4Tests
{
    const double Slab = 0.01;

    static DamageResult Run(ShipScene scene, DamageBudget? budget, params DamageEvent[] hits)
        => Run(TestScenes.Engine(), scene, budget, hits);

    static DamageResult Run(SandSimDamageEngine engine, ShipScene scene, DamageBudget? budget, params DamageEvent[] hits)
    {
        using var prepared = engine.PrepareScene(scene, null);
        return engine.Resolve(prepared, TestScenes.Batch(hits), budget ?? DamageBudget.Unlimited);
    }

    static float Loss(DamageResult r) => r.Components.Sum(c => c.PriorHealth - c.NewHealth);

    static ScenePlan Plan(ShipScene? scene = null)
    {
        var engine = TestScenes.Engine();
        return ScenePlan.Build(scene ?? TestScenes.Conformance(), null, engine.Options, engine.Data.Materials);
    }

    static BlastHit Hesh(double yieldJ = 3e7, double padM = 0.15, ImpactGeometry? from = null)
        => new(from ?? TestScenes.FromPort, yieldJ, 0) { IsContact = true, PadRadiusM = padM };

    static BlastHit Gas(double yieldJ = 1e10, double standoffM = 2, ImpactGeometry? from = null) => new(from ?? TestScenes.FromPort, yieldJ, standoffM);

    /// <summary>A 20 kg penetrator at 3 km/s from port, through the plate and the two-block middle (Pulsar's test round).</summary>
    static KineticHit Ap(double speed = 3000) => new(TestScenes.FromPort, 20, new Vec3d(0, -speed, 0));

    static KineticHit Aphe(double yieldJ = 2e7, double fuzeS = 0.001, int fragments = 100, double fragmentKg = 0.05, double fragmentMs = 1200,
        double speed = 3000)
        => Ap(speed) with { InternalBurst = new InternalBurstSpec(yieldJ, fuzeS, fragments, fragmentKg, fragmentMs) };

    // ---------------------------------------------------------------- caps and version

    [Test]
    public void Caps_DeclareBlast_AndVersionIs050()
    {
        var info = SandSimDamageEngine.EngineInfo;
        Assert.That(info.Has(DamageCaps.Blast), Is.True);
        Assert.That(info.Has(DamageCaps.Kinetic | DamageCaps.Beam | DamageCaps.PriorHealth | DamageCaps.Deferred | DamageCaps.Deterministic
                             | DamageCaps.Replay), Is.True, "nothing else was dropped");
        Assert.That(info.Has(Hesh().RequiredCap), Is.True, "Pulsar sends HESH contact blasts here");
        Assert.That(info.Has(Gas().RequiredCap), Is.True, "and gas bursts");
        Assert.That(Aphe().RequiredCap, Is.EqualTo(DamageCaps.Kinetic | DamageCaps.Blast));
        Assert.That(info.Has(Aphe().RequiredCap), Is.True, "and APHE rounds with their burst");
        Assert.That(Ap().RequiredCap, Is.EqualTo(DamageCaps.Kinetic));
        Assert.That(SandSimDamageEngine.EngineVersion, Is.EqualTo("0.5.0+sandsim.ddc1f1e"));
    }

    // ---------------------------------------------------------------- blast mapping

    [Test]
    public void PadRadius_FromYield_IsTheFillerSquashedIntoADisc()
    {
        double kg = 3e7 / BlastPlanner.TntJPerKg;
        double expected = Math.Cbrt(3 * (kg / BlastPlanner.FillerDensityKgM3) / Math.PI);
        Assert.That(BlastPlanner.PadRadiusFromYield(3e7), Is.EqualTo(expected).Within(1e-12));
        Assert.That(BlastPlanner.PadRadiusFromYield(3e7), Is.EqualTo(0.162).Within(0.002), "a 7 kg charge: a 16 cm pad");
        Assert.That(BlastPlanner.PadRadiusFromYield(3e8), Is.GreaterThan(BlastPlanner.PadRadiusFromYield(3e7)));
        Assert.That(BlastPlanner.PadRadiusFromYield(0), Is.EqualTo(1e-3), "never zero");
    }

    [Test]
    public void ContactPlan_SitsOnTheHull_WithThePad_AndTheSlabShareOfIt()
    {
        var engine = TestScenes.Engine();
        using var scene = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var plan = scene.Plan!;
        var bp = BlastPlanner.Plan(Hesh(3e7, 0.15), plan, Slab, 4, scene.FirstSolid);
        var b = bp.Spec!;
        Assert.That(b, Is.Not.Null, bp.Miss);
        Assert.That(bp.Contact, Is.True);
        Assert.That(b.Mode, Is.EqualTo(BlastMode.Contact));
        Assert.That(b.Name, Is.EqualTo("blast4"));
        Assert.That(b.RadiusM, Is.EqualTo(0.15), "Pulsar's pad radius");
        Assert.That(b.DurationS, Is.EqualTo(0));
        Assert.That(bp.SlabEnergyJ, Is.EqualTo(3e7 * Slab / 0.3).Within(1e-6), "the slab's share of the pad, D / 2R");
        Assert.That(b.EnergyJ, Is.EqualTo(bp.SlabEnergyJ));
        // The port plate's outer face is at y = 2 (its cell row holds the 1 cm plate); the charge sits half a cell in front of it.
        Assert.That(b.CenterXM, Is.EqualTo(-0.5).Within(1e-9), "on the hit's line");
        Assert.That(bp.SurfaceM.Y, Is.InRange(2 - plan.CellM, 2 + plan.CellM), "the hull, found in the world");
        Assert.That(b.CenterYM, Is.EqualTo(bp.SurfaceM.Y + 0.5 * plan.CellM).Within(1e-9));
        Assert.That(bp.PlacedM, Is.EqualTo(0.5 * plan.CellM).Within(1e-12));
    }

    [Test]
    public void ContactPlan_ZeroStandoff_IsAContactCharge_WithAPadFromItsYield()
    {
        var plan = Plan();
        var plain = BlastPlanner.Plan(new BlastHit(TestScenes.FromPort, 3e8, 0), plan, Slab, 0);
        Assert.That(plain.Contact, Is.True, "StandoffM 0 is a contact burst even without IsContact");
        Assert.That(plain.Spec!.Mode, Is.EqualTo(BlastMode.Contact));
        Assert.That(plain.Spec.RadiusM, Is.EqualTo(BlastPlanner.PadRadiusFromYield(3e8)).Within(1e-12), "PadRadiusM 0: picked from the yield");
        var flagged = BlastPlanner.Plan(new BlastHit(TestScenes.FromPort, 3e8, 1) { IsContact = true }, plan, Slab, 0);
        Assert.That(flagged.Spec!.Mode, Is.EqualTo(BlastMode.Contact), "IsContact wins over a standoff");
        var tiny = BlastPlanner.Plan(Hesh(1e6, 0.001), plan, Slab, 0);
        Assert.That(tiny.SlabEnergyJ, Is.EqualTo(1e6), "a pad narrower than the slab puts all of it in the slab");
        // Without a world probe the hull is where the line enters the ship's box.
        Assert.That(plain.SurfaceM.Y, Is.EqualTo(plan.ContentBoundsM.MaxY).Within(1e-9));
    }

    [Test]
    public void GasPlan_AgainstTheHull_KeepsTheFluxOfTheRealStandoff()
    {
        var plan = Plan();
        double r = BlastPlanner.RadiusCells * plan.CellM;
        var far = BlastPlanner.Plan(Gas(1e10, 2), plan, Slab, 1);
        var b = far.Spec!;
        Assert.That(far.Contact, Is.False);
        Assert.That(b.Mode, Is.EqualTo(BlastMode.Gas));
        Assert.That(b.RadiusM, Is.EqualTo(r).Within(1e-12));
        Assert.That(far.SlabEnergyJ, Is.EqualTo(1e10 * Slab * r / (2 * 2 * 2)).Within(1e-3), "Y × D × r / 2s²");
        Assert.That(b.CenterYM, Is.EqualTo(plan.ContentBoundsM.MaxY + 0.5 * plan.CellM).Within(1e-9),
            "in the cell layer next to the hull that SandSim's exterior sink leaves open");
        var near = BlastPlanner.Plan(Gas(1e10, 0.5), plan, Slab, 1);
        Assert.That(near.SlabEnergyJ, Is.EqualTo(far.SlabEnergyJ * 16).Within(1e-3), "the flux goes as 1 / s²");
        var touching = BlastPlanner.Plan(Gas(1e10, 0.01), plan, Slab, 1);
        Assert.That(touching.SlabEnergyJ, Is.EqualTo(1e10 * Slab / (2 * r)).Within(1e-3), "a standoff under the deposit radius counts as the radius");
        var small = BlastPlanner.Plan(Gas(1, 0.01), plan, 100, 1);
        Assert.That(small.SlabEnergyJ, Is.EqualTo(1), "never more than the yield");
    }

    [Test]
    public void BlastPlan_Misses()
    {
        var plan = Plan();
        var away = new ImpactGeometry("plan", new Vec3d(0, 100, 0), new Vec3d(0, 1, 0));
        Assert.That(BlastPlanner.Plan(Gas(from: away), plan, Slab, 0).Miss, Is.EqualTo("misses the ship"));
        Assert.That(BlastPlanner.Plan(Gas(0), plan, Slab, 0).Miss, Is.EqualTo("no yield"));
        Assert.That(BlastPlanner.Plan(Gas(double.NaN), plan, Slab, 0).Spec, Is.Null);
        var r = Run(TestScenes.Conformance(), null, Gas(from: away));
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed));
        Assert.That(r.Message, Does.Contain("0/1 hit(s) simulated").And.Contain("hit 0: misses the ship"));
    }

    // ---------------------------------------------------------------- blasts in the engine

    [Test]
    public void Hesh_InVacuum_SpallsTheInnerFaceOfThePlateItSitsOn()
    {
        var engine = TestScenes.Engine();
        using var prepared = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var r = engine.Resolve(prepared, TestScenes.Batch(Hesh(3e7, 0.15)), DamageBudget.Unlimited);
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        Assert.That(r.Message, Does.Contain("1/1 hit(s) simulated"));
        Assert.That(r.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port"), r.Message);
        Assert.That(r.Components.Select(c => c.SlotId), Has.None.EqualTo("plate.starboard"), "the far side is untouched");

        var ev = prepared.Harness!.Sim.Events.Single(e => e.Spec is BlastSpec);
        Assert.That(((BlastSpec)ev.Spec).Mode, Is.EqualTo(BlastMode.Contact));
        Assert.That(ev.ContactJ, Is.GreaterThan(0), "a share of the charge went into the plate as a stress wave");
        Assert.That(ev.SpallBodies, Is.GreaterThan(0), "the plate's inner face was torn off and thrown inward");
        Assert.That(ev.SpallKineticJ, Is.GreaterThan(0).And.LessThanOrEqualTo(0.5 * ev.ContactJ + 1e-3));

        var bigger = Run(TestScenes.Conformance(), null, Hesh(3e8, 0.15));
        Assert.That(Loss(bigger), Is.GreaterThan(Loss(r)), "a bigger charge does more");
    }

    [Test]
    public void GasBlast_AtAStandoff_LoadsTheHull_AndNearerDoesMore()
    {
        var far = Run(TestScenes.Conformance(), null, Gas(1e10, 2));
        var near = Run(TestScenes.Conformance(), null, Gas(1e10, 0.5));
        Assert.That(far.Status, Is.EqualTo(DamageStatus.Completed), far.Message);
        Assert.That(far.Message, Does.Contain("1/1 hit(s) simulated"));
        Assert.That(far.Components, Is.Not.Empty, far.Message);
        Assert.That(Loss(near), Is.GreaterThan(Loss(far)), "a closer burst puts more on the hull");
        Assert.That(near.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port"), near.Message);
        foreach (var c in near.Components)
            Assert.That(c.NewHealth, Is.InRange(0f, c.PriorHealth));
        var tiny = Run(TestScenes.Conformance(), null, Gas(1e3, 2));
        Assert.That(Loss(tiny), Is.LessThan(Loss(far)));
    }

    [Test]
    public void LiquidTank_AmplifiesABurstInsideIt()
    {
        var full = TankBurst(filled: true, 1e6);
        var empty = TankBurst(filled: false, 1e6);
        Assert.That(full.Liquid, Is.True, "the burst coupled into the water");
        Assert.That(full.PeakPa, Is.GreaterThan(1e6), "a hydraulic pulse far above what the gas gives");
        Assert.That(empty.Liquid, Is.False);
        Assert.That(full.Tank, Is.LessThan(empty.Tank), "the full tank is broken by the same burst that leaves the empty one");
        Assert.That(full.Tank, Is.LessThan(1f));
    }

    /// <summary>Sets off an internal burst of <paramref name="yieldJ"/> (as <see cref="InternalBurstPlanner"/> maps it) at the centre
    /// of <see cref="TankShip"/> and steps it for 12 ms: the tank's health, whether it coupled into liquid, and the pulse.</summary>
    static (float Tank, bool Liquid, double PeakPa) TankBurst(bool filled, double yieldJ)
    {
        var engine = TestScenes.Engine();
        using var prepared = (SandSimDamageScene)engine.PrepareScene(TankShip(filled), null);
        Assert.That(prepared.Error, Is.Null);
        var harness = prepared.Harness!;
        var plan = prepared.Plan!;
        double finest = plan.CellM / (1 << engine.Data.Config.MaxRung);
        var bp = InternalBurstPlanner.Plan(new InternalBurstSpec(yieldJ, 0), new Vec2d(0, 0), new Vec2d(0, 0), new Vec2d(1, 0), plan.CellM,
            engine.Data.Config.SlabDepthM, finest, 0);
        Assert.That(harness.TryLaunchEvent(bp.Blast!, out int id, out string? error), Is.True, error);
        double t0 = harness.SimTime;
        while (harness.SimTime - t0 < 0.012)
            harness.Step(2.5e-4);
        prepared.ReadHealth();
        var ev = harness.Sim.Events.Single(e => e.Id == id);
        return (prepared.SlotHealthFromSim().GetValueOrDefault("tank", 1f), ev.Liquid != null, ev.Liquid?.PeakPa ?? 0);
    }

    // ---------------------------------------------------------------- APHE mapping

    [Test]
    public void InternalBurstPlan_SlabShares_AndFragmentSlugs()
    {
        const double cell = 0.15, finest = cell / 16;
        double r = InternalBurstPlanner.ReferenceM(cell);
        Assert.That(r, Is.EqualTo(0.45).Within(1e-12), "a deposit radius plus a cell");
        var burst = new InternalBurstSpec(2e7, 0.001, 8, 0.5, 1000);
        var v = new Vec2d(0, -3000);
        var bp = InternalBurstPlanner.Plan(burst, new Vec2d(1, 2), v, new Vec2d(0, -1), cell, Slab, finest, 7);
        var blast = bp.Blast!;
        Assert.That(blast.Mode, Is.EqualTo(BlastMode.Gas));
        Assert.That(blast.Name, Is.EqualTo("hit7.burst"));
        Assert.That((blast.CenterXM, blast.CenterYM), Is.EqualTo((1.0, 2.0)));
        Assert.That(blast.RadiusM, Is.EqualTo(2 * cell).Within(1e-12));
        Assert.That(bp.SlabEnergyJ, Is.EqualTo(2e7 * Slab / (2 * r)).Within(1e-6), "Y × D / 2r");
        Assert.That(blast.EnergyJ, Is.EqualTo(bp.SlabEnergyJ));

        Assert.That(bp.Fragments, Has.Count.EqualTo(8), "one slug per fragment when there are few");
        Assert.That(bp.FragmentsPerSlug, Is.EqualTo(1));
        double slabMass = 8 * 0.5 * Slab / (2 * r);
        Assert.That(bp.FragmentSlabMassKg, Is.EqualTo(slabMass).Within(1e-12), "the same flux rule as the blast");
        Assert.That(bp.Fragments.Sum(f => f.MassKg!.Value), Is.EqualTo(slabMass).Within(1e-12));
        double radius = Math.Sqrt(slabMass / 8 / (Math.PI * InternalBurstPlanner.FragmentDensityKgM3 * Slab));
        for (int k = 0; k < 8; k++)
        {
            var f = bp.Fragments[k];
            Assert.That(f.Name, Is.EqualTo($"hit7.frag{k}"));
            Assert.That(f.Material, Is.EqualTo("steel"));
            Assert.That(f.RadiusM, Is.EqualTo(radius).Within(1e-12), "a steel column holding its slab mass");
            Assert.That(f.Start, Is.EqualTo(StartMode.Position));
            // velocity = penetrator velocity + 1000 m/s along the slug's direction, the first one along the line (-y)
            double a = -Math.PI / 2 + 2 * Math.PI * k / 8;
            var want = v + new Vec2d(Math.Cos(a), Math.Sin(a)) * 1000;
            double deg = f.DirectionDeg * Math.PI / 180;
            Assert.That(f.SpeedMs * Math.Cos(deg), Is.EqualTo(want.X).Within(1e-6));
            Assert.That(f.SpeedMs * Math.Sin(deg), Is.EqualTo(want.Y).Within(1e-6));
            var start = new Vec2d(f.StartXM - 1, f.StartYM - 2);
            Assert.That(start.Length, Is.EqualTo(radius + 0.5 * finest).Within(1e-9), "starts just off the burst point, on its own direction");
        }
    }

    [Test]
    public void InternalBurstPlan_MergesFragmentsTooSmallForTheGrid_AndCapsTheSlugs()
    {
        const double cell = 0.15, finest = cell / 16;
        var many = InternalBurstPlanner.Plan(new InternalBurstSpec(2e7, 0.001, 100, 0.05, 1200), new Vec2d(0, 0), new Vec2d(0, -3000),
            new Vec2d(0, -1), cell, Slab, finest, 0);
        Assert.That(many.Fragments.Count, Is.LessThanOrEqualTo(InternalBurstPlanner.MaxSlugs));
        Assert.That(many.Fragments.Count, Is.LessThan(InternalBurstPlanner.MaxSlugs), "16 slugs would be under one finest particle across");
        Assert.That(2 * many.Fragments[0].RadiusM, Is.GreaterThanOrEqualTo(finest), "each slug is at least one finest particle across");
        Assert.That(many.FragmentsPerSlug, Is.EqualTo(100.0 / many.Fragments.Count).Within(1e-12));
        Assert.That(many.Fragments.Sum(f => f.MassKg!.Value), Is.EqualTo(many.FragmentSlabMassKg).Within(1e-12), "merging keeps the mass");

        var dust = InternalBurstPlanner.Plan(new InternalBurstSpec(2e7, 0.001, 1000, 1e-6, 1200), new Vec2d(0, 0), new Vec2d(0, -3000),
            new Vec2d(0, -1), cell, Slab, finest, 0);
        Assert.That(dust.Fragments, Has.Count.EqualTo(1), "dust-sized fragments merge down to one slug");

        var big = InternalBurstPlanner.Plan(new InternalBurstSpec(2e7, 0.001, 1000, 5, 1200), new Vec2d(0, 0), new Vec2d(0, -3000),
            new Vec2d(0, -1), cell, Slab, finest, 0);
        Assert.That(big.Fragments, Has.Count.EqualTo(InternalBurstPlanner.MaxSlugs), "at most MaxSlugs events");
    }

    [Test]
    public void InternalBurstPlan_NoFragments_OrNoYield()
    {
        var bare = InternalBurstPlanner.Plan(new InternalBurstSpec(5e7, 0.001), new Vec2d(0, 0), new Vec2d(0, -1000), new Vec2d(0, -1), 0.15, Slab, 0.01, 0);
        Assert.That(bare.Blast, Is.Not.Null);
        Assert.That(bare.Fragments, Is.Empty);
        Assert.That(bare.FragmentSlabMassKg, Is.EqualTo(0));
        var inert = InternalBurstPlanner.Plan(new InternalBurstSpec(0, 0.001, 10, 0.1, 500), new Vec2d(0, 0), new Vec2d(0, -1000), new Vec2d(0, -1), 0.15, Slab, 1e-4, 0);
        Assert.That(inert.Blast, Is.Null, "no filler, no blast");
        Assert.That(inert.Fragments, Has.Count.EqualTo(10), "the case still breaks up");
        var still = InternalBurstPlanner.Plan(new InternalBurstSpec(1e6, 0, 4, 0.1, 0), new Vec2d(0, 0), new Vec2d(0, 0), new Vec2d(0, -1), 0.15, Slab, 0.01, 0);
        Assert.That(still.Fragments, Is.Empty, "a slug with no speed is not launched");
    }

    // ---------------------------------------------------------------- APHE in the engine

    [Test]
    public void Aphe_BurstsAfterItsFuzeDelay_WithFragments_AndDoesMoreThanTheInertRound()
    {
        var inert = Run(TestScenes.Conformance(), null, Ap());
        var engine = TestScenes.Engine();
        using var prepared = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var aphe = engine.Resolve(prepared, TestScenes.Batch(Aphe()), DamageBudget.Unlimited);
        Assert.That(aphe.Status, Is.EqualTo(DamageStatus.Completed), aphe.Message);
        Assert.That(aphe.Message, Does.Contain("1/1 hit(s) simulated"));
        Assert.That(aphe.Message, Does.Contain("hit 0: burst (fuze, 1 ms after contact)"), aphe.Message);
        Assert.That(inert.Message, Does.Not.Contain("burst"), "a round without filler is a plain kinetic hit");
        Assert.That(Loss(aphe), Is.GreaterThan(Loss(inert)), $"APHE: {aphe.Message} | inert: {inert.Message}");
        Assert.That(aphe.Components.Count, Is.GreaterThan(inert.Components.Count), "the burst reaches slots off the round's line");

        var events = prepared.Harness!.Sim.Events;
        var blast = events.Single(e => e.Spec is BlastSpec);
        Assert.That(((BlastSpec)blast.Spec).Mode, Is.EqualTo(BlastMode.Gas));
        Assert.That(blast.Spec.Name, Is.EqualTo("hit0.burst"));
        var penetrator = events.First();
        Assert.That(blast.T0 - penetrator.T0, Is.GreaterThan(0.001), "after the flight to the hull and the fuze delay");
        // The burst is inside the hull (between the port and starboard plates).
        var spec = (BlastSpec)blast.Spec;
        Assert.That(spec.CenterYM, Is.InRange(-2.0, 2.0));
        var fragments = events.Where(e => e.Spec is ProjectileSpec p && p.Name.StartsWith("hit0.frag", StringComparison.Ordinal)).ToList();
        Assert.That(fragments, Is.Not.Empty, "the case fragments were launched");
        Assert.That(fragments.All(f => Math.Abs(f.T0 - blast.T0) < 1e-12), Is.True, "together with the blast");
    }

    [Test]
    public void Aphe_IsDeterministic()
    {
        var a = Run(TestScenes.Conformance(), null, Aphe());
        var b = Run(TestScenes.Conformance(), null, Aphe());
        Assert.That(b.Components.Select(c => (c.SlotId, c.NewHealth)), Is.EqualTo(a.Components.Select(c => (c.SlotId, c.NewHealth))));
    }

    [Test]
    public void Aphe_WithALongFuze_GoesOffWhereItStopsOrLeavesTheShip()
    {
        var r = Run(TestScenes.Conformance(), null, Aphe(fuzeS: 1, speed: 3000));
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        Assert.That(r.Message, Does.Match(@"hit 0: burst \((rest|exit|cap)"), r.Message);
        Assert.That(r.Message, Does.Not.Contain("burst (fuze"));
    }

    [Test]
    public void Aphe_ThatTouchesNothing_NeverArms()
    {
        // The conformance ship without its side plates: a line at x = 4.5 passes between the nose and the fore plate.
        var scene = TestScenes.Conformance("gap-hash");
        var slice = scene.Slices[0];
        var open = slice with { Blocks = slice.Blocks.Where(b => b.SlotId is not ("plate.port" or "plate.starboard")).ToList() };
        var gappy = scene with { Slices = new[] { open } };
        var through = new ImpactGeometry("plan", new Vec3d(4.5, 100, 0), new Vec3d(0, -1, 0));
        var hit = new KineticHit(through, 1, new Vec3d(0, -3000, 0)) { InternalBurst = new InternalBurstSpec(1e7, 0.001) };
        var r = Run(gappy, null, hit);
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        Assert.That(r.Message, Does.Contain("never touched the hull"), r.Message);
        Assert.That(r.Message, Does.Not.Contain("hit 0: burst"));
    }

    [Test]
    public void Aphe_RespectsTheWallTimeBudget()
    {
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.maxWallS"] = "0.000001" });
        var r = Run(engine, TestScenes.Conformance(), null, Aphe(), Hesh());
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Partial), r.Message);
        Assert.That(r.Message, Does.Contain("wall-time budget"));
    }

    [Test]
    public void APlainKineticHit_LaunchesOneEvent_AndNoBurst()
    {
        var engine = TestScenes.Engine();
        using var prepared = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var r = engine.Resolve(prepared, TestScenes.Batch(Ap()), DamageBudget.Unlimited);
        Assert.That(r.Message, Does.Not.Contain("burst"));
        Assert.That(prepared.Harness!.Sim.Events.Count(e => e.Spec is BlastSpec), Is.EqualTo(0));
        Assert.That(prepared.Harness.Sim.Events.Count(e => e.Spec is ProjectileSpec p && p.Name == "hit0"), Is.EqualTo(1));
    }

    // ---------------------------------------------------------------- mixed batches and the replay

    [Test]
    public void MixedBatch_KineticBeamHeshAndAphe_AllRun()
    {
        var beam = new BeamHit(TestScenes.FromFore, 5e9, 1, 700, 0.05);
        var r = Run(TestScenes.Conformance(), null, TestScenes.Slug(TestScenes.FromFore), beam, Hesh(), Aphe());
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        Assert.That(r.Message, Does.Contain("4/4 hit(s) simulated"));
        Assert.That(r.Message, Does.Contain("hit 3: burst"));
        Assert.That(r.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.fore").And.Some.EqualTo("plate.port"));
    }

    [Test]
    public void Replay_ShowsTheBurst_TheFragments_AndTheBlast()
    {
        var budget = new DamageBudget(Replay: new ReplayBudget(ReplayDetail.Full));
        var r = Run(TestScenes.Conformance(), budget, Aphe(), Hesh());
        Assert.That(r.Status, Is.EqualTo(DamageStatus.Completed), r.Message);
        var replay = r.Replay!;
        Assert.That(replay.Moments.Select(m => m.Label), Has.Some.StartsWith("hit 0: burst (fuze"));
        Assert.That(replay.Tracks.Select(t => t.TrackId), Has.Some.EqualTo("hit0").And.Some.EqualTo("hit0.burst").And.Some.EqualTo("hit1"));
        Assert.That(replay.Tracks.Single(t => t.TrackId == "hit0").Kind, Is.EqualTo("projectile"));
        Assert.That(replay.Tracks.Single(t => t.TrackId == "hit0.burst").Kind, Is.EqualTo("blast"));
        Assert.That(replay.Tracks.Single(t => t.TrackId == "hit1").Kind, Is.EqualTo("blast"), "the HESH charge");
        var fragments = replay.Tracks.Where(t => t.Kind == "fragment").ToList();
        Assert.That(fragments, Is.Not.Empty);
        Assert.That(fragments.Any(f => f.PositionsM.Count > 1), Is.True, "the fragments are followed");
        var burstT = replay.Tracks.Single(t => t.TrackId == "hit0.burst").TimesS.Single();
        Assert.That(fragments.All(f => Math.Abs(f.TimesS[0] - burstT) < 1e-9), Is.True, "they start at the burst");
        foreach (var t in replay.Tracks)
            for (int i = 1; i < t.TimesS.Count; i++)
                Assert.That(t.TimesS[i], Is.GreaterThan(t.TimesS[i - 1]), t.TrackId);
        Assert.That(replay.Frames.Any(f => f.Rays is { Count: > 0 }), Is.True, "the blast's line to the hull is drawn while it is watched");
        Assert.That(replay.Keyframes, Is.Not.Empty);

        // Recording never changes the result.
        var plain = Run(TestScenes.Conformance(), null, Aphe(), Hesh());
        Assert.That(plain.Components.Select(c => (c.SlotId, c.NewHealth)), Is.EqualTo(r.Components.Select(c => (c.SlotId, c.NewHealth))));
    }

    /// <summary>
    /// An 8 m × 4 m hull of 1 cm steel plates round a 3 m × 2.4 m steel tank (5 cm walls), full of water or empty (vacuum inside).
    /// </summary>
    internal static ShipScene TankShip(bool filled, string hash = "tank-ship")
    {
        var steel = new MaterialProfile("steel", 7900, 500, 16.3, 1673, 215e6, 505e6, 201, 0.6);
        var water = new MaterialProfile("water", 1000, 4186, 0.6, 273, 0, 0, 0);
        const double t = 0.01;
        var blocks = new List<SceneBlock>
        {
            new("tank", BlockShape.RectangleShell, new Rect2d(-1.5, -1.2, 3, 2.4), "steel", BondKind.Welded, BlockContents.Structure, 900, 0.05),
            new("plate.fore", BlockShape.Rectangle, new Rect2d(4 - t, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 40, t),
            new("plate.aft", BlockShape.Rectangle, new Rect2d(-4, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 40, t),
            new("plate.port", BlockShape.Rectangle, new Rect2d(-4, 2 - t, 8, t), "steel", BondKind.Welded, BlockContents.Armor, 90, t),
            new("plate.starboard", BlockShape.Rectangle, new Rect2d(-4, -2, 8, t), "steel", BondKind.Welded, BlockContents.Armor, 90, t),
        };
        if (filled)
            blocks.Insert(1, new("tank", BlockShape.Rectangle, new Rect2d(-1.45, -1.15, 2.9, 2.3), "water", BondKind.Loose, BlockContents.Fuel, 6000));
        var outline = new[] { new Vec2d(4, 2), new Vec2d(-4, 2), new Vec2d(-4, -2), new Vec2d(4, -2) };
        var slice = new SceneSlice("plan", 8, 4, 2, outline, blocks);
        return new ShipScene("tank-design", 1, hash + (filled ? "-full" : "-empty"), new[] { steel, water }, new[] { slice }, 0.25);
    }
}
