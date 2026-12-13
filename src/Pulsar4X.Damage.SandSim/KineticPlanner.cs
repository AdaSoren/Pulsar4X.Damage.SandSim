using System;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;
using SandSim.Core.Materials;

namespace Pulsar4X.Damage.SandSim;

/// <summary>A <see cref="KineticHit"/> as a SandSim projectile, or the reason it does not reach the ship.</summary>
/// <param name="Spec">The projectile to launch; null when the hit misses.</param>
/// <param name="CrossingS">Simulated time for the projectile to cross the ship along its path.</param>
public sealed record KineticPlan(ProjectileSpec? Spec, double CrossingS, string? Miss = null);

/// <summary>
/// Turns a <see cref="KineticHit"/> into a SandSim <see cref="ProjectileSpec"/> in the plan slice.
/// <list type="bullet">
/// <item>Path: from <see cref="ImpactGeometry.EntryM"/> along the in-plane part of <see cref="ImpactGeometry.Direction"/> (the
/// velocity's when the direction has none); a hit straight along Z is sent from the entry point towards the ship's centre.
/// Things behind the entry point are not hit. A path that misses the ship's box is a miss.</item>
/// <item>Speed: the full relative speed, along that in-plane path.</item>
/// <item>Size: <see cref="KineticHit.ProjectileRadiusM"/>, or the radius of a sphere of the hit's mass at its material's density.</item>
/// <item>Mass in the slab: SandSim simulates a slab <c>SlabDepthM</c> deep; the projectile carries the share of its mass that
/// passes through that depth of its own column, <c>m × slab / (2 r)</c> (its momentum per unit depth), so a heavier or
/// faster hit always does more.</item>
/// </list>
/// </summary>
public static class KineticPlanner
{
    public static KineticPlan Plan(KineticHit hit, ScenePlan plan, MaterialTable sandMaterials, string projectileMaterial,
        MaterialProfile? projectileProfile, double slabDepthM, int index)
    {
        double speed = hit.RelativeVelocityMs.Length;
        if (!(hit.MassKg > 0) || !double.IsFinite(hit.MassKg))
            return new KineticPlan(null, 0, "no mass");
        if (!(speed > 0) || !double.IsFinite(speed))
            return new KineticPlan(null, 0, "no speed");

        var box = plan.ContentBoundsM;
        var entry = new Vec2d(hit.Impact.EntryM.X, hit.Impact.EntryM.Y);
        var d = PathDirection(hit.Impact.Direction, hit.RelativeVelocityMs, entry, box);

        // Where the path enters and leaves the ship's box, from the entry point on.
        if (!RayBox(entry, d, box, out double tIn, out double tOut) || tOut < 0)
            return new KineticPlan(null, 0, "misses the ship");
        tIn = Math.Max(tIn, 0);

        // Projectile material: the hit's own (when SandSim has it as a solid), else the configured default.
        string name = projectileMaterial;
        if (projectileProfile != null || hit.ProjectileMaterialKey != null)
        {
            var mapped = MaterialMapper.Map(hit.ProjectileMaterialKey, projectileProfile);
            if (!MaterialMapper.NonSolids.Contains(mapped.Name) && sandMaterials.IdOf(mapped.Placed) > 0)
                name = mapped.Placed;
        }
        int matId = sandMaterials.IdOf(name);
        if (matId <= 0 || MaterialMapper.NonSolids.Contains(name)) { name = "steel"; matId = sandMaterials.IdOf(name); }
        double density = projectileProfile?.DensityKgM3 > 0 ? projectileProfile.DensityKgM3 : sandMaterials[matId].Density;

        double radius = hit.ProjectileRadiusM > 0 && double.IsFinite(hit.ProjectileRadiusM)
            ? hit.ProjectileRadiusM
            : Math.Cbrt(3 * hit.MassKg / (4 * Math.PI * density));
        // The mass that passes through the slab: the projectile's mass per unit depth of its column times the slab depth.
        double slabMass = hit.MassKg * slabDepthM / (2 * radius);
        // The drawn disc stays inside the margin so the projectile starts clear of the ship.
        double drawRadius = Math.Min(radius, 0.45 * plan.MarginM);

        double back = drawRadius + 1.5 * plan.CellM;
        var start = entry + d * (tIn - back);
        var target = entry + d * tIn;
        double pathM = (tOut - tIn) + back + drawRadius;
        var spec = new ProjectileSpec
        {
            Name = "hit" + index,
            Shape = ProjectileShape.Circle,
            RadiusM = drawRadius,
            Material = name,
            MassKg = slabMass,
            SpeedMs = speed,
            DirectionDeg = Math.Atan2(d.Y, d.X) * 180 / Math.PI,
            Start = StartMode.Position,
            StartXM = start.X,
            StartYM = start.Y,
            TargetXM = target.X,
            TargetYM = target.Y,
        };
        return new KineticPlan(spec, pathM / speed);
    }

    /// <summary>
    /// The in-plane path direction of a hit: <paramref name="direction"/>'s in-plane part, else <paramref name="fallback"/>'s, else
    /// from <paramref name="entry"/> towards the centre of <paramref name="box"/> (a hit straight along Z), else −X.
    /// </summary>
    internal static Vec2d PathDirection(Vec3d direction, Vec3d? fallback, Vec2d entry, Rect2d box)
    {
        var dir = InPlane(direction) ?? (fallback is { } f ? InPlane(f) : null);
        if (dir != null)
            return dir.Value;
        var toCentre = box.Center - entry;
        return toCentre.Length > 1e-9 ? toCentre * (1 / toCentre.Length) : new Vec2d(-1, 0);
    }

    static Vec2d? InPlane(Vec3d v)
    {
        double len = Math.Sqrt(v.X * v.X + v.Y * v.Y);
        if (!(len > 1e-9 * Math.Max(1, v.Length)) || !double.IsFinite(len))
            return null;
        return new Vec2d(v.X / len, v.Y / len);
    }

    /// <summary>Slab test of the ray o + t d against box r: the entry and exit parameters.</summary>
    internal static bool RayBox(Vec2d o, Vec2d d, Rect2d r, out double tIn, out double tOut)
    {
        tIn = double.NegativeInfinity;
        tOut = double.PositiveInfinity;
        bool Slab(double s, double dd, double lo, double hi, ref double a, ref double b)
        {
            if (Math.Abs(dd) < 1e-15) return s >= lo && s <= hi;
            double t0 = (lo - s) / dd, t1 = (hi - s) / dd;
            if (t0 > t1) (t0, t1) = (t1, t0);
            a = Math.Max(a, t0);
            b = Math.Min(b, t1);
            return true;
        }
        if (!Slab(o.X, d.X, r.X, r.MaxX, ref tIn, ref tOut)) return false;
        if (!Slab(o.Y, d.Y, r.Y, r.MaxY, ref tIn, ref tOut)) return false;
        return tIn <= tOut;
    }
}
