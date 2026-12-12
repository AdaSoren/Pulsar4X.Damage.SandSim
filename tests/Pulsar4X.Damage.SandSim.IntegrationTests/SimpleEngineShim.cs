using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage;

// Pulsar's loader and registry name the built-in engine ("simple", always registered, the fallback). Its real implementation
// lives in GameEngine with many dependencies; these stand-ins carry what the loader and registry use: the id and a factory.

/// <summary>Stand-in for GameEngine's SimpleDamageEngine: the id the loader reserves, and a do-nothing engine.</summary>
public sealed class SimpleDamageEngine : IDamageEngine
{
    public const string EngineId = "simple";

    public static DamageEngineInfo StaticInfo { get; } = new(EngineId, "shim", "Simple (test stand-in)", DamageCaps.Kinetic, DamageCost.Instant);

    public DamageEngineInfo Info => StaticInfo;

    public IDamageScene PrepareScene(ShipScene scene, ShipDamageState? prior) => new Scene(scene.SceneHash);

    public DamageResult Resolve(IDamageScene scene, DamageBatch batch, DamageBudget budget) => DamageResult.Empty(EngineId);

    public ShipDamageState? CaptureState(IDamageScene scene) => null;

    sealed class Scene : IDamageScene
    {
        public Scene(string hash) => SceneHash = hash;
        public string SceneHash { get; }
        public void Dispose() { }
    }
}

/// <summary>Stand-in for GameEngine's SimpleDamageEngineFactory.</summary>
public sealed class SimpleDamageEngineFactory : IDamageEngineFactory
{
    public DamageEngineInfo Info => SimpleDamageEngine.StaticInfo;
    public IDamageEngine Create(DamageEngineContext context) => new SimpleDamageEngine();
}
