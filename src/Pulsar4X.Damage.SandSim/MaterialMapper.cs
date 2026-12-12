using System;
using System.Collections.Generic;
using System.Linq;
using Pulsar4X.Damage.Abstractions;

namespace Pulsar4X.Damage.SandSim;

/// <summary>How a Pulsar material was matched to a SandSim one.</summary>
public enum MaterialMatch
{
    /// <summary>The resource id (a plain key or an armour key) is in the table.</summary>
    Resource,
    /// <summary>A composite's dominant part (largest mass fraction) is in the table.</summary>
    Dominant,
    /// <summary>The nearest SandSim material by the profile's density (an unknown id, a component blend, loose contents).</summary>
    Density,
    /// <summary>Nothing to go on: the default.</summary>
    Default,
}

/// <param name="Name">The SandSim material the Pulsar one stands for.</param>
/// <param name="Placed">The name used to place it in a SandSim scene (SandSim scenes accept only its fixed material names;
/// carbon_dioxide is placed as nitrogen).</param>
public sealed record SandSimMaterial(string Name, string Placed, MaterialMatch Match);

/// <summary>
/// Maps Pulsar4X material keys (<see cref="MaterialKeys"/>) to SandSim materials: a resource or armour key by its resource id,
/// a composite by its <see cref="MaterialKeyInfo.Dominant"/> part, a component blend or loose contents by the profile's
/// density; an id not in the table also goes by density. The profile's own numbers stay the authority for strength (see
/// <see cref="StrengthRatio"/>).
/// </summary>
public static class MaterialMapper
{
    /// <summary>The SandSim materials (Data/materials.json, claude-v2-c) and the density used for nearest-density matching.</summary>
    public static IReadOnlyDictionary<string, double> SandSimDensities { get; } = new Dictionary<string, double>(StringComparer.Ordinal)
    {
        ["steel"] = 7850, ["aluminium"] = 2700, ["titanium"] = 4430, ["copper"] = 8960, ["plastic"] = 950, ["ceramic"] = 3900,
        ["water"] = 917, ["lox"] = 1350, ["lh2"] = 86, ["nitrogen"] = 1030, ["carbon_dioxide"] = 1562, ["air"] = 1.2,
        ["rock"] = 2700, ["carbon"] = 1800, ["glass"] = 2500, ["rp1"] = 900, ["wood"] = 600,
    };

    /// <summary>Pulsar resource / PartMat ids (and a few common spellings) to SandSim materials. Ordinal, case-insensitive.</summary>
    public static IReadOnlyDictionary<string, string> Table { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // steels and dense structural metals
        ["steel"] = "steel", ["stainless-steel"] = "steel", ["iron"] = "steel", ["chromium"] = "steel", ["nickel"] = "steel",
        ["cobalt"] = "steel", ["tungsten"] = "steel", ["rare-earth-elements"] = "steel", ["rare-earth-metal"] = "steel",
        // light metals
        ["aluminium"] = "aluminium", ["aluminum"] = "aluminium", ["lithium"] = "aluminium",
        ["titanium"] = "titanium",
        ["copper"] = "copper", ["electronics"] = "copper",
        // polymers and composites
        ["plastic"] = "plastic", ["delrin"] = "plastic", ["carbon-fibre"] = "plastic", ["carbon-fiber"] = "plastic",
        // ceramics, glass, minerals
        ["ceramic"] = "ceramic", ["silicon"] = "ceramic", ["uranium-oxide"] = "ceramic", ["fissionables"] = "ceramic", ["fissile-fuels"] = "ceramic",
        ["glass"] = "glass",
        ["rock"] = "rock", ["regolith"] = "rock", ["regolith-sifting"] = "rock", ["concrete"] = "rock", ["space-crete"] = "rock", ["spice"] = "rock",
        ["graphite"] = "carbon", ["carbon"] = "carbon",
        ["wood"] = "wood",
        // liquids, cryogens, gases
        ["water"] = "water", ["ice"] = "water",
        ["lox"] = "lox", ["oxygen"] = "lox", ["liquid-oxygen"] = "lox",
        ["lh2"] = "lh2", ["hydrogen"] = "lh2", ["liquid-hydrogen"] = "lh2", ["ntp"] = "lh2",
        ["rp-1"] = "rp1", ["rp1"] = "rp1", ["kerosene"] = "rp1", ["hydrocarbons"] = "rp1", ["methane"] = "rp1",
        ["nitrogen"] = "nitrogen", ["argon-propellant"] = "nitrogen", ["xenon-propellant"] = "nitrogen", ["argon"] = "nitrogen", ["xenon"] = "nitrogen",
        ["carbon-dioxide"] = "carbon_dioxide", ["carbon_dioxide"] = "carbon_dioxide", ["co2"] = "carbon_dioxide",
        ["air"] = "air",
    };

    /// <summary>Candidates for nearest-density matching of a solid (structure, a component blend, unknown resources).</summary>
    public static IReadOnlyList<string> SolidCandidates { get; } = new[] { "steel", "aluminium", "titanium", "copper", "plastic", "ceramic", "glass" };

    /// <summary>Candidates for nearest-density matching of loose stored goods ("contents:" keys): bulk solids.</summary>
    public static IReadOnlyList<string> BulkCandidates { get; } = new[] { "rock", "plastic", "wood", "steel", "aluminium", "copper" };

    /// <summary>Materials that are not a solid at room temperature (never used for a projectile).</summary>
    public static IReadOnlySet<string> NonSolids { get; } = new HashSet<string>(StringComparer.Ordinal)
        { "water", "lox", "lh2", "nitrogen", "carbon_dioxide", "air", "rp1" };

    /// <summary>The material a scene can place for a SandSim material (SandSim scenes only take their fixed names).</summary>
    public static string Placeable(string sandSimName) => sandSimName == "carbon_dioxide" ? "nitrogen" : sandSimName;

    /// <summary>Maps a scene material. <paramref name="profile"/> may be null (then only the key is used).</summary>
    public static SandSimMaterial Map(string? key, MaterialProfile? profile = null)
    {
        key ??= profile?.Key ?? "";
        var info = MaterialKeys.Parse(key);
        double density = profile?.DensityKgM3 ?? 0;
        switch (info.Kind)
        {
            case MaterialKeyKind.Resource:
            case MaterialKeyKind.Armor:
                if (Table.TryGetValue(info.Id, out var r))
                    return Make(r, MaterialMatch.Resource);
                return ByDensity(density, SolidCandidates);
            case MaterialKeyKind.Composite:
                if (info.Dominant is { } dominant && Table.TryGetValue(dominant.Id, out var d))
                    return Make(d, MaterialMatch.Dominant);
                return ByDensity(density, SolidCandidates);
            case MaterialKeyKind.Contents:
                if (Table.TryGetValue(info.Id, out var c))
                    return Make(c, MaterialMatch.Resource);
                return ByDensity(density, BulkCandidates);
            default: // Component: a generic structure blend
                return ByDensity(density, SolidCandidates);
        }
    }

    /// <summary>The candidate with the density nearest to <paramref name="densityKgM3"/> (ties: the earlier candidate); steel with no usable density.</summary>
    public static SandSimMaterial ByDensity(double densityKgM3, IReadOnlyList<string> candidates)
    {
        if (!(densityKgM3 > 0) || !double.IsFinite(densityKgM3) || candidates.Count == 0)
            return Make("steel", MaterialMatch.Default);
        string best = candidates.OrderBy(n => Math.Abs(SandSimDensities[n] - densityKgM3)).First();
        return Make(best, MaterialMatch.Density);
    }

    /// <summary>
    /// The factor a block's bond strength is scaled by so it carries the profile's tensile strength: profile / SandSim, clamped to
    /// [0.05, 20]; 1 when either is unknown or zero.
    /// </summary>
    public static float StrengthRatio(MaterialProfile? profile, double sandSimTensilePa)
    {
        double p = profile?.TensileStrengthPa ?? 0;
        if (!(p > 0) || !double.IsFinite(p) || !(sandSimTensilePa > 0))
            return 1f;
        return (float)Math.Clamp(p / sandSimTensilePa, 0.05, 20);
    }

    static SandSimMaterial Make(string name, MaterialMatch match) => new(name, Placeable(name), match);
}
