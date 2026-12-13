using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim.Tests;

public class ThreadsTests
{
    static int Auto => Math.Min(Math.Max(1, Environment.ProcessorCount), 6);

    static SandSimOptions Parse(int contextThreads, params (string Key, string Value)[] pairs)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in pairs) d[k] = v;
        return SandSimOptions.Parse(d, contextThreads);
    }

    [Test]
    public void Omitted_IsAuto()
    {
        Assert.That(Auto, Is.GreaterThan(1), "this machine has more than one logical processor");
        Assert.That(Parse(0).Threads, Is.EqualTo(Auto));
        Assert.That(SandSimOptions.Parse(null, 0).Threads, Is.EqualTo(Auto));
    }

    [TestCase("auto")]
    [TestCase("Auto")]
    [TestCase("AUTO")]
    [TestCase("0")]
    public void AutoOrZero_IsAuto(string value)
    {
        Assert.That(Parse(1, ("threads", value)).Threads, Is.EqualTo(Auto));
        Assert.That(Parse(1, ("sand.threads", value)).Threads, Is.EqualTo(Auto));
    }

    [Test]
    public void Auto_IsTheLogicalProcessors_CappedAtSix()
    {
        Assert.That(SandSimOptions.AutoThreadsCap, Is.EqualTo(6));
        Assert.That(SandSimOptions.AutoThreads, Is.EqualTo(Math.Min(Environment.ProcessorCount, 6)));
        Assert.That(SandSimOptions.AutoThreads, Is.InRange(1, 6));
    }

    [TestCase(8)]
    [TestCase(16)]
    [TestCase(32)]
    public void AnExplicitCount_AboveTheAutoCap_IsKept(int n)
    {
        string v = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(Parse(0, ("threads", v)).Threads, Is.EqualTo(n), "threads");
        Assert.That(Parse(0, ("sand.threads", v)).Threads, Is.EqualTo(n), "sand.threads");
        Assert.That(Parse(n).Threads, Is.EqualTo(n), "the context's ThreadCount (Pulsar's per-CPU tuner)");
    }

    [TestCase("1", 1)]
    [TestCase("4", 4)]
    public void ExactCount_IsUsed(string value, int expected)
    {
        Assert.That(Parse(1, ("threads", value)).Threads, Is.EqualTo(expected));
        Assert.That(Parse(1, ("sand.threads", value)).Threads, Is.EqualTo(expected));
    }

    [Test]
    public void Keys_AreCaseInsensitive_AndThreadsWinsOverSandThreads()
    {
        Assert.That(Parse(1, ("THREADS", "4")).Threads, Is.EqualTo(4));
        Assert.That(Parse(1, ("Sand.Threads", "4")).Threads, Is.EqualTo(4));
        Assert.That(Parse(1, ("threads", "4"), ("sand.threads", "2")).Threads, Is.EqualTo(4));
        Assert.That(Parse(1, ("threads", "auto"), ("sand.threads", "2")).Threads, Is.EqualTo(Auto));
        Assert.That(Parse(1, ("threads", "nonsense"), ("sand.threads", "2")).Threads, Is.EqualTo(2), "bad threads falls back to sand.threads");
    }

    [TestCase("-3")]
    [TestCase("many")]
    [TestCase("")]
    [TestCase("2.5")]
    [TestCase("99999")]
    public void InvalidValues_AreIgnored_AndNoted(string value)
    {
        var o = Parse(0, ("threads", value));
        Assert.That(o.Threads, Is.EqualTo(Auto), "falls back to context ThreadCount 0 = auto");
        Assert.That(Parse(1, ("threads", value)).Threads, Is.EqualTo(1), "falls back to context ThreadCount 1");
        Assert.That(o.Ignored, Does.Contain("threads"));
    }

    [Test]
    public void ContextThreadCount_IsUsedWhenNoOptionIsSet()
    {
        Assert.That(Parse(3).Threads, Is.EqualTo(3));
        Assert.That(Parse(1).Threads, Is.EqualTo(1), "ThreadCount 1 = single thread");
        Assert.That(Parse(3, ("threads", "1")).Threads, Is.EqualTo(1));
        Assert.That(Parse(1, ("threads", "auto")).Threads, Is.EqualTo(Auto));
        Assert.That(Parse(1, ("sand.threads", "4")).Threads, Is.EqualTo(4));
        Assert.That(Parse(0).Threads, Is.EqualTo(Auto));
        Assert.That(Parse(-1).Threads, Is.EqualTo(Auto));
    }

    [Test]
    public void SetWorkers_SetsTheWorkerCapAndSandSimsParallelLimit()
    {
        var sim = new Simulation(SimData.LoadDefault());
        var field = typeof(Simulation).GetField("_par", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null, "SandSim's private ParallelOptions field");
        foreach (int n in new[] { 1, 3, Auto })
        {
            SandSimDamageScene.SetWorkers(sim, n);
            Assert.That(sim.Workers, Is.EqualTo(n));
            Assert.That(((ParallelOptions)field!.GetValue(sim)!).MaxDegreeOfParallelism, Is.EqualTo(n));
        }
    }
}
