using System;
using System.Collections.Generic;
using System.Linq;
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

    /// <summary>Builds the SandSim world of <paramref name="plan"/>. Throws when SandSim refuses the scene.</summary>
    internal static SandSimDamageScene Create(string sceneHash, ScenePlan plan, SimData data, SandSimOptions options)
    {
        var harness = new SandSimHarness(data);
        if (!harness.TryLoadSceneSpec(plan.Spec, out string? error))
            throw new InvalidOperationException("SandSim could not load the scene: " + error);
        var sim = harness.Sim;
        sim.Workers = Math.Max(1, options.Threads);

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
    /// The health of each slot from the blocks' SandSim health: prior × the mass-weighted mean of its blocks (a block that is not
    /// simulated counts as unharmed; blocks with no mass weigh equally).
    /// </summary>
    internal Dictionary<string, float> SlotHealthFromSim()
    {
        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        if (Plan == null) return result;
        foreach (var group in Plan.Blocks.Where(b => b.Block.SlotId != null).GroupBy(b => b.Block.SlotId, StringComparer.Ordinal))
        {
            double prior = Plan.PriorBySlot.GetValueOrDefault(group.Key, 1f);
            var blocks = group.ToList();
            bool anyMass = blocks.Any(b => b.Block.MassKg > 0 && double.IsFinite(b.Block.MassKg));
            double sumW = 0, sumWH = 0;
            foreach (var b in blocks)
            {
                double weight = anyMass ? (b.Block.MassKg > 0 && double.IsFinite(b.Block.MassKg) ? b.Block.MassKg : 0) : 1;
                double h = b.Placed && Simulated.Contains(b.ComponentId) ? ComponentHealth.GetValueOrDefault(b.ComponentId, 1.0) : 1.0;
                sumW += weight;
                sumWH += weight * h;
            }
            double mean = sumW > 0 ? sumWH / sumW : 1;
            result[group.Key] = (float)Math.Clamp(prior * mean, 0, 1);
        }
        return result;
    }

    public void Dispose()
    {
        Disposed = true;
        Harness?.Dispose();
        Harness = null;
    }
}
