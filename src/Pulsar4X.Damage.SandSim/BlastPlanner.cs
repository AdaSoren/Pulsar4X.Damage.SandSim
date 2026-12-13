using System;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;

namespace Pulsar4X.Damage.SandSim;

/// <summary>
/// Distance from <paramref name="from"/> along the unit vector <paramref name="dir"/> to the first solid matter of the SandSim
/// world, at most <paramref name="maxM"/>; null when there is none on that stretch.
/// </summary>
public delegate double? HullProbe(Vec2d from, Vec2d dir, double maxM);

/// <summary>A <see cref="BlastHit"/> as a SandSim blast, or the reason it does not reach the ship.</summary>
/// <param name="Spec">The blast to launch; null when it misses.</param>
/// <param name="PlacedM">Distance of the simulated burst centre from the hull surface on the hit's line, metres (a contact charge:
/// half a cell, it sits on the hull).</param>
/// <param name="SlabEnergyJ">Energy released into the simulated slab, J (a contact charge: all of it; SandSim puts
/// <c>ContactCouplingFraction</c> of it into the plate).</param>
/// <param name="Contact">True for a contact charge (<see cref="BlastMode.Contact"/>).</param>
/// <param name="SurfaceM">Where the line meets the hull (or the ship's box when no hull was probed).</param>
public sealed record BlastPlan(BlastSpec? Spec, double PlacedM, double SlabEnergyJ, bool Contact, Vec2d SurfaceM, string? Miss = null);

/// <summary>
/// Turns a <see cref="BlastHit"/> into a SandSim <see cref="BlastSpec"/>. SandSim's blast is an instantaneous deposit of heat and
/// detonation products (nitrogen) that its gas solver turns into a pressure wave; its wall check loads every anchored wall with
/// pressurised gas (or a blast-loaded liquid) on one face and breaks it with plastic hinges (walls of any thickness up to 512 cells,
/// free-standing plates simply supported). A blast in or against a liquid couples into it as a hydraulic pulse (hydrodynamic ram).
/// <list type="bullet">
/// <item>Line: like a kinetic hit, from <see cref="ImpactGeometry.EntryM"/> along the in-plane part of
/// <see cref="ImpactGeometry.Direction"/> (towards the ship's centre when it has none). A line that misses the ship's box is a miss.
/// The hull surface is the first solid matter of the SandSim world on that line (a <see cref="HullProbe"/>); without a probe, or
/// when the line crosses no matter, the point where it enters the ship's box.</item>
/// <item>Contact charge (<see cref="BlastHit.IsContact"/>, or <see cref="BlastHit.StandoffM"/> ≤ 0; a HESH squash head):
/// <see cref="BlastMode.Contact"/>, centred half a cell in front of the hull surface, so SandSim's contact search finds the hull
/// cell under it and its face. Pad radius (<see cref="BlastSpec.RadiusM"/>): <see cref="BlastHit.PadRadiusM"/> when positive,
/// else <see cref="PadRadiusFromYield"/>. SandSim puts <c>ContactCouplingFraction</c> (0.2) of the energy into the plate as a
/// stress wave (spall off the inner face; no exterior gas needed) and the rest into products gas.</item>
/// <item>Gas burst (otherwise): <see cref="BlastMode.Gas"/>, deposit radius <see cref="RadiusCells"/> cells, on the line
/// <see cref="BlastHit.StandoffM"/> before the hull surface, clamped to at least a deposit radius plus a cell off the hull (so the
/// products land in free cells) and into the empty margin round the ship (the grid ends there).</item>
/// <item>Slab energy, gas burst: in 3D the burst spreads over a sphere, so the hull at the standoff s sees <c>Y / (4π s²)</c> per
/// unit area. In SandSim's slab (depth <c>D</c>) the products spread over a cylinder, <c>E / (2π r D)</c> at the placed distance
/// r. Matching the two: <c>E = Y × D × r / (2 s²)</c>, with s at least r, never more than Y; the share of the yield that passes
/// through the slab's depth of the sphere at the hull, the same rule as a kinetic hit's mass and a beam's energy
/// (<see cref="KineticPlanner"/>, <see cref="BeamPlanner"/>).</item>
/// <item>Slab energy, contact charge: the pad is a column 2R across on the hull, like a beam's spot; the slab takes the share of the
/// yield that lies in its depth of the pad, <c>E = Y × min(1, D / 2R)</c> (the same rule as <see cref="BeamPlanner"/>), so the
/// energy per unit area of the pad is kept. The scaling applies to the whole charge; SandSim then splits it between the plate
/// (the stress wave, whose peak SandSim takes as <c>2 E / (π R² D)</c>, i.e. <c>Y / (π R³)</c> here, independent of the slab
/// depth) and the products gas.</item>
/// </list>
/// </summary>
public static class BlastPlanner
{
    /// <summary>Deposit radius of a gas burst, in cells.</summary>
    public const double RadiusCells = 2;

    /// <summary>TNT equivalent, J/kg (Pulsar converts fillers with this).</summary>
    public const double TntJPerKg = 4.184e6;

    /// <summary>Density of the explosive filler taken for <see cref="PadRadiusFromYield"/>, kg/m³ (TNT and similar cast fillers).</summary>
    public const double FillerDensityKgM3 = 1600;

    /// <summary>
    /// Pad radius of a contact charge of yield <paramref name="yieldJ"/> when Pulsar gives none: the filler
    /// (<c>Y / 4.184 MJ/kg</c> at 1600 kg/m³) squashed into a disc a third as thick as its radius, <c>R = ∛(3 V / π)</c>
    /// (about 1.6 × the radius of the same filler as a sphere: 0.16 m for a 30 MJ, 7 kg charge). At least 1 mm.
    /// </summary>
    public static double PadRadiusFromYield(double yieldJ)
    {
        double volume = Math.Max(0, yieldJ) / TntJPerKg / FillerDensityKgM3;
        return Math.Max(1e-3, Math.Cbrt(3 * volume / Math.PI));
    }

    public static BlastPlan Plan(BlastHit hit, ScenePlan plan, double slabDepthM, int index, HullProbe? probe = null)
    {
        var none = new Vec2d(hit.Impact.EntryM.X, hit.Impact.EntryM.Y);
        if (!(hit.YieldJ > 0) || !double.IsFinite(hit.YieldJ))
            return new BlastPlan(null, 0, 0, false, none, "no yield");
        var box = plan.ContentBoundsM;
        var entry = none;
        var d = KineticPlanner.PathDirection(hit.Impact.Direction, null, entry, box);
        if (!KineticPlanner.RayBox(entry, d, box, out double tIn, out double tOut) || tOut < 0)
            return new BlastPlan(null, 0, 0, false, none, "misses the ship");
        tIn = Math.Max(tIn, 0);
        // The hull: the first matter on the line from where it enters the ship's box.
        double tHull = tIn;
        if (probe != null && probe(entry + d * tIn, d, tOut - tIn) is { } dist && double.IsFinite(dist))
            tHull = tIn + Math.Max(0, dist);
        var surface = entry + d * tHull;

        double standoff = hit.StandoffM > 0 && double.IsFinite(hit.StandoffM) ? hit.StandoffM : 0;
        bool contact = hit.IsContact || standoff <= 0;
        if (contact)
        {
            double pad = hit.PadRadiusM > 0 && double.IsFinite(hit.PadRadiusM) ? hit.PadRadiusM : PadRadiusFromYield(hit.YieldJ);
            double energy = hit.YieldJ * Math.Min(1, slabDepthM / (2 * pad));
            double placed = 0.5 * plan.CellM;
            var centre = surface - d * placed;
            var spec = new BlastSpec
            {
                Name = "blast" + index,
                CenterXM = centre.X,
                CenterYM = centre.Y,
                EnergyJ = energy,
                RadiusM = pad,
                DurationS = 0,
                Mode = BlastMode.Contact,
            };
            return new BlastPlan(spec, placed, energy, true, surface);
        }
        else
        {
            double radius = RadiusCells * plan.CellM;
            // Against the hull: SandSim's zero-G exterior sink keeps only the cells next to matter, so the products are put there.
            double placed = 0.5 * plan.CellM;
            double s = Math.Max(standoff, radius);
            double energy = Math.Min(hit.YieldJ, hit.YieldJ * slabDepthM * radius / (2 * s * s));
            var centre = surface - d * placed;
            var spec = new BlastSpec
            {
                Name = "blast" + index,
                CenterXM = centre.X,
                CenterYM = centre.Y,
                EnergyJ = energy,
                RadiusM = radius,
                DurationS = 0,
                Mode = BlastMode.Gas,
            };
            return new BlastPlan(spec, placed, energy, false, surface);
        }
    }
}
