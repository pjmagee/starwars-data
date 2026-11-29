using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// <c>search.chunks.links</c> is the "what links here" signal Holocron uses for backlink
/// discovery and add-edge targets. Chunk text is markdown, so prose links are markdown and
/// only table cells keep raw anchors; before this fix only the anchors were read and ~93%
/// of chunks had no links. Every URL must come out in the <c>kg.nodes.wikiUrl</c> form so
/// it matches a node's stored URL by equality. Migration 0025 mirrors these rules in JS.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ChunkWikiLinkExtractionTests
{
    const string W = "https://starwars.fandom.com/wiki/";

    [TestMethod]
    public void MarkdownProseLink_WithQuotedTitle_IsExtracted()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("Written by [Tom Angleberger](https://starwars.fandom.com/wiki/Tom_Angleberger \"Tom Angleberger\").");
        CollectionAssert.AreEqual(new[] { W + "Tom_Angleberger" }, links);
    }

    [TestMethod]
    public void MarkdownLink_WithoutTitle_IsExtracted()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("See [Tatooine](https://starwars.fandom.com/wiki/Tatooine).");
        CollectionAssert.AreEqual(new[] { W + "Tatooine" }, links);
    }

    [TestMethod]
    public void HtmlAnchor_IsStillExtracted()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("<td><a href=\"https://starwars.fandom.com/wiki/Yoda\" title=\"Yoda\">Yoda</a></td>");
        CollectionAssert.AreEqual(new[] { W + "Yoda" }, links);
    }

    [TestMethod]
    public void EncodedAndLiteralParentheses_GiveTheStoredForm()
    {
        // Markdown encodes the parentheses, HTML keeps them literal; raw.pages.wikiUrl is
        // Uri.EscapeDataString(title), which encodes them. Both must land on that form.
        var text =
            "[Echani](https://starwars.fandom.com/wiki/Echani_%28martial_art%29/Legends \"Echani (martial art)/Legends\") and "
            + "<a href=\"https://starwars.fandom.com/wiki/Unidentified_clone_trooper_lieutenant_(Sarrish)\">x</a>";
        var links = ArticleChunkingService.ExtractWikiLinks(text);
        CollectionAssert.AreEqual(new[] { W + "Echani_%28martial_art%29%2FLegends", W + "Unidentified_clone_trooper_lieutenant_%28Sarrish%29" }, links);
    }

    [TestMethod]
    public void MarkdownLink_WithLiteralBalancedParentheses_IsNotCutShort()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("[episode](https://starwars.fandom.com/wiki/Ahsoka_Tano_(episode) \"Ahsoka Tano (episode)\")");
        CollectionAssert.AreEqual(new[] { W + "Ahsoka_Tano_%28episode%29" }, links);
    }

    [TestMethod]
    public void SubPageSlash_IsEncodedLikeTheNodeUrl()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("[Human](https://starwars.fandom.com/wiki/Human/Legends \"Human/Legends\")");
        CollectionAssert.AreEqual(new[] { W + "Human%2FLegends" }, links);
    }

    [TestMethod]
    public void Fragment_IsDropped_AndDedupedWithThePlainLink()
    {
        var text =
            "[SWG](https://starwars.fandom.com/wiki/Star_Wars_Galaxies#New_Game_Enhancements \"Star Wars Galaxies\") "
            + "<a href=\"https://starwars.fandom.com/wiki/Star_Wars_Galaxies#An_Empire_Divided\">x</a> "
            + "[SWG](https://starwars.fandom.com/wiki/Star_Wars_Galaxies)";
        CollectionAssert.AreEqual(new[] { W + "Star_Wars_Galaxies" }, ArticleChunkingService.ExtractWikiLinks(text));
    }

    [TestMethod]
    public void QuotesApostrophesAndAccents_AreEncodedLikeTheNodeUrl()
    {
        var text =
            "[A](https://starwars.fandom.com/wiki/%22A%22_Squad) " + "[B](https://starwars.fandom.com/wiki/Darth_Desolous's_martial_art) " + "[C](https://starwars.fandom.com/wiki/Padm%C3%A9_Amidala)";
        CollectionAssert.AreEqual(new[] { W + "%22A%22_Squad", W + "Darth_Desolous%27s_martial_art", W + "Padm%C3%A9_Amidala" }, ArticleChunkingService.ExtractWikiLinks(text));
    }

    [TestMethod]
    public void ColonInArticleTitle_IsKept()
    {
        var links = ArticleChunkingService.ExtractWikiLinks("[ANH](https://starwars.fandom.com/wiki/Star_Wars:_Episode_IV_A_New_Hope)");
        CollectionAssert.AreEqual(new[] { W + "Star_Wars%3A_Episode_IV_A_New_Hope" }, links);
    }

    [TestMethod]
    public void NonArticleNamespaces_AreDropped()
    {
        var text =
            "[![img](https://static.wikia.nocookie.net/x.png)](https://starwars.fandom.com/wiki/File:Yoda.png) "
            + "[ISBN](https://starwars.fandom.com/wiki/Special:BookSources/9781419705342 \"Special:BookSources/9781419705342\") "
            + "[c](https://starwars.fandom.com/wiki/Category:Jedi) "
            + "<a href=\"https://starwars.fandom.com/wiki/Template:Cite_web\">t</a> "
            + "[Yoda](https://starwars.fandom.com/wiki/Yoda)";
        CollectionAssert.AreEqual(new[] { W + "Yoda" }, ArticleChunkingService.ExtractWikiLinks(text));
    }

    [TestMethod]
    public void ExternalAndOtherWikiLinks_AreIgnored()
    {
        var text = "[wp](https://en.wikipedia.org/wiki/Yoda) [f](https://starwars.fandom.com/es/wiki/Yoda) [x](https://example.com)";
        Assert.IsEmpty(ArticleChunkingService.ExtractWikiLinks(text));
    }

    [TestMethod]
    public void EmptyText_GivesNoLinks()
    {
        Assert.IsEmpty(ArticleChunkingService.ExtractWikiLinks(""));
        Assert.IsEmpty(ArticleChunkingService.ExtractWikiLinks(null!));
    }

    [TestMethod]
    public void Order_IsFirstOccurrence()
    {
        var text = "[B](https://starwars.fandom.com/wiki/B) [A](https://starwars.fandom.com/wiki/A) [B again](https://starwars.fandom.com/wiki/B)";
        CollectionAssert.AreEqual(new[] { W + "B", W + "A" }, ArticleChunkingService.ExtractWikiLinks(text));
    }

    [TestMethod]
    public void CanonicalWikiUrl_IsIdempotent()
    {
        var once = ArticleChunkingService.CanonicalWikiUrl(W + "Echani_(martial_art)/Legends")!;
        Assert.AreEqual(once, ArticleChunkingService.CanonicalWikiUrl(once));
    }
}
