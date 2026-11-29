using System.Text.RegularExpressions;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.Agents.CharacterTimelines.Workflows;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #57: Phase 6 character-timeline discovery uses the Phase 5 link rule.
/// <c>raw.pages.wikiUrl</c> stores <c>Luke_Skywalker%2FLegends</c>; hrefs carry
/// <c>Luke_Skywalker/Legends</c>. A Legends character's links must reach the <c>/Legends</c> pages.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class CharacterLinkDiscoveryTests
{
    const string Wiki = "https://starwars.fandom.com/wiki/";
    const int CanonLuke = 452217;
    const int LegendsLuke = 319;
    const int CanonTatooine = 1000;
    const int LegendsTatooine = 1001;
    const int Grogu = 600;

    static Dictionary<string, int> BuildLookup()
    {
        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        WikiLinkLookup.Register(lookup, CanonLuke, Wiki + "Luke_Skywalker", "Luke Skywalker");
        WikiLinkLookup.Register(lookup, LegendsLuke, Wiki + "Luke_Skywalker%2FLegends", "Luke Skywalker/Legends");
        WikiLinkLookup.Register(lookup, CanonTatooine, Wiki + "Tatooine", "Tatooine");
        WikiLinkLookup.Register(lookup, LegendsTatooine, Wiki + "Tatooine%2FLegends", "Tatooine/Legends");
        WikiLinkLookup.Register(lookup, Grogu, Wiki + "Grogu", "Grogu");
        return lookup;
    }

    static readonly ContinuityTwins Twins = ContinuityTwins.Build([
        (CanonLuke, "Luke Skywalker", Continuity.Canon),
        (LegendsLuke, "Luke Skywalker/Legends", Continuity.Legends),
        (CanonTatooine, "Tatooine", Continuity.Canon),
        (LegendsTatooine, "Tatooine/Legends", Continuity.Legends),
        (Grogu, "Grogu", Continuity.Canon),
    ]);

    static HyperLink Link(string content, string href) => new() { Content = content, Href = href };

    [TestMethod]
    public void Register_EncodedWikiUrl_ResolvesLiteralSlashHref()
    {
        var lookup = BuildLookup();
        Assert.IsTrue(lookup.ContainsKey(Wiki + "Luke_Skywalker/Legends"));
        Assert.AreEqual(LegendsLuke, WikiLinkLookup.Resolve(Wiki + "Luke_Skywalker/Legends", "Luke Skywalker", lookup));
        Assert.AreEqual(LegendsLuke, WikiLinkLookup.Resolve(Wiki + "Luke_Skywalker%2FLegends", "Luke Skywalker", lookup));
    }

    [TestMethod]
    public void ResolveLinks_LegendsCharacter_GetsLegendsPages()
    {
        // Real raw.pages shape: Luke Skywalker/Legends → Homeworld [[Tatooine/Legends|Tatooine]].
        var links = new[]
        {
            Link("Tatooine", Wiki + "Tatooine/Legends"),
            Link("Luke Skywalker", Wiki + "Luke_Skywalker"), // unsuffixed: re-targeted to the twin
            Link("Tatooine", Wiki + "Tatooine/Legends#History"), // duplicate after fragment strip
            Link("Grogu", Wiki + "Grogu"), // no twin: a genuine cross-continuity link
            Link("Nowhere", Wiki + "Nowhere"), // unresolved
        };

        var ids = CharacterLinkDiscovery.ResolveLinks(links, BuildLookup(), Twins, Continuity.Legends);

        CollectionAssert.AreEqual(new[] { LegendsTatooine, LegendsLuke, Grogu }, ids);
    }

    [TestMethod]
    public void ResolveLinks_CanonCharacter_GetsCanonTwins()
    {
        var links = new[] { Link("Tatooine", Wiki + "Tatooine/Legends"), Link("Tatooine", Wiki + "Tatooine") };
        CollectionAssert.AreEqual(new[] { CanonTatooine }, CharacterLinkDiscovery.ResolveLinks(links, BuildLookup(), Twins, Continuity.Canon));
    }

    [TestMethod]
    public void UrlForms_EncodedWikiUrl_AddsDecodedForm()
    {
        CollectionAssert.AreEqual(new[] { Wiki + "Luke_Skywalker%2FLegends", Wiki + "Luke_Skywalker/Legends" }, WikiLinkLookup.UrlForms(Wiki + "Luke_Skywalker%2FLegends").ToArray());
        CollectionAssert.AreEqual(new[] { Wiki + "Grogu" }, WikiLinkLookup.UrlForms(Wiki + "Grogu").ToArray());
    }

    [TestMethod]
    [DataRow(Wiki + "Luke_Skywalker/Legends", true)]
    [DataRow(Wiki + "Luke_Skywalker%2FLegends", true)]
    [DataRow(Wiki + "Luke_Skywalker/Legends#Jedi_Master", true)]
    [DataRow(Wiki + "Luke_Skywalker", false)]
    [DataRow(Wiki + "Luke_Skywalker/Legends/Extra", false)]
    public void IncomingHrefPattern_EncodedWikiUrl_MatchesLiteralSlashHref(string href, bool expected)
    {
        var pattern = WikiLinkLookup.HrefPattern(Wiki + "Luke_Skywalker%2FLegends");
        Assert.AreEqual(expected, Regex.IsMatch(href, pattern, RegexOptions.IgnoreCase));
    }

    [TestMethod]
    [DataRow(Wiki + "Luke_Skywalker", true)]
    [DataRow(Wiki + "Luke_Skywalker#Biography", true)]
    [DataRow(Wiki + "Luke_Skywalker/Legends", false)]
    [DataRow(Wiki + "Luke_Skywalker_(clone)", false)]
    public void IncomingHrefPattern_IsAnchored(string href, bool expected)
    {
        Assert.AreEqual(expected, Regex.IsMatch(href, WikiLinkLookup.HrefPattern(Wiki + "Luke_Skywalker"), RegexOptions.IgnoreCase));
    }

    [TestMethod]
    public void IncomingLinkFilter_UsesEscapedAnchoredPattern()
    {
        var filter = CharacterLinkDiscovery.IncomingLinkFilter(Wiki + "Luke_Skywalker%2FLegends");
        var regex = filter["infobox.Data"]["$elemMatch"]["Links"]["$elemMatch"]["Href"]["$regex"].AsBsonRegularExpression;
        Assert.AreEqual(WikiLinkLookup.HrefPattern(Wiki + "Luke_Skywalker%2FLegends"), regex.Pattern);
        Assert.AreEqual("i", regex.Options);
    }
}
