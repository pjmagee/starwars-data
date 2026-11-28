using System.Text.RegularExpressions;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>What to do with one markdown link in the agent's answer.</summary>
public enum LinkAction
{
    /// <summary>The target is backed by this turn's evidence — leave the link alone.</summary>
    Keep,

    /// <summary>The target cannot be backed — drop the link, keep its text.</summary>
    Strip,

    /// <summary>The target is a real entity but the wrong one for this text — point it at <see cref="LinkVerdict.Url"/>.</summary>
    Rewrite,
}

/// <param name="Reason">Stable outcome name for telemetry (e.g. <c>unverified_page_id</c>); null for <see cref="LinkAction.Keep"/>.</param>
/// <param name="Url">Replacement target for <see cref="LinkAction.Rewrite"/>.</param>
public readonly record struct LinkVerdict(LinkAction Action, string? Reason = null, string? Url = null)
{
    public static readonly LinkVerdict Keep = new(LinkAction.Keep);
}

/// <summary>
/// Verifies the links and reference pageIds an agent writes against
/// <see cref="ToolEvidence"/> (ADR-013). Replaces the "never invent a pageId" /
/// "one pageId per entity" prose rules with a check:
/// <list type="bullet">
///   <item>site link carrying a page id (<c>/graph-explorer/123</c>) → the id must have been seen;</item>
///   <item>the same link whose text is exactly ANOTHER entity's name → repointed (or stripped when ambiguous);</item>
///   <item>Wookieepedia link → its page title (or the URL) must have been seen;</item>
///   <item>any other absolute URL → must appear verbatim in the evidence (blocks invented and injected hosts);</item>
///   <item>non-http schemes → stripped.</item>
/// </list>
/// A stripped link keeps its text, so the answer still reads correctly.
/// </summary>
public sealed partial class LinkVerifier(ToolEvidence evidence)
{
    public static class Reasons
    {
        public const string UnverifiedPageId = "unverified_page_id";
        public const string MismatchedPageId = "mismatched_page_id";
        public const string UnverifiedWikiLink = "unverified_wiki_link";
        public const string UnverifiedExternalLink = "unverified_external_link";
        public const string UnsupportedScheme = "unsupported_scheme";
    }

    // First all-digit path segment of a site-relative URL: /graph-explorer/123, /knowledge-graph/nodes/123?x=y
    [GeneratedRegex(@"^(?<head>/(?:[^/?#]+/)*?)(?<id>\d{1,12})(?<tail>$|[/?#].*)$")]
    private static partial Regex SitePageIdRx();

    // Routes whose id IS the entity the link text names (so a name ↔ id mismatch is meaningful).
    [GeneratedRegex(@"^/(?:graph-explorer|knowledge-graph/nodes)/$", RegexOptions.IgnoreCase)]
    private static partial Regex EntityRouteRx();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:")]
    private static partial Regex SchemeRx();

    public LinkVerdict Verify(string linkText, string url)
    {
        url = url.Trim();
        if (url.Length == 0 || url[0] == '#')
            return LinkVerdict.Keep;

        if (url.StartsWith("//", StringComparison.Ordinal))
            return VerifyAbsolute("https:" + url, url);

        if (SchemeRx().IsMatch(url))
        {
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? VerifyAbsolute(url, url)
                : new LinkVerdict(LinkAction.Strip, Reasons.UnsupportedScheme);
        }

        return VerifySiteRelative(linkText, url[0] == '/' ? url : "/" + url, hadLeadingSlash: url[0] == '/');
    }

    LinkVerdict VerifySiteRelative(string linkText, string path, bool hadLeadingSlash)
    {
        if (SitePageIdRx().Match(path) is not { Success: true } m || !long.TryParse(m.Groups["id"].Value, out var id))
            return LinkVerdict.Keep; // a page without an entity id (/ask, /timeline) — nothing to verify

        if (!evidence.HasId(id))
            return new LinkVerdict(LinkAction.Strip, Reasons.UnverifiedPageId);

        if (EntityRouteRx().IsMatch(m.Groups["head"].Value) && evidence.IsDefiniteMismatch(id, linkText, out var correctId))
        {
            if (correctId is not { } fixedId)
                return new LinkVerdict(LinkAction.Strip, Reasons.MismatchedPageId);
            var rewritten = m.Groups["head"].Value + fixedId + m.Groups["tail"].Value;
            return new LinkVerdict(LinkAction.Rewrite, Reasons.MismatchedPageId, hadLeadingSlash ? rewritten : rewritten[1..]);
        }

        return LinkVerdict.Keep;
    }

    LinkVerdict VerifyAbsolute(string absolute, string original)
    {
        if (!Uri.TryCreate(absolute, UriKind.Absolute, out var uri))
            return new LinkVerdict(LinkAction.Strip, Reasons.UnverifiedExternalLink);

        // Exact URL the tools returned (wikiUrl, sectionUrl, imageUrl) — always fine.
        if (evidence.ContainsText(StripFragmentAndQuery(original)))
            return LinkVerdict.Keep;

        var isWiki = uri.Host.EndsWith("fandom.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.StartsWith("/wiki/", StringComparison.OrdinalIgnoreCase);
        if (!isWiki)
            return new LinkVerdict(LinkAction.Strip, Reasons.UnverifiedExternalLink);

        // A wiki URL is deterministic from the page title, so a link the model built from a
        // title the tools returned is as good as one copied from a wikiUrl field.
        var title = uri.AbsolutePath["/wiki/".Length..];
        return evidence.ContainsText(title) ? LinkVerdict.Keep : new LinkVerdict(LinkAction.Strip, Reasons.UnverifiedWikiLink);
    }

    static string StripFragmentAndQuery(string url)
    {
        var cut = url.IndexOfAny(['#', '?']);
        return cut < 0 ? url : url[..cut];
    }
}
