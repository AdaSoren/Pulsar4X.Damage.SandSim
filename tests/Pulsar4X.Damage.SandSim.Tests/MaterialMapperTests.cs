using System.Linq;
using NUnit.Framework;
using Pulsar4X.Damage.Abstractions;
using SandSim.Core.Harness;
using SandSim.Core.Sim;

namespace Pulsar4X.Damage.SandSim.Tests;

[TestFixture]
public class MaterialMapperTests
{
    [TestCase("aluminium", "aluminium")]
    [TestCase("stainless-steel", "steel")]
    [TestCase("steel", "steel")]
    [TestCase("iron", "steel")]
    [TestCase("titanium", "titanium")]
    [TestCase("copper", "copper")]
    [TestCase("plastic", "plastic")]
    [TestCase("carbon-fibre", "plastic")]
    [TestCase("ceramic", "ceramic")]
    [TestCase("silicon", "ceramic")]
    [TestCase("water", "water")]
    [TestCase("lox", "lox")]
    [TestCase("lh2", "lh2")]
    [TestCase("nitrogen", "nitrogen")]
    [TestCase("carbon-dioxide", "carbon_dioxide")]
    [TestCase("air", "air")]
    [TestCase("regolith", "rock")]
    [TestCase("graphite", "carbon")]
    [TestCase("glass", "glass")]
    [TestCase("rp-1", "rp1")]
    [TestCase("kerosene", "rp1")]
    [TestCase("methane", "rp1")]
    [TestCase("wood", "wood")]
    [TestCase("Aluminum", "aluminium")]
    public void ResourceKeys_MapByTheTable(string key, string expected)
    {
        var m = MaterialMapper.Map(key);
        Assert.That(m.Name, Is.EqualTo(expected));
        Assert.That(m.Match, Is.EqualTo(MaterialMatch.Resource));
    }

    [Test]
    public void ArmorKey_MapsByItsResource()
    {
        var m = MaterialMapper.Map("armor:titanium", new MaterialProfile("armor:titanium", 4500, 520, 7, 1941, 880e6, 950e6, 334));
        Assert.That(m.Name, Is.EqualTo("titanium"));
        Assert.That(m.Match, Is.EqualTo(MaterialMatch.Resource));
    }

    [Test]
    public void Composite_MapsByItsDominantPart()
    {
        string key = "composite:copper=0.300|stainless-steel=0.700";
        Assert.That(MaterialKeys.Parse(key).Dominant!.Value.Id, Is.EqualTo("stainless-steel"));
        var m = MaterialMapper.Map(key, new MaterialProfile(key, 8100, 470, 100, 1600, 220e6, 480e6, 150));
        Assert.That(m.Name, Is.EqualTo("steel"));
        Assert.That(m.Match, Is.EqualTo(MaterialMatch.Dominant));

        var other = MaterialMapper.Map("composite:aluminium=0.600|copper=0.400");
        Assert.That(other.Name, Is.EqualTo("aluminium"));
    }

    [Test]
    public void Composite_WithAnUnknownDominantPart_GoesByDensity()
    {
        string key = "composite:copper=0.100|unobtainium=0.900";
        var m = MaterialMapper.Map(key, new MaterialProfile(key, 4400, 500, 10, 2000, 1e9, 1e9, 300));
        Assert.That(m.Name, Is.EqualTo("titanium"));
        Assert.That(m.Match, Is.EqualTo(MaterialMatch.Density));
    }

    [TestCase(7800, "steel")]
    [TestCase(2600, "aluminium")]
    [TestCase(3500, "ceramic")]
    [TestCase(1000, "plastic")]
    [TestCase(20000, "copper")]
    public void ComponentBlend_UsesTheProfileDensity(double density, string expected)
    {
        var m = MaterialMapper.Map("component:widget", new MaterialProfile("component:widget", density, 500, 10, 1500, 1e8, 2e8, 100));
        Assert.That(m.Name, Is.EqualTo(expected));
        Assert.That(m.Match, Is.EqualTo(MaterialMatch.Density));
    }

    [Test]
    public void Contents_KnownIdByTable_UnknownByDensityAsBulkGoods()
    {
        Assert.That(MaterialMapper.Map("contents:water").Name, Is.EqualTo("water"));
        Assert.That(MaterialMapper.Map("contents:food", new MaterialProfile("contents:food", 800, 800, 1, 1000, 0, 0, 0.1)).Name, Is.EqualTo("plastic"));
        Assert.That(MaterialMapper.Map("contents:ore", new MaterialProfile("contents:ore", 3000, 800, 1, 1000, 0, 0, 0.1)).Name, Is.EqualTo("rock"));
        Assert.That(MaterialMapper.Map("contents:crates", new MaterialProfile("contents:crates", 550, 800, 1, 1000, 0, 0, 0.1)).Name, Is.EqualTo("wood"));
    }

    [Test]
    public void UnknownResource_GoesByDensity_AndWithNoProfile_IsSteel()
    {
        Assert.That(MaterialMapper.Map("unobtainium", new MaterialProfile("unobtainium", 19300, 130, 300, 1337, 1e8, 1.2e8, 25)).Name, Is.EqualTo("copper"));
        var none = MaterialMapper.Map("unobtainium");
        Assert.That(none.Name, Is.EqualTo("steel"));
        Assert.That(none.Match, Is.EqualTo(MaterialMatch.Default));
        Assert.That(MaterialMapper.Map(null).Name, Is.EqualTo("steel"));
        Assert.That(MaterialMapper.Map("composite:").Name, Is.EqualTo("steel"), "a malformed key never throws");
    }

    [Test]
    public void CarbonDioxide_IsPlacedAsNitrogen()
    {
        var m = MaterialMapper.Map("co2");
        Assert.That(m.Name, Is.EqualTo("carbon_dioxide"));
        Assert.That(m.Placed, Is.EqualTo("nitrogen"));
    }

    [Test]
    public void EveryMappedMaterial_ExistsInSandSim_AndCanBePlacedInASandSimScene()
    {
        var data = SimData.LoadDefault();
        var targets = MaterialMapper.Table.Values.Concat(MaterialMapper.SolidCandidates).Concat(MaterialMapper.BulkCandidates).Distinct();
        foreach (string name in targets)
        {
            Assert.That(data.Materials.IdOf(name), Is.GreaterThan(0), name);
            Assert.That(V2Materials.Canonical(MaterialMapper.Placeable(name)), Is.Not.Null, name);
            Assert.That(MaterialMapper.SandSimDensities.ContainsKey(name), Is.True, name);
        }
        foreach (var (name, density) in MaterialMapper.SandSimDensities)
            if (data.Materials.IdOf(name) is int id && id > 0 && data.Materials[id].GasMixture == null)
                Assert.That(data.Materials[id].Density, Is.EqualTo(density).Within(1), name);
    }

    [Test]
    public void StrengthRatio_IsProfileOverSandSim_Clamped()
    {
        var p = new MaterialProfile("x", 1, 1, 1, 1, 1, 700e6, 1);
        Assert.That(MaterialMapper.StrengthRatio(p, 350e6), Is.EqualTo(2f).Within(1e-6));
        Assert.That(MaterialMapper.StrengthRatio(p, 1), Is.EqualTo(20f));
        Assert.That(MaterialMapper.StrengthRatio(p with { TensileStrengthPa = 1 }, 1e9), Is.EqualTo(0.05f).Within(1e-6));
        Assert.That(MaterialMapper.StrengthRatio(p with { TensileStrengthPa = 0 }, 1e9), Is.EqualTo(1f));
        Assert.That(MaterialMapper.StrengthRatio(null, 1e9), Is.EqualTo(1f));
    }
}
