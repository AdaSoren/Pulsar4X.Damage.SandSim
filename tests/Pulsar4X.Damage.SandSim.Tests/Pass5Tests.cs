using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>0.5.0: SandSim records event frames only when a replay is asked for, with the same damage either way.</summary>
public class Pass5Tests
{
    static DamageEvent[] MixedHits() => new DamageEvent[]
    {
        TestScenes.Slug(TestScenes.FromFore, 2),
        new BeamHit(TestScenes.FromFore, 5e9, 1, 700, 0.05),
        new BlastHit(TestScenes.FromPort, 3e7, 0, "hesh") { IsContact = true, PadRadiusM = 0.15 },
    };

    static (DamageResult Result, int Frames, bool Recording) Resolve(DamageBudget budget)
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        Assert.That(s.Error, Is.Null);
        var result = engine.Resolve(s, TestScenes.Batch(MixedHits()), budget);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        var sim = s.Harness!.Sim;
        return (result, sim.Events.Sum(e => e.Frames.Count), s.Harness.RecordFrames);
    }

    [Test]
    public void WithoutAReplay_SandSimKeepsNoFrames_AndTheDamageIsTheSame()
    {
        var plain = Resolve(DamageBudget.Unlimited);
        var full = Resolve(new DamageBudget(Replay: new ReplayBudget(ReplayDetail.Full)));
        Assert.That(plain.Recording, Is.False, "no replay asked for: frames are not recorded");
        Assert.That(plain.Frames, Is.EqualTo(0));
        Assert.That(plain.Result.Replay, Is.Null);
        Assert.That(full.Recording, Is.True, "a replay asked for: frames are recorded");
        Assert.That(full.Frames, Is.GreaterThan(0));
        Assert.That(full.Result.Replay!.Frames, Is.Not.Empty);
        Assert.That(plain.Result.Components, Is.Not.Empty);
        Assert.That(full.Result.Components, Is.EqualTo(plain.Result.Components), "the same slots and the same health, to the bit");
    }

    [Test]
    public void TheSameScene_RecordsAgain_WhenALaterResolveAsksForAReplay()
    {
        var engine = TestScenes.Engine();
        using var s = (SandSimDamageScene)engine.PrepareScene(TestScenes.Conformance(), null);
        engine.Resolve(s, TestScenes.Batch(TestScenes.Slug(TestScenes.FromFore, 1)), DamageBudget.Unlimited);
        Assert.That(s.Harness!.Sim.Events.Sum(e => e.Frames.Count), Is.EqualTo(0));
        var r = engine.Resolve(s, TestScenes.Batch(TestScenes.Slug(TestScenes.FromPort, 1)), new DamageBudget(Replay: new ReplayBudget(ReplayDetail.Full)));
        Assert.That(r.Replay, Is.Not.Null);
        Assert.That(r.Replay!.Frames.Count, Is.GreaterThan(2), "frames of the second hit");
    }
}
