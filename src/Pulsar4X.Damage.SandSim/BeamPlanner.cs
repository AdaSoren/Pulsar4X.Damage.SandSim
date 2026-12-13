using System;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;

namespace Pulsar4X.Damage.SandSim;

/// <summary>A <see cref="BeamHit"/> as a SandSim laser pulse, or the reason it does not reach the ship.</summary>
/// <param name="Spec">The laser to launch; null when the beam misses.</param>
/// <param name="PulseS">Simulated length of the pulse (the hit's duration, compressed to the option's cap).</param>
/// <param name="SlabEnergyJ">Energy the pulse delivers into the simulated slab, J.</param>
public sealed record BeamPlan(LaserSpec? Spec, double PulseS, double SlabEnergyJ, string? Miss = null);

/// <summary>
/// Turns a <see cref="BeamHit"/> into a SandSim <see cref="LaserSpec"/> in the plan slice, the way the workbench's launcher
/// describes a beam (origin, direction, power, full width, pulse length, wavelength), with no absorptivity hint (SandSim decides).
/// <list type="bullet">
/// <item>Path: like a kinetic hit, from <see cref="ImpactGeometry.EntryM"/> along the in-plane part of
/// <see cref="ImpactGeometry.Direction"/> (a beam straight along Z goes from the entry point towards the ship's centre). The beam
/// starts a few cells before the ship's box on that line; a path that misses the box is a miss.</item>
/// <item>Width: the full spot diameter, 2 × <see cref="BeamHit.BeamRadiusM"/> (at least one cell, so the beam always lights a
/// cell).</item>
/// <item>Energy in the slab: SandSim simulates a slab <c>SlabDepthM</c> deep. The beam's column is 2 r across; the slab takes
/// the share of the energy that passes through that depth of it, <c>E × min(1, slab / (2 r))</c>, the same rule as a kinetic
/// hit's mass (<see cref="KineticPlanner"/>), so the energy per unit area on the hull is kept.</item>
/// <item>Pulse: <see cref="BeamHit.DurationS"/>, compressed to at most <paramref name="maxPulseS"/> with the energy kept
/// (Pulsar's beam weapons fire one-second pulses; stepping SandSim for a second per hit would be far over any wall-time
/// budget). Power = slab energy / pulse.</item>
/// </list>
/// </summary>
public static class BeamPlanner
{
    public static BeamPlan Plan(BeamHit hit, ScenePlan plan, double slabDepthM, double maxPulseS, int index)
    {
        if (!(hit.EnergyJ > 0) || !double.IsFinite(hit.EnergyJ))
            return new BeamPlan(null, 0, 0, "no energy");
        var box = plan.ContentBoundsM;
        var entry = new Vec2d(hit.Impact.EntryM.X, hit.Impact.EntryM.Y);
        var d = KineticPlanner.PathDirection(hit.Impact.Direction, null, entry, box);
        if (!KineticPlanner.RayBox(entry, d, box, out double tIn, out double tOut) || tOut < 0)
            return new BeamPlan(null, 0, 0, "misses the ship");
        tIn = Math.Max(tIn, 0);

        double radius = hit.BeamRadiusM > 0 && double.IsFinite(hit.BeamRadiusM) ? hit.BeamRadiusM : plan.CellM;
        double width = Math.Max(2 * radius, plan.CellM);
        double share = Math.Min(1, slabDepthM / (2 * radius));
        double energy = hit.EnergyJ * share;
        double duration = hit.DurationS > 0 && double.IsFinite(hit.DurationS) ? hit.DurationS : maxPulseS;
        double pulse = Math.Max(1e-6, Math.Min(duration, maxPulseS));

        // The beam starts in the margin, a few cells before the ship's box (CastBeam marches from its origin to the grid's far edge).
        double back = Math.Min(3 * plan.CellM, 0.5 * plan.MarginM);
        var origin = entry + d * (tIn - back);
        var spec = new LaserSpec
        {
            Name = "beam" + index,
            OriginXM = origin.X,
            OriginYM = origin.Y,
            DirectionDeg = Math.Atan2(d.Y, d.X) * 180 / Math.PI,
            PowerW = energy / pulse,
            BeamWidthM = width,
            Continuous = false,
            PulseDurationS = pulse,
            WavelengthNm = hit.WavelengthNm > 0 && double.IsFinite(hit.WavelengthNm) ? hit.WavelengthNm : null,
        };
        return new BeamPlan(spec, pulse, energy);
    }
}
