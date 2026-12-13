using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim.Tests;

[TestFixture]
public class EngineTests
{
    static DamageResult Run(SandSimDamageEngine engine, ShipScene scene, ShipDamageState? prior, DamageBudget? budget, params DamageEvent[] hits)
    {
        using var prepared = engine.PrepareScene(scene, prior);
        return engine.Resolve(prepared, TestScenes.Batch(hits), budget ?? DamageBudget.Unlimited);
    }

    [Test]
    public void Info_IsTheSandSimEngine()
    {
        var info = new SandSimDamageEngine().Info;
        Assert.That(info.Id, Is.EqualTo("sandsim"));
        Assert.That(info.Version, Is.EqualTo(SandSimDamageEngine.EngineVersion));
        Assert.That(info.Cost, Is.EqualTo(DamageCost.Slow));
        Assert.That(info.Has(DamageCaps.Kinetic | DamageCaps.Deferred | DamageCaps.PriorHealth | DamageCaps.Deterministic), Is.True);
        Assert.That(info.Has(DamageCaps.Beam), Is.True, "Pass 3 resolves beam hits too");
        Assert.That(info.Has(DamageCaps.Blast), Is.True, "0.4.0 resolves blasts, HESH and APHE bursts too");
        Assert.That(info.Has(DamageCaps.StateBlob), Is.False);
    }

    [Test]
    public void AKineticHit_DamagesWhatItPassesThrough_AndNothingElse()
    {
        // From port at x = -0.5, travelling to starboard: through the port plate and both middle blocks only.
        var result = Run(TestScenes.Engine(), TestScenes.Conformance(), null, null, TestScenes.Slug(TestScenes.FromPort, massKg: 1));
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        var middle = result.Components.Single(c => c.SlotId == "middle");
        Assert.That(middle.PriorHealth, Is.EqualTo(1f));
        Assert.That(middle.NewHealth, Is.LessThan(1f));
        Assert.That(result.Components.Select(c => c.SlotId), Has.No.Member("nose").And.No.Member("tail"));
    }

    [Test]
    public void AHeavierHit_DoesMoreDamage()
    {
        var engine = TestScenes.Engine();
        float Health(double mass) =>
            Run(engine, TestScenes.Conformance(), null, null, TestScenes.Slug(TestScenes.FromFore, mass))
                .Components.SingleOrDefault(c => c.SlotId == "nose")?.NewHealth ?? 1f;
        // (Below ~0.5 kg the 1 cm steel fore plate breaks the slug up at 20 km/s and the nose 1 m behind it is barely touched.)
        float light = Health(1), heavy = Health(10);
        Assert.That(light, Is.LessThan(1f), "a 1 kg slug at 20 km/s damages the nose");
        Assert.That(heavy, Is.LessThan(light));
    }

    [Test]
    public void AMiss_ChangesNothing()
    {
        var past = new ImpactGeometry("plan", new Vec3d(100, 10, 0), new Vec3d(-1, 0, 0)); // 10 m to port of the ship, flying fore to aft
        var away = new ImpactGeometry("plan", new Vec3d(100, 0, 0), new Vec3d(1, 0, 0)); // fore of the ship, flying away from it
        var result = Run(TestScenes.Engine(), TestScenes.Conformance(), null, null, TestScenes.Slug(past), TestScenes.Slug(away));
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed));
        Assert.That(result.Components, Is.Empty);
        Assert.That(result.Message, Does.Contain("misses the ship"));
    }

    [Test]
    public void AHitStraightDownTheZAxis_IsSentTowardsTheCentre()
    {
        var fromAbove = new ImpactGeometry("plan", new Vec3d(3, 0, 50), new Vec3d(0, 0, -1));
        var result = Run(TestScenes.Engine(), TestScenes.Conformance(), null, null,
            new KineticHit(fromAbove, 1, new Vec3d(0, 0, -20000)));
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        Assert.That(result.Components.Select(c => c.SlotId), Does.Contain("nose"));
    }

    [Test]
    public void PriorHealth_IsTheStartingPoint_AndScalesTheResult()
    {
        var engine = TestScenes.Engine();
        var fresh = Run(engine, TestScenes.Conformance(), null, null, TestScenes.Slug(TestScenes.FromPort)).Components.Single(c => c.SlotId == "middle");
        var prior = TestScenes.Health(new Dictionary<string, float> { ["middle"] = 0.8f, ["nose"] = 0.5f });
        var result = Run(engine, TestScenes.Conformance(), prior, null, TestScenes.Slug(TestScenes.FromPort));
        var middle = result.Components.Single(c => c.SlotId == "middle");
        Assert.That(middle.PriorHealth, Is.EqualTo(0.8f));
        Assert.That(middle.NewHealth, Is.LessThan(0.8f));
        Assert.That(middle.NewHealth, Is.LessThanOrEqualTo(0.8f * fresh.NewHealth + 1e-6f), "a weakened part loses at least as large a share");
        Assert.That(result.Components.Select(c => c.SlotId), Has.No.Member("nose"), "untouched slots are not reported");
    }

    [Test]
    public void ASlotDestroyedBefore_IsNotInTheWorld_AndStaysDestroyed()
    {
        var prior = TestScenes.Health(new Dictionary<string, float> { ["nose"] = 0f });
        var result = Run(TestScenes.Engine(), TestScenes.Conformance(), prior, null, TestScenes.Slug(TestScenes.FromFore, 10));
        Assert.That(result.Components.Select(c => c.SlotId), Has.No.Member("nose"));
        Assert.That(result.Components.Single(c => c.SlotId == "middle").NewHealth, Is.LessThan(1f), "with the nose gone the hit reaches the middle");
    }

    [Test]
    public void MultiSlotHealth_IsTheMassWeightedMeanOfItsBlocks()
    {
        // From port at x = -0.5 through both middle blocks; the 300 kg top block and the 700 kg bottom block.
        var engine = TestScenes.Engine();
        using var prepared = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        var result = engine.Resolve(prepared, TestScenes.Batch(TestScenes.Slug(TestScenes.FromPort)), DamageBudget.Unlimited);
        var top = prepared.Plan!.Blocks.Single(b => b.Index == 1).ComponentId;
        var bottom = prepared.Plan.Blocks.Single(b => b.Index == 2).ComponentId;
        double expected = (300 * prepared.ComponentHealth[top] + 700 * prepared.ComponentHealth[bottom]) / 1000;
        Assert.That(result.Components.Single(c => c.SlotId == "middle").NewHealth, Is.EqualTo((float)expected).Within(1e-5));
    }

    [Test]
    public void SecondResolve_OnTheSameScene_StartsWhereTheFirstEnded()
    {
        var engine = TestScenes.Engine();
        using var prepared = engine.PrepareScene(TestScenes.Conformance(), null);
        var first = engine.Resolve(prepared, TestScenes.Batch(TestScenes.Slug(TestScenes.FromPort)), DamageBudget.Unlimited);
        var second = engine.Resolve(prepared, TestScenes.Batch(TestScenes.Slug(new ImpactGeometry("plan", new Vec3d(0.5, 100, 0), new Vec3d(0, -1, 0)))), DamageBudget.Unlimited);
        var a = first.Components.Single(c => c.SlotId == "middle");
        var b = second.Components.Single(c => c.SlotId == "middle");
        Assert.That(b.PriorHealth, Is.EqualTo(a.NewHealth));
        Assert.That(b.NewHealth, Is.LessThan(b.PriorHealth));
    }

    [Test]
    public void SameSeed_SameResult_AcrossEnginesAndThreadCounts()
    {
        var hits = new DamageEvent[] { TestScenes.Slug(TestScenes.FromFore, 2), TestScenes.Slug(TestScenes.FromPort, 0.5) };
        DamageResult Once(int threads) => Run(TestScenes.Engine(threads: threads), TestScenes.RealKeys(), null, null, hits);
        var one = Once(1);
        Assert.That(one.Components, Is.Not.Empty);
        Assert.That(Once(1).Components, Is.EqualTo(one.Components));
        Assert.That(Once(4).Components, Is.EqualTo(one.Components), "SandSim gives the same result on any thread count");
    }

    [Test]
    public void ResolveAsync_RunsOffTheCallingThread_AndMatchesResolve()
    {
        var log = new List<string>();
        var engine = TestScenes.Engine(log: log);
        int caller = Environment.CurrentManagedThreadId;
        int? worker = null;
        engine.Configure(new DamageEngineContext(new Dictionary<string, string>(), 1, line =>
        {
            if (line.Contains("hit(s) simulated")) worker = Environment.CurrentManagedThreadId;
        }));
        using var a = engine.PrepareScene(TestScenes.Conformance(), null);
        var async = engine.ResolveAsync(a, TestScenes.Batch(TestScenes.Slug(TestScenes.FromPort)), DamageBudget.Unlimited).GetAwaiter().GetResult();
        Assert.That(worker, Is.Not.Null.And.Not.EqualTo(caller));
        using var b = engine.PrepareScene(TestScenes.Conformance(), null);
        var sync = engine.Resolve(b, TestScenes.Batch(TestScenes.Slug(TestScenes.FromPort)), DamageBudget.Unlimited);
        Assert.That(async.Components, Is.EqualTo(sync.Components));
    }

    [Test]
    public void WallTimeBudget_GivesAPartialResult()
    {
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.stepS"] = "1e-5" });
        var budget = new DamageBudget(MaxWallTime: TimeSpan.FromMilliseconds(1));
        var result = Run(engine, TestScenes.Conformance(), null, budget, TestScenes.Slug(TestScenes.FromFore), TestScenes.Slug(TestScenes.FromPort));
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Partial), result.Message);
        Assert.That(result.Message, Does.Contain("budget"));
        Assert.That(result.Components, Has.All.Matches<ComponentDamage>(c => c.NewHealth <= c.PriorHealth));
    }

    [Test]
    public void TheEnginesOwnWallCap_AlsoGivesPartial()
    {
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.maxWallS"] = "0.001", ["sand.stepS"] = "1e-5" });
        var result = Run(engine, TestScenes.Conformance(), null, null, TestScenes.Slug(TestScenes.FromFore));
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Partial), result.Message);
    }

    [Test]
    public void Cancellation_GivesCancelled_BeforeAndDuringTheResolve()
    {
        var engine = TestScenes.Engine(new Dictionary<string, string> { ["sand.stepS"] = "1e-6", ["sand.maxEventSimS"] = "1" });
        using var scene = engine.PrepareScene(TestScenes.Conformance(), null);
        var batch = TestScenes.Batch(TestScenes.Slug(TestScenes.FromFore));

        var before = engine.ResolveAsync(scene, batch, DamageBudget.Unlimited, new CancellationToken(true));
        Assert.That(before.IsCompletedSuccessfully, Is.True);
        Assert.That(before.Result.Status, Is.EqualTo(DamageStatus.Cancelled));
        Assert.That(before.Result.Components, Is.Empty);

        using var cts = new CancellationTokenSource();
        var during = engine.ResolveAsync(scene, batch, DamageBudget.Unlimited, cts.Token);
        Thread.Sleep(100);
        Assert.That(during.IsCompleted, Is.False, "a million micro-steps take a while");
        cts.Cancel();
        Assert.That(during.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(during.Result.Status, Is.EqualTo(DamageStatus.Cancelled));
        Assert.That(during.Result.Components, Is.Empty);
    }

    [Test]
    public void MalformedInput_GivesFailed_NeverAnException()
    {
        var engine = TestScenes.Engine();
        using var scene = engine.PrepareScene(TestScenes.Conformance(), null);
        Assert.That(engine.Resolve(scene, null!, DamageBudget.Unlimited).Status, Is.EqualTo(DamageStatus.Failed));
        Assert.That(engine.Resolve(new ForeignScene(), TestScenes.Batch(), DamageBudget.Unlimited).Status, Is.EqualTo(DamageStatus.Failed));
        Assert.That(engine.Resolve(null!, TestScenes.Batch(), DamageBudget.Unlimited).Status, Is.EqualTo(DamageStatus.Failed));
        Assert.That(engine.Resolve(scene, TestScenes.Batch(), null!).Status, Is.EqualTo(DamageStatus.Completed), "a null budget is unlimited");

        var nonsense = new KineticHit(new ImpactGeometry(null, new Vec3d(double.NaN, 0, 0), new Vec3d(-1, 0, 0)), double.NaN, new Vec3d(-1, 0, 0));
        var weird = engine.Resolve(scene, TestScenes.Batch(nonsense, null!), DamageBudget.Unlimited);
        Assert.That(weird.Status, Is.EqualTo(DamageStatus.Completed));
        Assert.That(weird.Components, Is.Empty);

        scene.Dispose();
        Assert.That(engine.Resolve(scene, TestScenes.Batch(), DamageBudget.Unlimited).Status, Is.EqualTo(DamageStatus.Failed), "disposed");
    }

    [Test]
    public void UnsupportedHitKinds_AreSkippedAndNoted()
    {
        var odd = new OddHit(TestScenes.FromPort);
        var result = Run(TestScenes.Engine(), TestScenes.Conformance(), null, null, odd);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed));
        Assert.That(result.Components, Is.Empty);
        Assert.That(result.Message, Does.Contain("OddHit is not supported"));
        Assert.That(SandSimDamageEngine.EngineInfo.Has(odd.RequiredCap), Is.False, "Pulsar would send it to the simple engine");
    }

    /// <summary>A hit kind the engine does not declare (it needs breaches), as a future contract might add.</summary>
    sealed record OddHit(ImpactGeometry Impact) : DamageEvent(Impact)
    {
        public override double IncomingEnergyJ => 1e6;
        public override DamageCaps RequiredCap => DamageCaps.Breaches;
    }

    [Test]
    public void ProjectileMaterial_FromTheScene_WhenItIsASolid()
    {
        var scene = TestScenes.RealKeys();
        var plan = ScenePlan.Build(scene, null, SandSimOptions.Parse(null, 1), TestScenes.Engine().Data.Materials);
        var data = TestScenes.Engine().Data;
        var ti = KineticPlanner.Plan(new KineticHit(TestScenes.FromFore, 1, new Vec3d(-5000, 0, 0), "armor:aluminium"), plan, data.Materials, "steel",
            plan.Profiles["armor:aluminium"], data.Config.SlabDepthM, 0);
        Assert.That(ti.Spec!.Material, Is.EqualTo("aluminium"));
        var lox = KineticPlanner.Plan(new KineticHit(TestScenes.FromFore, 1, new Vec3d(-5000, 0, 0), "lox"), plan, data.Materials, "steel",
            plan.Profiles["lox"], data.Config.SlabDepthM, 0);
        Assert.That(lox.Spec!.Material, Is.EqualTo("steel"), "a liquid is no projectile");
        // a 1 kg aluminium sphere: r = (3 m / 4 pi rho)^(1/3); slab mass m * slab / 2r
        double r = Math.Cbrt(3 / (4 * Math.PI * 2700));
        Assert.That(ti.Spec.MassKg, Is.EqualTo(1 * data.Config.SlabDepthM / (2 * r)).Within(1e-9));
        Assert.That(ti.Spec.SpeedMs, Is.EqualTo(5000));
        Assert.That(ti.Spec.DirectionDeg, Is.EqualTo(180).Within(1e-9));
    }

    [Test]
    public void CaptureState_IsNull()
    {
        var engine = TestScenes.Engine();
        using var scene = engine.PrepareScene(TestScenes.Conformance(), null);
        Assert.That(engine.CaptureState(scene), Is.Null);
    }

    sealed class ForeignScene : IDamageScene
    {
        public string SceneHash => "x";
        public void Dispose() { }
    }
}
