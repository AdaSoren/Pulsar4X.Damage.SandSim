using System.Collections.Generic;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim.Tests;

[TestFixture]
public class OptionsTests
{
    [Test]
    public void Defaults_WithNoOptions()
    {
        var o = SandSimOptions.Parse(new Dictionary<string, string>(), 1);
        Assert.That(o.Threads, Is.EqualTo(1), "no option: context ThreadCount 1 = single thread");
        Assert.That(o.CellM, Is.EqualTo(0), "0 = the scene's CellHintM, capped at 0.15 m");
        Assert.That(o.ReportArmor, Is.Null, "auto");
        Assert.That(o.MaxCells, Is.EqualTo(250_000));
        Assert.That(o.MaxWallS, Is.EqualTo(20));
        Assert.That(o.Native, Is.True);
        Assert.That(o.SimConfig, Is.Empty);
        Assert.That(o.Ignored, Is.Empty);
        Assert.That(SandSimOptions.Parse(null, 0).Threads, Is.EqualTo(SandSimOptions.AutoThreads));
        Assert.That(SandSimOptions.Parse(null, 1).Threads, Is.EqualTo(1));
    }

    [Test]
    public void ReadsSandKeys_CaseInsensitive_AndTheThreadCount()
    {
        var o = SandSimOptions.Parse(new Dictionary<string, string>
        {
            ["sand.cellM"] = "0.125",
            ["SAND.MaxCells"] = "40000",
            ["sand.maxEventSimS"] = "0.01",
            ["sand.maxWallS"] = "5",
            ["sand.destroyedBelow"] = "0.1",
            ["sand.projectileMaterial"] = "titanium",
            ["sand.native"] = "false",
            ["sand.highFidelity"] = "True",
        }, 4);
        Assert.That(o.Threads, Is.EqualTo(4));
        Assert.That(o.CellM, Is.EqualTo(0.125));
        Assert.That(o.MaxCells, Is.EqualTo(40000));
        Assert.That(o.MaxEventSimS, Is.EqualTo(0.01));
        Assert.That(o.MaxWallS, Is.EqualTo(5));
        Assert.That(o.DestroyedBelow, Is.EqualTo(0.1));
        Assert.That(o.ProjectileMaterial, Is.EqualTo("titanium"));
        Assert.That(o.Native, Is.False);
        Assert.That(o.HighFidelity, Is.True);
        Assert.That(SandSimOptions.Parse(new Dictionary<string, string> { ["sand.threads"] = "3" }, 1).Threads, Is.EqualTo(3));
    }

    [Test]
    public void ReportArmor_IsAutoTrueOrFalse()
    {
        bool? Read(string v, out List<string> ignored)
        {
            var o = SandSimOptions.Parse(new Dictionary<string, string> { ["sand.reportArmor"] = v }, 1);
            ignored = o.Ignored;
            return o.ReportArmor;
        }
        Assert.That(Read("true", out var ig), Is.True);
        Assert.That(ig, Is.Empty);
        Assert.That(Read("False", out ig), Is.False);
        Assert.That(Read(" AUTO ", out ig), Is.Null);
        Assert.That(ig, Is.Empty);
        Assert.That(Read("sometimes", out ig), Is.Null);
        Assert.That(ig, Is.EqualTo(new[] { "sand.reportArmor" }));
        Assert.That(SandSimOptions.Parse(new Dictionary<string, string> { ["sand.reportArmor"] = "true" }, 1).ToString(), Does.Contain("reportArmor=true"));
    }

    [Test]
    public void SimConfigKeys_GoToSandSim()
    {
        var o = SandSimOptions.Parse(new Dictionary<string, string> { ["sand.DustMaxMassKg"] = "2.5", ["sand.particleBudget"] = "8000" }, 1);
        Assert.That(o.SimConfig.Keys, Is.EquivalentTo(new[] { "DustMaxMassKg", "ParticleBudget" }));
        var cfg = new SimConfig();
        o.ApplyTo(cfg);
        Assert.That(cfg.DustMaxMassKg, Is.EqualTo(2.5f));
        Assert.That(cfg.ParticleBudget, Is.EqualTo(8000));
    }

    [Test]
    public void NativeFalse_TurnsEveryCKernelOff()
    {
        var cfg = new SimConfig();
        SandSimOptions.Parse(new Dictionary<string, string> { ["sand.native"] = "false" }, 1).ApplyTo(cfg);
        Assert.That(new[] { cfg.CThermal, cfg.CLoose, cfg.CGas, cfg.CContacts, cfg.CSolve, cfg.CHealth, cfg.CDust }, Has.All.False);
    }

    [Test]
    public void UnknownAndBadKeys_AreIgnoredAndNoted_OtherEnginesKeysAreNotOurs()
    {
        var o = SandSimOptions.Parse(new Dictionary<string, string>
        {
            ["sand.noSuchThing"] = "1",
            ["sand.cellM"] = "banana",
            ["sand.maxCells"] = "-5",
            ["sand.DustMaxMassKg"] = "lots",
            ["DustMaxMassKg"] = "3",
            ["other.cellM"] = "9",
        }, 1);
        Assert.That(o.Ignored, Is.EquivalentTo(new[] { "sand.noSuchThing", "sand.cellM", "sand.maxCells", "sand.DustMaxMassKg" }));
        Assert.That(o.CellM, Is.EqualTo(0));
        Assert.That(o.MaxCells, Is.EqualTo(250_000));
        Assert.That(o.SimConfig, Is.Empty);
    }

    [Test]
    public void Configure_ReadsTheContext_AndLogs()
    {
        var log = new List<string>();
        var engine = new SandSimDamageEngine();
        Assert.That(engine.Configured, Is.False);
        engine.Configure(new DamageEngineContext(new Dictionary<string, string> { ["sand.DustMaxMassKg"] = "0.5", ["sand.bogus"] = "x" }, 2, log.Add));
        Assert.That(engine.Configured, Is.True);
        Assert.That(engine.Options.Threads, Is.EqualTo(2));
        Assert.That(engine.Data.Config.DustMaxMassKg, Is.EqualTo(0.5f));
        Assert.That(log, Has.Some.Contains("ignored options: sand.bogus"));
        Assert.That(log, Has.Some.Contains("configured:"));
        Assert.That(log, Has.Some.Contains("C core"));
    }

    [Test]
    public void ALogSinkThatThrows_DoesNotBreakTheEngine()
    {
        var engine = new SandSimDamageEngine();
        Assert.DoesNotThrow(() => engine.Configure(new DamageEngineContext(new Dictionary<string, string>(), 1, _ => throw new System.Exception("sink"))));
        using var scene = engine.PrepareScene(TestScenes.Conformance(), null);
        var result = engine.Resolve(scene, TestScenes.Batch(), DamageBudget.Unlimited);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed));
    }
}
