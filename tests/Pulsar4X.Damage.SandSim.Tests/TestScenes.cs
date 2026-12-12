using System;
using System.Collections.Generic;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim.Tests;

/// <summary>Scenes, hits and engines shared by the tests.</summary>
internal static class TestScenes
{
    /// <summary>Pulsar's conformance ship: 10 m × 4 m, steel plates round a nose, a two-block middle and a ring tail.</summary>
    public static ShipScene Conformance(string hash = "test-hash-1")
    {
        var steel = new MaterialProfile("steel", 7900, 500, 16.3, 1673, 215e6, 505e6, 201, 0.6);
        var parts = new MaterialProfile("parts", 2000, 700, 50, 1200, 200e6, 300e6, 100, 0.3);
        const double t = 0.01;
        var blocks = new List<SceneBlock>
        {
            new("nose", BlockShape.Rectangle, new Rect2d(2, -1, 2, 2), "parts", BondKind.Bolted, BlockContents.Electronics, 500),
            new("middle", BlockShape.Rectangle, new Rect2d(-1, 0, 2, 1), "parts", BondKind.Bolted, BlockContents.Machinery, 300),
            new("middle", BlockShape.Rectangle, new Rect2d(-1, -1, 2, 1), "parts", BondKind.Bolted, BlockContents.Machinery, 700),
            new("tail", BlockShape.CircleShell, new Rect2d(-4, -1, 2, 2), "parts", BondKind.Welded, BlockContents.Fuel, 400, 0.05, 1),
            new("plate.fore", BlockShape.Rectangle, new Rect2d(5 - t, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 50, t),
            new("plate.aft", BlockShape.Rectangle, new Rect2d(-5, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 50, t),
            new("plate.port", BlockShape.Rectangle, new Rect2d(-5, 2 - t, 10, t), "steel", BondKind.Welded, BlockContents.Armor, 120, t),
            new("plate.starboard", BlockShape.Rectangle, new Rect2d(-5, -2, 10, t), "steel", BondKind.Welded, BlockContents.Armor, 120, t),
        };
        var outline = new[] { new Vec2d(5, 2), new Vec2d(-5, 2), new Vec2d(-5, -2), new Vec2d(5, -2) };
        var slice = new SceneSlice("plan", 10, 4, 2, outline, blocks);
        return new ShipScene("test-design", 1, hash, new[] { steel, parts }, new[] { slice }, 0.25);
    }

    /// <summary>
    /// A small aluminium ship in Pulsar's real key style: a stainless hull shell with an LOX tank (rectangular wall + contents
    /// block), a composite machinery block, a component-blend block and aluminium armour on a slanted nose.
    /// </summary>
    public static ShipScene RealKeys(string hash = "real-hash")
    {
        var materials = new[]
        {
            new MaterialProfile("aluminium", 2700, 900, 205, 933, 95e6, 110e6, 30),
            new MaterialProfile("armor:aluminium", 2700, 900, 205, 933, 95e6, 110e6, 30),
            new MaterialProfile("component:reactor-mk1", 3500, 600, 20, 1500, 150e6, 250e6, 100),
            new MaterialProfile("composite:copper=0.300|stainless-steel=0.700", 8100, 470, 100, 1600, 220e6, 480e6, 150),
            new MaterialProfile("lox", 1141, 1700, 0.15, 54, 0, 0, 0),
            new MaterialProfile("stainless-steel", 7900, 500, 16, 1673, 215e6, 505e6, 201),
        };
        const double t = 0.02;
        var blocks = new List<SceneBlock>
        {
            new("tank", BlockShape.RectangleShell, new Rect2d(-3, -1, 2, 2), "stainless-steel", BondKind.Welded, BlockContents.Structure, 300, 0.1),
            new("tank", BlockShape.Rectangle, new Rect2d(-3, -1, 2, 2), "lox", BondKind.Loose, BlockContents.Fuel, 3000),
            new("engine", BlockShape.Rectangle, new Rect2d(-0.5, -1, 1.5, 2), "composite:copper=0.300|stainless-steel=0.700", BondKind.Bolted, BlockContents.Machinery, 2000),
            new("reactor", BlockShape.Circle, new Rect2d(1.5, -0.5, 1, 1), "component:reactor-mk1", BondKind.Bolted, BlockContents.Machinery, 800, 0, 0.5),
            // armour: straight edges plus one slanted nose edge from (3, 1.5) to (4.5, 0) and back to (3, -1.5)
            new("armor.0", BlockShape.Rectangle, new Rect2d(-4, 1.5 - t, 7, t), "armor:aluminium", BondKind.Welded, BlockContents.Armor, 100, t),
            new("armor.1", BlockShape.Rectangle, new Rect2d(-4, -1.5, t, 3), "armor:aluminium", BondKind.Welded, BlockContents.Armor, 50, t),
            new("armor.2", BlockShape.Rectangle, new Rect2d(-4, -1.5, 7, t), "armor:aluminium", BondKind.Welded, BlockContents.Armor, 100, t),
            new("armor.3", BlockShape.Rectangle, new Rect2d(3, -1.5, 1.5, 1.5), "armor:aluminium", BondKind.Welded, BlockContents.Armor, 30, t),
            new("armor.4", BlockShape.Rectangle, new Rect2d(3, 0, 1.5, 1.5), "armor:aluminium", BondKind.Welded, BlockContents.Armor, 30, t),
        };
        var outline = new[] { new Vec2d(3, 1.5), new Vec2d(-4, 1.5), new Vec2d(-4, -1.5), new Vec2d(3, -1.5), new Vec2d(4.5, 0) };
        var slice = new SceneSlice("plan", 9, 3, 2.4, outline, blocks);
        return new ShipScene("real-design", 3, hash, materials, new[] { slice }, 0.1);
    }

    public static ImpactGeometry FromFore => new("plan", new Vec3d(100, 0.1, 0), new Vec3d(-1, 0, 0));
    public static ImpactGeometry FromPort => new("plan", new Vec3d(-0.5, 100, 0), new Vec3d(0, -1, 0));

    public static KineticHit Slug(ImpactGeometry geometry, double massKg = 1, double speed = 20000)
    {
        var d = geometry.Direction.Normalized();
        return new KineticHit(geometry, massKg, d * speed);
    }

    public static DamageBatch Batch(params DamageEvent[] events) => Batch(42, events);

    public static DamageBatch Batch(ulong seed, params DamageEvent[] events) => new("ship-1", seed, events, new DateTime(2050, 1, 1));

    public static SandSimDamageEngine Engine(Dictionary<string, string>? options = null, int threads = 1, List<string>? log = null)
    {
        var engine = new SandSimDamageEngine();
        engine.Configure(new DamageEngineContext(options ?? new Dictionary<string, string>(), threads, log == null ? null : log.Add));
        return engine;
    }

    public static ShipDamageState Health(Dictionary<string, float> health, string hash = "test-hash-1")
        => new(SandSimDamageEngine.EngineId, SandSimDamageEngine.EngineVersion, hash, SandSimDamageEngine.EngineId, health, null, 0);
}

/// <summary>Makes engines the way Pulsar's loader does for an IDamageEngine class: new, then Configure.</summary>
internal sealed class TestFactory : IDamageEngineFactory
{
    readonly int _threads;
    public TestFactory(int threads = 1) => _threads = threads;
    public DamageEngineInfo Info => SandSimDamageEngine.EngineInfo;

    public IDamageEngine Create(DamageEngineContext context)
    {
        var engine = new SandSimDamageEngine();
        engine.Configure(context with { ThreadCount = Math.Max(_threads, context.ThreadCount) });
        return engine;
    }
}
