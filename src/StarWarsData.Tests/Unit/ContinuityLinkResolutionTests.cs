using MongoDB.Bson;
using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders.Types;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #51: Phase 5 link resolution keeps an edge in its source article's continuity.
/// A Legends infobox link <c>[[Luke Skywalker/Legends|Luke Skywalker]]</c> must resolve
/// to the <c>/Legends</c> page, not the Canon page whose title matches the link text.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ContinuityLinkResolutionTests
{
    const int CanonLuke = 452217;
    const int LegendsLuke = 319;
    const int Ikrit = 500;
    const int CanonOnly = 600;

    // raw.pages.wikiUrl encodes the sub-page slash; infobox hrefs keep it literal.
    static readonly Dictionary<string, int> Lookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["https://starwars.fandom.com/wiki/Luke_Skywalker"] = CanonLuke,
        ["Luke Skywalker"] = CanonLuke,
        ["https://starwars.fandom.com/wiki/Luke_Skywalker%2FLegends"] = LegendsLuke,
        ["Luke Skywalker/Legends"] = LegendsLuke,
        ["https://starwars.fandom.com/wiki/Ikrit"] = Ikrit,
        ["Ikrit"] = Ikrit,
        ["https://starwars.fandom.com/wiki/Grogu"] = CanonOnly,
        ["Grogu"] = CanonOnly,
    };

    static readonly ContinuityTwins Twins = ContinuityTwins.Build([
        (CanonLuke, "Luke Skywalker", Continuity.Canon),
        (LegendsLuke, "Luke Skywalker/Legends", Continuity.Legends),
        (Ikrit, "Ikrit", Continuity.Legends),
        (CanonOnly, "Grogu", Continuity.Canon),
    ]);

    [TestMethod]
    [DataRow("https://starwars.fandom.com/wiki/Luke_Skywalker/Legends")]
    [DataRow("https://starwars.fandom.com/wiki/Luke_Skywalker%2FLegends")]
    [DataRow("/wiki/Luke_Skywalker/Legends#Jedi_Master")]
    public void Href_SubPage_ResolvesBeforeLinkText(string href)
    {
        Assert.AreEqual(LegendsLuke, NodeBuilderBase.ResolveLinkTarget(href, "Luke Skywalker", Lookup));
    }

    [TestMethod]
    public void UnresolvableHref_FallsBackToLinkText()
    {
        Assert.AreEqual(CanonLuke, NodeBuilderBase.ResolveLinkTarget("https://starwars.fandom.com/wiki/Some_Redirect", "Luke Skywalker", Lookup));
        Assert.AreEqual(0, NodeBuilderBase.ResolveLinkTarget("https://starwars.fandom.com/wiki/Nope", "Nope", Lookup));
    }

    [TestMethod]
    [DataRow("/wiki/Luke_Skywalker/Legends", "Luke Skywalker/Legends")]
    [DataRow("/wiki/Luke_Skywalker%2FLegends", "Luke Skywalker/Legends")]
    [DataRow("https://x/wiki/C-3PO#Biography", "C-3PO")]
    [DataRow("https://x/wiki/", null)]
    [DataRow("no-wiki-segment", null)]
    public void TitleFromWikiHref_DecodesSubPages(string href, string? expected)
    {
        Assert.AreEqual(expected, NodeBuilderBase.TitleFromWikiHref(href));
    }

    [TestMethod]
    public void Twins_PairOnlyCanonTitleWithLegendsSuffix()
    {
        Assert.AreEqual(1, Twins.Count);
        Assert.AreEqual(LegendsLuke, Twins.Align(Continuity.Legends, CanonLuke));
        Assert.AreEqual(CanonLuke, Twins.Align(Continuity.Canon, LegendsLuke));
    }

    [TestMethod]
    public void Twins_LeaveSameContinuityAndUnpairedTargets()
    {
        Assert.AreEqual(CanonLuke, Twins.Align(Continuity.Canon, CanonLuke));
        Assert.AreEqual(LegendsLuke, Twins.Align(Continuity.Legends, LegendsLuke));
        // Genuine cross-continuity link: no Legends twin exists.
        Assert.AreEqual(CanonOnly, Twins.Align(Continuity.Legends, CanonOnly));
        Assert.AreEqual(Ikrit, Twins.Align(Continuity.Canon, Ikrit));
        // Sources outside Canon/Legends are never re-targeted.
        Assert.AreEqual(CanonLuke, Twins.Align(Continuity.Unknown, CanonLuke));
    }

    [TestMethod]
    public void Twins_IgnoreLegendsSuffixWithoutCanonBaseOrWrongContinuity()
    {
        var twins = ContinuityTwins.Build([
            (1, "Orphan/Legends", Continuity.Legends),
            (2, "Mislabelled", Continuity.Legends),
            (3, "Mislabelled/Legends", Continuity.Legends),
            (4, "/Legends", Continuity.Legends),
        ]);
        Assert.AreEqual(0, twins.Count);
    }

    static NodeBuilderContext MastersCase(Continuity sourceContinuity, string href, string content, ContinuityTwins? twins) =>
        NodeBuilderContexts.FromDataItems(
            KgNodeTypes.Character,
            new BsonArray
            {
                new BsonDocument
                {
                    { InfoboxBsonFields.Label, "Masters" },
                    {
                        InfoboxBsonFields.Values,
                        new BsonArray { content }
                    },
                    {
                        InfoboxBsonFields.Links,
                        new BsonArray
                        {
                            new BsonDocument { { InfoboxBsonFields.Content, content }, { InfoboxBsonFields.Href, href } },
                        }
                    },
                },
            },
            sourceTitle: "Anakin Solo",
            continuity: sourceContinuity,
            wikiUrlToPageId: Lookup,
            nodeTypeByPageId: new Dictionary<int, string> { [CanonLuke] = KgNodeTypes.Character, [LegendsLuke] = KgNodeTypes.Character },
            continuityTwins: twins
        );

    [TestMethod]
    public void Builder_LegendsSourceWithSubPageHref_TargetsLegendsNode()
    {
        // Real raw.pages shape for Anakin Solo (Legends) → Masters → Luke Skywalker.
        var ctx = MastersCase(Continuity.Legends, "https://starwars.fandom.com/wiki/Luke_Skywalker/Legends", "Luke Skywalker", twins: null);
        var edge = new CharacterNodeBuilder().Build(ctx).Edges.Single();
        Assert.AreEqual(LegendsLuke, edge.ToId);
        Assert.AreEqual(Continuity.Legends, edge.Continuity);
    }

    [TestMethod]
    public void Builder_LegendsSourceWithUnsuffixedHref_RetargetsToTwin()
    {
        var ctx = MastersCase(Continuity.Legends, "https://starwars.fandom.com/wiki/Luke_Skywalker", "Luke Skywalker", Twins);
        Assert.AreEqual(LegendsLuke, new CharacterNodeBuilder().Build(ctx).Edges.Single().ToId);
    }

    [TestMethod]
    public void Builder_CanonSourcePointingAtLegendsPage_RetargetsToCanonTwin()
    {
        var ctx = MastersCase(Continuity.Canon, "https://starwars.fandom.com/wiki/Luke_Skywalker/Legends", "Luke Skywalker", Twins);
        Assert.AreEqual(CanonLuke, new CharacterNodeBuilder().Build(ctx).Edges.Single().ToId);
    }

    [TestMethod]
    public void Builder_LegendsSourceToCanonOnlyPage_KeepsCrossContinuityLink()
    {
        var ctx = MastersCase(Continuity.Legends, "https://starwars.fandom.com/wiki/Grogu", "Grogu", Twins);
        Assert.AreEqual(CanonOnly, new CharacterNodeBuilder().Build(ctx).Edges.Single().ToId);
    }
}
