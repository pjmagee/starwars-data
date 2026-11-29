using System.Text.RegularExpressions;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// The one href → page rule shared by Phase 5 (<see cref="NodeBuilderBase"/>), Phase 6
/// character-timeline discovery and Holocron backlink discovery (issues #51, #57).
/// <c>raw.pages.wikiUrl</c> stores sub-page slashes encoded (<c>Luke_Skywalker%2FLegends</c>)
/// while article and infobox hrefs keep them literal (<c>Luke_Skywalker/Legends</c>), so a
/// page is registered under its stored URL, its decoded URL and its title, and a link is
/// resolved by its exact href, then the title decoded from the href, then its link text.
/// </summary>
public static class WikiLinkLookup
{
    /// <summary>
    /// Register a page in a lookup under its stored <c>wikiUrl</c>, the URL-decoded
    /// <c>wikiUrl</c> and its title. The first registration of a key wins.
    /// </summary>
    public static void Register(IDictionary<string, int> lookup, int pageId, string? wikiUrl, string? title)
    {
        if (wikiUrl is not null)
        {
            lookup.TryAdd(wikiUrl, pageId);
            lookup.TryAdd(Uri.UnescapeDataString(wikiUrl), pageId);
        }

        if (title is not null)
            lookup.TryAdd(title, pageId);
    }

    /// <summary>
    /// The forms a page's URL takes in hrefs: the stored <c>wikiUrl</c> and, when it differs,
    /// the URL-decoded one (<c>…/Luke_Skywalker%2FLegends</c> and <c>…/Luke_Skywalker/Legends</c>).
    /// </summary>
    public static IReadOnlyList<string> UrlForms(string wikiUrl)
    {
        var decoded = Uri.UnescapeDataString(wikiUrl);
        return decoded == wikiUrl ? [wikiUrl] : [wikiUrl, decoded];
    }

    /// <summary>
    /// A regex that matches an href pointing at the page whose stored URL is
    /// <paramref name="wikiUrl"/>, in either of its <see cref="UrlForms"/> and with an
    /// optional <c>#fragment</c>. It is anchored, so <c>Luke_Skywalker</c> does not match
    /// <c>Luke_Skywalker/Legends</c> or <c>Luke_Skywalker_(clone)</c>.
    /// </summary>
    public static string HrefPattern(string wikiUrl) => "^(?:" + string.Join("|", UrlForms(wikiUrl).Select(Regex.Escape)) + ")(?:#.*)?$";

    /// <summary>
    /// Resolve a link target to a PageId. Order: the exact href, then the page title
    /// decoded from the href, then the link text as a title. The href is tried before
    /// the link text because the text drops the <c>/Legends</c> suffix: a Legends
    /// infobox link <c>[[Luke Skywalker/Legends|Luke Skywalker]]</c> has text
    /// <c>Luke Skywalker</c>, which is the Canon page's title (issue #51).
    /// Returns 0 if unresolved.
    /// </summary>
    public static int Resolve(string? href, string? content, IReadOnlyDictionary<string, int> lookup)
    {
        if (href is not null && lookup.TryGetValue(href, out var byUrl))
            return byUrl;

        var titleFromUrl = TitleFromHref(href);
        if (titleFromUrl is not null && lookup.TryGetValue(titleFromUrl, out var byExtracted))
            return byExtracted;

        if (content is not null && lookup.TryGetValue(content, out var byContent))
            return byContent;

        return 0;
    }

    /// <summary>
    /// Page title from a <c>…/wiki/Page_Title</c> href: URL-decoded, underscores as
    /// spaces, any <c>#fragment</c> removed. Sub-page slashes are kept, so
    /// <c>/wiki/Luke_Skywalker/Legends</c> and <c>/wiki/Luke_Skywalker%2FLegends</c>
    /// both give <c>Luke Skywalker/Legends</c>. Null when the href has no <c>/wiki/</c>.
    /// </summary>
    public static string? TitleFromHref(string? href)
    {
        if (href is null)
            return null;
        var idx = href.LastIndexOf("/wiki/", StringComparison.Ordinal);
        if (idx < 0)
            return null;
        var path = href[(idx + 6)..];
        var hash = path.IndexOf('#');
        if (hash >= 0)
            path = path[..hash];
        var title = Uri.UnescapeDataString(path).Replace('_', ' ').Trim();
        return title.Length == 0 ? null : title;
    }
}
