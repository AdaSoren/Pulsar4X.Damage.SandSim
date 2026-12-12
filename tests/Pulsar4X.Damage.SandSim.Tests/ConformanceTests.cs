using Pulsar4X.Damage.Abstractions;
using Pulsar4X.Tests.Damage;
using NUnit.Framework;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>Pulsar's conformance checks (vendored DamageEngineConformanceTestsBase) against the SandSim engine.</summary>
[TestFixture]
public class SandSimConformanceTests : DamageEngineConformanceTestsBase
{
    protected override IDamageEngineFactory CreateFactory() => new TestFactory();
}
