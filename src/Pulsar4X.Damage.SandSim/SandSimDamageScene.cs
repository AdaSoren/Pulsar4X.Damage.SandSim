using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// The engine's working copy of one ship: a SandSim world built from the scene's plan slice, and the slot health it has
/// reached. A scene that could not be built carries the reason and every resolve on it fails (Pulsar then uses another engine).
/// </summary>
public sealed class SandSimDamageScene : IDamageScene
{
    public string SceneHash { get; }

    /// <summary>Why the scene could not be built; null when it was.</summary>
    public string? Error { get; }

    /// <summary>The plan the world was built from (null when <see cref="Error"/> is set).</summary>
    public ScenePlan? Plan { get; }

    /// <summary>SandSim's harness over the world (null when <see cref="Error"/> is set or once disposed).</summary>
    internal SandSimHarness? Harness { get; private set; }

    /// <summary>Current health per slot, 0..1 (starts at the prior health).</summary>
    internal Dictionary<string, float> SlotHealth { get; } = new(StringComparer.Ordinal);

    /// <summary>SandSim health of each placed block's component (by component id), 1 at load.</summary>
    internal Dictionary<int, double> ComponentHealth { get; } = new();

    /// <summary>Component ids that got matter in the world (a block overwritten by a later one has none and is not judged).</summary>
    internal HashSet<int> Simulated { get; } = new();

    /// <summary>Serialises resolves on one scene.</summary>
    internal object Gate { get; } = new();

    internal bool Disposed { get; private set; }

    SandSimDamageScene(string sceneHash, string? error, ScenePlan? plan, SandSimHarness? harness)
    {
        SceneHash = sceneHash;
        Error = error;
        Plan = plan;
        Harness = harness;
    }

    internal static SandSimDamageScene Failed(string? sceneHash, string error) => new(sceneHash ?? "", error, null, null);

    static readonly FieldInfo? ParallelOptionsField = typeof(Simulation).GetField("_par", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// Sets SandSim's worker cap. SandSim reads its cap (and the matching ParallelOptions limit) only when the scene loads, from
    /// SANDSIM_THREADS (default 6), so assigning Workers afterwards leaves SandSim's own Parallel.For loops at that limit.
    /// This also updates that limit on this simulation, so "threads" is honoured exactly. If the field is ever renamed, Workers
    /// is still set and SandSim's load-time limit applies to those loops.
    /// </summary>
    internal static void SetWorkers(Simulation sim, int workers)
    {
        sim.Workers = workers;
        if (ParallelOptionsField?.FieldType == typeof(ParallelOptions))
            ParallelOptionsField.SetValue(sim, new ParallelOptions { MaxDegreeOfParallelism = workers });
    }

    /// <summary>Builds the SandSim world of <paramref name="plan"/>. Throws when SandSim refuses the scene.</summary>
    internal static SandSimDamageScene Create(string sceneHash, ScenePlan plan, SimData data, SandSimOptions options)
    {
        var harness = new SandSimHarness(data);
        if (!harness.TryLoadSceneSpec(plan.Spec, out string? error))
            throw new InvalidOperationException("SandSim could not load the scene: " + error);
        var sim = harness.Sim;
        SetWorkers(sim, Math.Max(1, options.Threads));

        // Per-block strength: the profile's tensile strength and the prior health scale the block's bonds.
        var scaleByComponent = new Dictionary<int, float>();
        foreach (var b in plan.Blocks)
            if (b.Placed && b.ComponentId > 0 && Math.Abs(b.BondScale - 1f) > 1e-6f)
                scaleByComponent[b.ComponentId] = b.BondScale;
        if (scaleByComponent.Count > 0)
        {
            var w = sim.W;
            for (int i = 0; i < w.N; i++)
                if (w.Comp[i] > 0 && scaleByComponent.TryGetValue(w.Comp[i], out float s))
                    w.BondScale[i] *= s;
            foreach (var body in sim.Bodies)
                for (int k = 0; k < body.Count; k++)
                    if (body.Comp[k] > 0 && scaleByComponent.TryGetValue(body.Comp[k], out float s))
                        body.BondScale[k] *= s;
        }

        var scene = new SandSimDamageScene(sceneHash, null, plan, harness);
        foreach (var info in harness.Components)
            if (info.InitialCells > 0 && info.InitialMassKg > 0)
                scene.Simulated.Add(info.Id);
        foreach (var b in plan.Blocks)
            if (b.ComponentId > 0)
                scene.ComponentHealth[b.ComponentId] = 1.0;
        foreach (var (slot, h) in plan.PriorBySlot)
            scene.SlotHealth[slot] = h;
        return scene;
    }

    /// <summary>Reads SandSim's component health into <see cref="ComponentHealth"/> (health never rises).</summary>
    internal void ReadHealth()
    {
        if (Harness == null) return;
        var list = new List<global::SandSim.Core.Harness.ComponentHealth>();
        Harness.ReadComponentHealth(list);
        foreach (var h in list)
        {
            if (!Simulated.Contains(h.ComponentId)) continue;
            double v = double.IsFinite(h.Health) ? Math.Clamp(h.Health, 0, 1) : 0;
            if (ComponentHealth.TryGetValue(h.ComponentId, out double old))
                v = Math.Min(old, v);
            ComponentHealth[h.ComponentId] = v;
        }
    }

    /// <summary>
    /// The blocks a slot's health is judged by: the slot's blocks that are on the grid (placed and given cells, see
    /// <see cref="Simulated"/>), without the contents blocks (cargo, fuel, crew; see <see cref="PlannedBlock.Contents"/>) when a
    /// structural block of the slot is on the grid. A slot made only of contents is judged by its contents. Empty when none of the
    /// slot's blocks is on the grid.
    /// </summary>
    internal List<PlannedBlock> JudgedBlocks(IEnumerable<PlannedBlock> slotBlocks)
    {
        var onGrid = slotBlocks.Where(b => b.Placed && Simulated.Contains(b.ComponentId)).ToList();
        var structural = onGrid.Where(b => !b.Contents).ToList();
        return structural.Count > 0 ? structural : onGrid;
    }

    /// <summary>
    /// The health of each slot from its blocks' SandSim health: prior × the mass-weighted mean health of its
    /// <see cref="JudgedBlocks"/> (equal weights when none of them has a mass). A block that is not on the grid is not judged at all
    /// (it is no longer counted as unharmed), and contents do not dilute the structure's damage. A slot with no block on the grid has
    /// no entry: the caller keeps its prior health.
    /// </summary>
    /// <param name="health">Component health to use (by component id); <see cref="ComponentHealth"/> when null.</param>
    internal Dictionary<string, float> SlotHealthFromSim(IReadOnlyDictionary<int, double>? health = null)
    {
        health ??= ComponentHealth;
        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        if (Plan == null) return result;
        foreach (var group in Plan.Blocks.Where(b => b.Block.SlotId != null).GroupBy(b => b.Block.SlotId, StringComparer.Ordinal))
        {
            var blocks = JudgedBlocks(group);
            if (blocks.Count == 0)
                continue; // nothing of the slot is simulated: no verdict, it keeps its prior health
            double prior = Plan.PriorBySlot.GetValueOrDefault(group.Key, 1f);
            static bool HasMass(PlannedBlock b) => b.Block.MassKg > 0 && double.IsFinite(b.Block.MassKg);
            bool anyMass = blocks.Any(HasMass);
            double sumW = 0, sumWH = 0;
            foreach (var b in blocks)
            {
                double weight = anyMass ? (HasMass(b) ? b.Block.MassKg : 0) : 1;
                double h = health.TryGetValue(b.ComponentId, out double v) ? v : 1.0;
                sumW += weight;
                sumWH += weight * h;
            }
            if (!(sumW > 0) || !double.IsFinite(sumWH))
                continue;
            result[group.Key] = (float)Math.Clamp(prior * (sumWH / sumW), 0, 1);
        }
        return result;
    }

    /// <summary>
    /// A <see cref="HullProbe"/> over the live world: the distance from <paramref name="from"/> along <paramref name="dir"/> to the
    /// first cell holding solid matter (a sub-cell plate counts), sampled every quarter cell; null when there is none within
    /// <paramref name="maxM"/>.
    /// </summary>
    internal double? FirstSolid(Vec2d from, Vec2d dir, double maxM)
    {
        var w = Harness?.Sim.W;
        if (w == null || !(maxM >= 0) || !double.IsFinite(maxM))
            return null;
        double step = 0.25 * w.Cell;
        int n = (int)Math.Min(1_000_000, Math.Ceiling(maxM / step));
        for (int i = 0; i <= n; i++)
        {
            double t = Math.Min(i * step, maxM);
            if (!w.CellAt(from.X + dir.X * t, from.Y + dir.Y * t, out int x, out int y))
                continue;
            int c = w.Idx(x, y);
            if (w.Kind[c] == CellKind.Solid && w.Mass[c] > 0)
                return t;
        }
        return null;
    }

    public void Dispose()
    {
        Disposed = true;
        Harness?.Dispose();
        Harness = null;
    }
}
