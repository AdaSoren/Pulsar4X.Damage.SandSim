using System;
using System.Collections.Generic;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;

namespace Pulsar4X.Damage.SandSim;

/// <summary>An APHE round's burst as SandSim events: a gas blast and the case fragments.</summary>
/// <param name="Blast">The filler's blast (<see cref="BlastMode.Gas"/>); null when the burst has no yield.</param>
/// <param name="Fragments">The fragment slugs, in launch order (evenly spaced directions).</param>
/// <param name="SlabEnergyJ">Filler energy put into the slab, J.</param>
/// <param name="FragmentSlabMassKg">Fragment mass put into the slab, all slugs together, kg.</param>
/// <param name="FragmentsPerSlug">How many of the round's fragments each slug stands for (before the slab share).</param>
public sealed record BurstPlan(BlastSpec? Blast, IReadOnlyList<ProjectileSpec> Fragments, double SlabEnergyJ, double FragmentSlabMassKg,
    double FragmentsPerSlug);

/// <summary>
/// Turns a <see cref="KineticHit.InternalBurst"/> into SandSim events at the place the engine decided the round goes off (see the
/// engine's APHE rules in the README).
/// <list type="bullet">
/// <item>Filler: a <see cref="BlastMode.Gas"/> blast centred on the burst point, deposit radius <see cref="BlastPlanner.RadiusCells"/>
/// cells. Inside the hull its products load the compartment's walls (SandSim breaks walls of any thickness and free-standing
/// plates), and in or against a liquid tank it couples into the liquid as a hydraulic pulse.</item>
/// <item>Slab energy: the burst spreads over a sphere in 3D and over a cylinder in the slab; matched at the reference distance
/// <c>r</c> = deposit radius + one cell (the nearest the products get to a wall they are not already touching, as a gas
/// <see cref="BlastHit"/> clamped to the hull), <c>E = Y × D / (2 r)</c>, never more than Y. Beyond r a 2D burst falls off as 1/r
/// rather than 1/r², so walls far from the burst see more than in 3D.</item>
/// <item>Fragments: the round's <see cref="InternalBurstSpec.FragmentCount"/> fragments fly out evenly over a sphere; the slab holds
/// the band of that sphere its depth cuts at the same reference distance, so the slab's fragment mass is
/// <c>N × m × D / (2 r)</c> (at most N × m), the same flux rule as the blast. That mass is shared evenly between
/// <c>n = min(N, </c><see cref="MaxSlugs"/><c>)</c> steel slugs in evenly spaced directions (starting on the penetrator's line);
/// so each slug stands for N / n fragments, merged. Each slug is a disc whose column at steel density holds its slab mass
/// (<c>radius = √(m_slug / (π ρ D))</c>); when that is smaller than one particle at SandSim's finest refinement
/// (<c>cell / 2^MaxRung</c>), fewer, heavier slugs are used until each is at least that wide (down to one). Velocity: the
/// penetrator's velocity at the burst plus <see cref="InternalBurstSpec.FragmentSpeedMs"/> along the slug's direction.</item>
/// </list>
/// </summary>
public static class InternalBurstPlanner
{
    /// <summary>Most fragment slugs one burst launches (each is a SandSim projectile event).</summary>
    public const int MaxSlugs = 16;

    /// <summary>Steel density for the fragment slugs (SandSim's "steel"), kg/m³.</summary>
    public const double FragmentDensityKgM3 = 7850;

    /// <summary>Reference distance of the slab rule, metres: a deposit radius plus a cell.</summary>
    public static double ReferenceM(double cellM) => (BlastPlanner.RadiusCells + 1) * cellM;

    /// <param name="burst">The round's burst.</param>
    /// <param name="at">Burst point, world metres.</param>
    /// <param name="velocity">Penetrator velocity at the burst, m/s (in-plane).</param>
    /// <param name="line">The penetrator's direction of travel (unit), for the first slug's direction.</param>
    /// <param name="cellM">Cell size of the plan, m.</param>
    /// <param name="slabDepthM">SandSim's slab depth, m.</param>
    /// <param name="finestM">Size of one particle at SandSim's finest refinement, m.</param>
    /// <param name="index">The hit's index in the batch (for event names).</param>
    public static BurstPlan Plan(InternalBurstSpec burst, Vec2d at, Vec2d velocity, Vec2d line, double cellM, double slabDepthM,
        double finestM, int index)
    {
        double r = ReferenceM(cellM);
        double share = Math.Min(1, slabDepthM / (2 * r));
        BlastSpec? blast = null;
        double energy = 0;
        if (burst.YieldJ > 0 && double.IsFinite(burst.YieldJ))
        {
            energy = burst.YieldJ * share;
            blast = new BlastSpec
            {
                Name = $"hit{index}.burst",
                CenterXM = at.X,
                CenterYM = at.Y,
                EnergyJ = energy,
                RadiusM = BlastPlanner.RadiusCells * cellM,
                DurationS = 0,
                Mode = BlastMode.Gas,
            };
        }

        var fragments = new List<ProjectileSpec>();
        double slabMass = 0, perSlug = 0;
        bool hasFragments = burst.FragmentCount > 0 && burst.FragmentMassKg > 0 && double.IsFinite(burst.FragmentMassKg)
                            && burst.FragmentSpeedMs >= 0 && double.IsFinite(burst.FragmentSpeedMs);
        if (hasFragments)
        {
            slabMass = burst.FragmentCount * burst.FragmentMassKg * share;
            int n = Math.Min(burst.FragmentCount, MaxSlugs);
            double SlugRadius(int count) => Math.Sqrt(slabMass / count / (Math.PI * FragmentDensityKgM3 * slabDepthM));
            while (n > 1 && 2 * SlugRadius(n) < finestM)
                n--;
            double radius = SlugRadius(n);
            perSlug = burst.FragmentCount / (double)n;
            double baseAngle = Math.Atan2(line.Y, line.X);
            double v0 = burst.FragmentSpeedMs;
            for (int k = 0; k < n; k++)
            {
                double a = baseAngle + 2 * Math.PI * k / n;
                var dir = new Vec2d(Math.Cos(a), Math.Sin(a));
                var v = velocity + dir * v0;
                double speed = v.Length;
                // A slug with no speed (the penetrator at rest and no fragment speed) is not launched.
                if (!(speed > 1e-6))
                    continue;
                var start = at + dir * (radius + 0.5 * finestM);
                var target = start + v * (1 / speed) * cellM;
                fragments.Add(new ProjectileSpec
                {
                    Name = $"hit{index}.frag{k}",
                    Shape = ProjectileShape.Circle,
                    RadiusM = radius,
                    Material = "steel",
                    MassKg = slabMass / n,
                    SpeedMs = speed,
                    DirectionDeg = Math.Atan2(v.Y, v.X) * 180 / Math.PI,
                    Start = StartMode.Position,
                    StartXM = start.X,
                    StartYM = start.Y,
                    TargetXM = target.X,
                    TargetYM = target.Y,
                });
            }
            if (fragments.Count == 0)
                slabMass = 0;
        }
        return new BurstPlan(blast, fragments, energy, slabMass, perSlug);
    }
}
