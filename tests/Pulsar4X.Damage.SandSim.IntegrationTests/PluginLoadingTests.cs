using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim.IntegrationTests;

/// <summary>
/// Loads the built plugin from its Release/Debug output folder through Pulsar's DamageEnginePluginLoader and
/// DamagePluginLoadContext (compiled from vendored copies of Pulsar's GameEngine/Damage sources) and uses it as Pulsar would.
/// This process never loads the plugin or SandSim into the default context, so everything below comes from the plugin folder.
/// </summary>
[TestFixture]
[NonParallelizable]
public class PluginLoadingTests
{
    static readonly string PluginDir = typeof(PluginLoadingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "PluginOutputDir").Value!;

    static string PluginDll => Path.Combine(PluginDir, "Pulsar4X.Damage.SandSim.dll");

    DamagePluginLoadReport _report = null!;
    readonly List<string> _log = new();

    [OneTimeSetUp]
    public void LoadOnce()
    {
        Assert.That(File.Exists(PluginDll), Is.True, $"build the plugin first; expected {PluginDll}");
        // The same entry a user would put in PULSAR4X_DAMAGE_PLUGINS: the plugin's output folder.
        var paths = DamageEnginePluginLoader.SearchPaths(PluginDir, Path.Combine(Path.GetTempPath(), "no-such-damage-engines"));
        _report = DamageEnginePluginLoader.LoadAll(paths);
        TestContext.Progress.WriteLine("loader messages: " + string.Join(" | ", _report.Messages));
    }

    IDamageEngineFactory Factory => _report.Factories.Single(f => f.Info.Id == "sandsim");

    IDamageEngine CreateThroughRegistry(Dictionary<string, string>? options = null, int threads = 2)
    {
        var registry = new DamageEngineRegistry();
        _report.RegisterInto(registry);
        var context = new DamageEngineContext(options ?? new Dictionary<string, string>(), threads, _log.Add, TimeSpan.FromSeconds(30));
        return registry.Create("sandsim", context);
    }

    [Test]
    public void OutputFolder_HasThePluginAndItsDependencies_ButNotTheContract()
    {
        foreach (string f in new[] { "Pulsar4X.Damage.SandSim.dll", "SandSim.Core.dll", "SandSim.Harness.dll", "libsandsim_c.so",
                     "Data/materials.json", "Data/reactions.json", "Data/sim.json", "Data/health.json" })
            Assert.That(File.Exists(Path.Combine(PluginDir, f)), Is.True, f);
        Assert.That(File.Exists(Path.Combine(PluginDir, "Pulsar4X.Damage.Abstractions.dll")), Is.False, "the plugin must not ship the contract");
    }

    [Test]
    public void ThisHost_DoesNotCarryThePluginOrSandSim()
    {
        string here = AppContext.BaseDirectory;
        Assert.That(File.Exists(Path.Combine(here, "SandSim.Core.dll")), Is.False);
        Assert.That(File.Exists(Path.Combine(here, "Pulsar4X.Damage.SandSim.dll")), Is.False);
        Assert.That(File.Exists(Path.Combine(here, "Pulsar4X.Damage.Abstractions.dll")), Is.True, "the host's copy of the contract");
    }

    [Test]
    public void Loader_FindsExactlyTheSandSimEngine_WithItsInfo()
    {
        Assert.That(_report.Plugins.Select(p => p.EngineId), Is.EqualTo(new[] { "sandsim" }), string.Join(" | ", _report.Messages));
        var plugin = _report.Plugins.Single();
        Assert.That(plugin.AssemblyPath, Is.EqualTo(Path.GetFullPath(PluginDll)));
        Assert.That(plugin.TypeName, Is.EqualTo("Pulsar4X.Damage.SandSim.SandSimDamageEngine"));

        var info = Factory.Info;
        Assert.That(info.Id, Is.EqualTo("sandsim"));
        Assert.That(info.Version, Is.EqualTo("0.4.0+sandsim.0e351fe"));
        Assert.That(info.DisplayName, Is.Not.Empty);
        Assert.That(info.Cost, Is.EqualTo(DamageCost.Slow));
        Assert.That(info.Has(DamageCaps.Kinetic | DamageCaps.PriorHealth | DamageCaps.Deferred), Is.True, info.Caps.ToString());
        Assert.That(info.Has(DamageCaps.Beam | DamageCaps.Replay | DamageCaps.Deterministic), Is.True, info.Caps.ToString());
        Assert.That(info.Has(DamageCaps.Blast), Is.True, "0.4.0 resolves blasts (HESH, gas bursts) and APHE bursts");
        // nothing it skipped is about this plugin's own DLL
        Assert.That(_report.Messages.Where(m => m.Contains("Pulsar4X.Damage.SandSim.dll")), Is.Empty);
    }

    [Test]
    public void Engine_LivesInAPluginLoadContext_AndSharesTheHostsContract()
    {
        var engine = CreateThroughRegistry();
        var type = engine.GetType();
        var alc = AssemblyLoadContext.GetLoadContext(type.Assembly)!;

        Assert.That(alc, Is.InstanceOf<DamagePluginLoadContext>());
        Assert.That(alc, Is.Not.SameAs(AssemblyLoadContext.Default));
        Assert.That(type.Assembly.Location, Is.EqualTo(Path.GetFullPath(PluginDll)));

        // The engine's interfaces are the very types this host compiled against (not a second copy of the contract).
        Assert.That(engine, Is.InstanceOf<IDamageEngine>());
        Assert.That(type.GetInterfaces(), Does.Contain(typeof(IDamageEngine)));
        Assert.That(type.GetInterfaces(), Does.Contain(typeof(IDamageEngineConfigurable)));
        Assert.That(alc.Assemblies.Select(a => a.GetName().Name), Does.Not.Contain("Pulsar4X.Damage.Abstractions"));
        var contractInPlugin = type.GetInterfaces().Single(i => i.Name == nameof(IDamageEngine)).Assembly;
        Assert.That(contractInPlugin, Is.SameAs(typeof(IDamageEngine).Assembly));
        Assert.That(AssemblyLoadContext.GetLoadContext(contractInPlugin), Is.SameAs(AssemblyLoadContext.Default));
    }

    [Test]
    public void Registry_CreatesAConfiguredEngine()
    {
        var options = new Dictionary<string, string> { ["sand.maxWallS"] = "7", ["sand.cellM"] = "0.2", ["other.key"] = "x" };
        var engine = CreateThroughRegistry(options, threads: 3);
        Assert.That(engine.Info.Id, Is.EqualTo("sandsim"), "the registry fell back to simple: " + string.Join(" | ", _log));

        var type = engine.GetType();
        Assert.That((bool)type.GetProperty("Configured")!.GetValue(engine)!, Is.True);
        var context = (DamageEngineContext)type.GetProperty("Context")!.GetValue(engine)!;
        Assert.That(context.ThreadCount, Is.EqualTo(3));
        Assert.That(context.Options["sand.maxWallS"], Is.EqualTo("7"));
        string parsed = type.GetProperty("Options")!.GetValue(engine)!.ToString()!;
        Assert.That(parsed, Does.Contain("threads=3"));
        Assert.That(parsed, Does.Contain("maxWallS=7"));
        Assert.That(parsed, Does.Contain("cellM=0.2"));
    }

    [Test]
    public void Dependencies_LoadFromThePluginFolder_IntoThePluginContext()
    {
        var engine = CreateThroughRegistry();
        using var scene = engine.PrepareScene(TestShip.Scene(), null); // pulls in SandSim.Core, SandSim.Harness and the C core
        var alc = AssemblyLoadContext.GetLoadContext(engine.GetType().Assembly)!;
        string dir = Path.GetFullPath(PluginDir);

        foreach (string name in new[] { "SandSim.Core", "SandSim.Harness" })
        {
            var asm = alc.Assemblies.SingleOrDefault(a => a.GetName().Name == name);
            Assert.That(asm, Is.Not.Null, name + " not loaded into the plugin context");
            Assert.That(Path.GetDirectoryName(asm!.Location) + Path.DirectorySeparatorChar, Is.EqualTo(dir), name);
            Assert.That(AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == name), Is.False, name + " leaked into the default context");
        }

        // The C core: SandSim's resolver loads libsandsim_c next to SandSim.Core.dll, i.e. from the plugin folder.
        var core = alc.Assemblies.Single(a => a.GetName().Name == "SandSim.Core");
        var cnative = core.GetType("SandSim.Core.Native.CNative", throwOnError: true)!;
        bool available = (bool)cnative.GetProperty("Available")!.GetValue(null)!;
        Assert.That(available, Is.True, "C core: " + cnative.GetProperty("Why")!.GetValue(null));
        if (OperatingSystem.IsLinux())
        {
            var mapped = File.ReadAllLines("/proc/self/maps").Where(l => l.EndsWith("libsandsim_c.so")).Select(l => l[(l.IndexOf('/'))..]).Distinct().ToList();
            Assert.That(mapped, Is.EqualTo(new[] { Path.Combine(dir, "libsandsim_c.so") }));
        }
    }

    [Test]
    public void KineticHit_EndToEnd_ThroughTheDeferredPath()
    {
        var engine = CreateThroughRegistry();
        var ship = TestShip.Scene();
        Assert.That(engine.Info.Has(DamageCaps.Deferred), Is.True);

        using var scene = engine.PrepareScene(ship, null);
        Assert.That(scene.SceneHash, Is.EqualTo(ship.SceneHash));

        var hit = new KineticHit(new ImpactGeometry("plan", new Vec3d(100, 0.1, 0), new Vec3d(-1, 0, 0)), 10, new Vec3d(-20000, 0, 0));
        var batch = new DamageBatch("ship-1", 42, new DamageEvent[] { hit }, new DateTime(2050, 1, 1));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = engine.ResolveAsync(scene, batch, DamageBudget.Unlimited, cts.Token).GetAwaiter().GetResult();

        TestContext.Progress.WriteLine(result.Message);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        Assert.That(result.EngineId, Is.EqualTo("sandsim"));
        Assert.That(result.Components, Is.Not.Empty, result.Message);
        var nose = result.Components.SingleOrDefault(c => c.SlotId == "nose");
        Assert.That(nose, Is.Not.Null, "the hit from the fore damages the nose: " + result.Message);
        Assert.That(nose!.PriorHealth, Is.EqualTo(1f));
        Assert.That(nose.NewHealth, Is.LessThan(1f));
        var plate = result.Components.SingleOrDefault(c => c.SlotId == "plate.fore");
        Assert.That(plate, Is.Not.Null, "with no prior state the armour plate the hit went through is reported: " + result.Message);
        Assert.That(plate!.PriorHealth, Is.EqualTo(1f));
        Assert.That(plate.NewHealth, Is.LessThan(1f));
        foreach (var c in result.Components)
            Assert.That(c.NewHealth, Is.InRange(0f, c.PriorHealth), c.SlotId);

        // Prior health carries through a fresh scene.
        var health = result.Components.ToDictionary(c => c.SlotId, c => c.NewHealth);
        var prior = new ShipDamageState("sandsim", engine.Info.Version, ship.SceneHash, "sandsim", health, null, 0);
        using var again = engine.PrepareScene(ship, prior);
        var none = engine.Resolve(again, new DamageBatch("ship-1", 43, Array.Empty<DamageEvent>(), new DateTime(2050, 1, 1)), DamageBudget.Unlimited);
        Assert.That(none.Status, Is.EqualTo(DamageStatus.Completed), none.Message);
        Assert.That(none.Components, Is.Empty);
    }

    [Test]
    public void BeamAndKinetic_EndToEnd_WithAGameViewReplay()
    {
        var engine = CreateThroughRegistry();
        var ship = TestShip.Scene();
        using var scene = engine.PrepareScene(ship, null);
        var beam = new BeamHit(new ImpactGeometry("plan", new Vec3d(-0.5, 100, 0), new Vec3d(0, -1, 0)), 5e9, 1, 1064, 0.05);
        var slug = new KineticHit(new ImpactGeometry("plan", new Vec3d(100, 0.1, 0), new Vec3d(-1, 0, 0)), 10, new Vec3d(-20000, 0, 0));
        var batch = new DamageBatch("ship-1", 42, new DamageEvent[] { beam, slug }, new DateTime(2050, 1, 1));
        var budget = new DamageBudget(Replay: new ReplayBudget(ReplayDetail.Full));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = engine.ResolveAsync(scene, batch, budget, cts.Token).GetAwaiter().GetResult();

        TestContext.Progress.WriteLine(result.Message);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        Assert.That(result.Message, Does.Contain("2/2 hit(s) simulated"));
        Assert.That(result.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port").And.Some.EqualTo("plate.fore"), result.Message);
        var replay = result.Replay!;
        Assert.That(replay.Tracks.Select(t => t.Kind), Is.EqualTo(new[] { "beam", "projectile" }));
        Assert.That(replay.Keyframes, Is.Not.Empty);
        foreach (var k in replay.Keyframes)
        {
            int n = k.Columns * k.Rows;
            Assert.That(k.CellPhase, Has.Length.EqualTo(n), "the host's ReplayKeyframe carries the engine's phase layer");
            Assert.That(k.CellGas, Has.Length.EqualTo(n));
            Assert.That(k.CellColour, Has.Length.EqualTo(n));
        }
        Assert.That(replay.Keyframes[0].CellPhase!.Count(p => p == (byte)ReplayCellPhase.Solid), Is.GreaterThan(0));
    }

    /// <summary>0.4.0 through Pulsar's loader: a HESH contact charge and an APHE round (with its burst and fragments) against an
    /// inert round of the same mass and speed.</summary>
    [Test]
    public void HeshAndAphe_EndToEnd_ThroughTheLoadedPlugin()
    {
        var engine = CreateThroughRegistry();
        var ship = TestShip.Scene();
        var fromPort = new ImpactGeometry("plan", new Vec3d(-0.5, 100, 0), new Vec3d(0, -1, 0));
        var inert = new KineticHit(fromPort, 20, new Vec3d(0, -3000, 0), SourceId: "test-ap");
        var aphe = inert with { SourceId = "test-aphe", InternalBurst = new InternalBurstSpec(2e7, 0.001, 100, 0.05, 1200) };
        var hesh = new BlastHit(fromPort, 3e7, 0, "test-hesh") { IsContact = true, PadRadiusM = 0.15 };
        Assert.That(engine.Info.Has(aphe.RequiredCap) && engine.Info.Has(hesh.RequiredCap), Is.True, "Pulsar hands both to this engine");

        DamageResult Resolve(params DamageEvent[] hits)
        {
            using var scene = engine.PrepareScene(ship, null);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var batch = new DamageBatch("ship-1", 42, hits, new DateTime(2050, 1, 1));
            return engine.ResolveAsync(scene, batch, DamageBudget.Unlimited, cts.Token).GetAwaiter().GetResult();
        }

        var squash = Resolve(hesh);
        TestContext.Progress.WriteLine(squash.Message);
        Assert.That(squash.Status, Is.EqualTo(DamageStatus.Completed), squash.Message);
        Assert.That(squash.EngineId, Is.EqualTo("sandsim"));
        Assert.That(squash.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port"), "the plate under the charge spalls: " + squash.Message);

        var plain = Resolve(inert);
        var burst = Resolve(aphe);
        TestContext.Progress.WriteLine(burst.Message);
        Assert.That(burst.Status, Is.EqualTo(DamageStatus.Completed), burst.Message);
        Assert.That(burst.Message, Does.Contain("burst (fuze"), burst.Message);
        float Loss(DamageResult r) => r.Components.Sum(c => c.PriorHealth - c.NewHealth);
        Assert.That(Loss(burst), Is.GreaterThan(Loss(plain)), $"APHE {burst.Message} | inert {plain.Message}");
    }

    static string RepoDir => Path.GetDirectoryName(Path.GetFullPath(PrebuiltDir).TrimEnd(Path.DirectorySeparatorChar))!;

    /// <summary>
    /// The packaged dist (tools/package.sh, dist/Pulsar4X.Damage.SandSim/), when there is one: the layout, version 0.4.0, the prebuilt
    /// natives byte for byte, no contract or machine-tuned library, and it loads through Pulsar's loader from its own folder and resolves
    /// a HESH blast with the portable C core from runtimes/&lt;rid&gt;/native/.
    /// </summary>
    [Test]
    public void DistLayout_ThePackagedDist_Is040_WithThePrebuiltNatives_AndResolvesABlast()
    {
        string dist = Path.Combine(RepoDir, "dist", "Pulsar4X.Damage.SandSim");
        if (!Directory.Exists(dist))
            Assert.Ignore("no packaged dist (run tools/package.sh)");
        foreach (string f in new[] { "Pulsar4X.Damage.SandSim.dll", "Pulsar4X.Damage.SandSim.deps.json", "SandSim.Core.dll", "SandSim.Harness.dll",
                     "Data/materials.json", "Data/reactions.json", "Data/sim.json", "Data/health.json",
                     "runtimes/linux-x64/native/libsandsim_c.so", "runtimes/linux-x64/native/libgomp.so.1", "runtimes/win-x64/native/sandsim_c.dll",
                     "LICENSE", "COPYING", "COPYING.LESSER", "THIRD_PARTY.md", "PLUGIN_COMMIT", "NATIVE_BUILD_INFO" })
            Assert.That(File.Exists(Path.Combine(dist, f)), Is.True, f);
        Assert.That(Directory.GetFiles(dist, "Pulsar4X.Damage.Abstractions*"), Is.Empty, "the dist must not ship the contract");
        Assert.That(Directory.GetFiles(dist, "*sandsim_c*"), Is.Empty, "no native library beside the plugin");
        Assert.That(File.ReadAllLines(Path.Combine(dist, "PLUGIN_COMMIT")), Has.Some.EqualTo("version: 0.4.0"));
        foreach (var (rid, name) in new[] { ("linux-x64", "libsandsim_c.so"), ("linux-x64", "libgomp.so.1"), ("win-x64", "sandsim_c.dll") })
            Assert.That(File.ReadAllBytes(Path.Combine(dist, "runtimes", rid, "native", name)), Is.EqualTo(File.ReadAllBytes(Path.Combine(PrebuiltDir, rid, name))),
                $"{rid}/{name} is the committed prebuilt library");

        var report = DamageEnginePluginLoader.LoadAll(DamageEnginePluginLoader.SearchPaths(dist, Path.Combine(Path.GetTempPath(), "no-such-damage-engines")));
        var factory = report.Factories.SingleOrDefault(f => f.Info.Id == "sandsim");
        Assert.That(factory, Is.Not.Null, string.Join(" | ", report.Messages));
        Assert.That(factory!.Info.Version, Is.EqualTo("0.4.0+sandsim.0e351fe"));
        Assert.That(factory.Info.Has(DamageCaps.Blast | DamageCaps.Kinetic | DamageCaps.Beam), Is.True);
        if (!OperatingSystem.IsLinux() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return;
        var registry = new DamageEngineRegistry();
        report.RegisterInto(registry);
        var engine = registry.Create("sandsim", new DamageEngineContext(new Dictionary<string, string>(), 2, _log.Add, TimeSpan.FromSeconds(30)));
        Assert.That(engine.Info.Id, Is.EqualTo("sandsim"), string.Join(" | ", _log));
        var context = AssemblyLoadContext.GetLoadContext(engine.GetType().Assembly)!;
        Assert.That(Path.GetDirectoryName(engine.GetType().Assembly.Location), Is.EqualTo(Path.GetFullPath(dist)));
        using var scene = engine.PrepareScene(TestShip.Scene(), null);
        var cnative = context.LoadFromAssemblyName(new AssemblyName("SandSim.Core")).GetType("SandSim.Core.Native.CNative", throwOnError: true)!;
        Assert.That((bool)cnative.GetProperty("Available")!.GetValue(null)!, Is.True, "C core: " + cnative.GetProperty("Why")!.GetValue(null));
        Assert.That((string)cnative.GetProperty("BuildInfo")!.GetValue(null)!, Does.Contain("march=x86-64-v2"), "the portable prebuilt library");
        var hesh = new BlastHit(new ImpactGeometry("plan", new Vec3d(-0.5, 100, 0), new Vec3d(0, -1, 0)), 3e7, 0) { IsContact = true, PadRadiusM = 0.15 };
        var result = engine.Resolve(scene, new DamageBatch("ship-1", 42, new DamageEvent[] { hesh }, new DateTime(2050, 1, 1)), DamageBudget.Unlimited);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Completed), result.Message);
        Assert.That(result.Components.Select(c => c.SlotId), Has.Some.EqualTo("plate.port"), result.Message);
    }

    [Test]
    public void BadInput_GivesFailed_NotAnException()
    {
        var engine = CreateThroughRegistry();
        using var foreign = new SimpleDamageEngine().PrepareScene(TestShip.Scene(), null);
        var result = engine.Resolve(foreign, new DamageBatch("ship-1", 1, Array.Empty<DamageEvent>(), DateTime.MinValue), DamageBudget.Unlimited);
        Assert.That(result.Status, Is.EqualTo(DamageStatus.Failed));
    }

    static readonly string PrebuiltDir = typeof(PluginLoadingTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "PrebuiltDir").Value!;

    /// <summary>
    /// The dist layout (tools/package.sh): no native library beside SandSim.Core.dll, only runtimes/&lt;rid&gt;/native/ (and, on Linux,
    /// the libgomp.so.1 shipped there). The prebuilt libraries of this repository are used, exactly as the dist carries them: the
    /// portable build (-march=x86-64-v2), not the machine-tuned libsandsim_c.so of a normal build.
    /// </summary>
    [Test]
    public void DistLayout_FindsThePrebuiltNativeLibrary_InTheRuntimesFolder()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : "";
        if (os == "" || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            Assert.Ignore("the prebuilt libraries are linux-x64 and win-x64");
        string rid = os + "-x64";
        string prebuilt = Path.Combine(PrebuiltDir, rid);
        string[] natives = os == "win" ? new[] { "sandsim_c.dll" } : new[] { "libsandsim_c.so", "libgomp.so.1" };
        foreach (string n in natives)
            Assert.That(File.Exists(Path.Combine(prebuilt, n)), Is.True, n);

        string tmp = Path.Combine(Path.GetTempPath(), "sandsim-dist-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(PluginDir, tmp);
            foreach (string f in Directory.GetFiles(tmp))
            {
                string name = Path.GetFileName(f);
                if (name.StartsWith("libsandsim_c", StringComparison.Ordinal) || name == "sandsim_c.dll")
                    File.Delete(f);
            }
            Assert.That(Directory.GetFiles(tmp, "*sandsim_c*"), Is.Empty, "nothing native may sit beside the plugin");
            string runtimes = Path.Combine(tmp, "runtimes", rid, "native");
            Directory.CreateDirectory(runtimes);
            foreach (string n in natives)
                File.Copy(Path.Combine(prebuilt, n), Path.Combine(runtimes, n));

            var report = DamageEnginePluginLoader.LoadAll(DamageEnginePluginLoader.SearchPaths(tmp, Path.Combine(Path.GetTempPath(), "no-such-damage-engines")));
            Assert.That(report.Factories.Select(f => f.Info.Id), Does.Contain("sandsim"), string.Join(" | ", report.Messages));
            var registry = new DamageEngineRegistry();
            report.RegisterInto(registry);
            var engine = registry.Create("sandsim", new DamageEngineContext(new Dictionary<string, string>(), 2, _log.Add, TimeSpan.FromSeconds(30)));
            Assert.That(engine.Info.Id, Is.EqualTo("sandsim"), string.Join(" | ", _log));

            var context = AssemblyLoadContext.GetLoadContext(engine.GetType().Assembly)!;
            var core = context.LoadFromAssemblyName(new AssemblyName("SandSim.Core"));
            var cnative = core.GetType("SandSim.Core.Native.CNative", throwOnError: true)!;
            Assert.That((bool)cnative.GetProperty("Available")!.GetValue(null)!, Is.True, "the C core was not found in runtimes/" + rid + "/native: " + cnative.GetProperty("Why")!.GetValue(null));
            Assert.That((string)cnative.GetProperty("BuildInfo")!.GetValue(null)!, Does.Contain("march=x86-64-v2"), "the portable prebuilt library");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch (IOException) { /* a loaded library may still be mapped on Windows */ }
        }
    }

    static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from))
            File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (string d in Directory.GetDirectories(from))
            CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }
}

/// <summary>A small ship in the shape Pulsar's ShipSceneBuilder makes: armour plates round three slots.</summary>
internal static class TestShip
{
    public static ShipScene Scene(string hash = "integration-hash")
    {
        var steel = new MaterialProfile("steel", 7900, 500, 16.3, 1673, 215e6, 505e6, 201, 0.6);
        var parts = new MaterialProfile("parts", 2000, 700, 50, 1200, 200e6, 300e6, 100, 0.3);
        const double t = 0.01;
        var blocks = new List<SceneBlock>
        {
            new("nose", BlockShape.Rectangle, new Rect2d(2, -1, 2, 2), "parts", BondKind.Bolted, BlockContents.Electronics, 500),
            new("middle", BlockShape.Rectangle, new Rect2d(-1, -1, 2, 2), "parts", BondKind.Bolted, BlockContents.Machinery, 1000),
            new("tail", BlockShape.CircleShell, new Rect2d(-4, -1, 2, 2), "parts", BondKind.Welded, BlockContents.Fuel, 400, 0.05, 1),
            new("plate.fore", BlockShape.Rectangle, new Rect2d(5 - t, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 50, t),
            new("plate.aft", BlockShape.Rectangle, new Rect2d(-5, -2, t, 4), "steel", BondKind.Welded, BlockContents.Armor, 50, t),
            new("plate.port", BlockShape.Rectangle, new Rect2d(-5, 2 - t, 10, t), "steel", BondKind.Welded, BlockContents.Armor, 120, t),
            new("plate.starboard", BlockShape.Rectangle, new Rect2d(-5, -2, 10, t), "steel", BondKind.Welded, BlockContents.Armor, 120, t),
        };
        var outline = new[] { new Vec2d(5, 2), new Vec2d(-5, 2), new Vec2d(-5, -2), new Vec2d(5, -2) };
        var slice = new SceneSlice("plan", 10, 4, 2, outline, blocks);
        return new ShipScene("integration-design", 1, hash, new[] { steel, parts }, new[] { slice }, 0.25);
    }
}
