using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.NodeBuilders;

namespace StarWarsData.Services.AI.Agents.CharacterTimelines.Workflows;

/// <summary>
/// Infobox link discovery for Phase 6 character timelines (issue #57). Uses the Phase 5
/// rule (<see cref="WikiLinkLookup"/> and <see cref="ContinuityTwins"/>) so a Legends
/// character's links resolve to the <c>/Legends</c> pages, not to the Canon pages whose
/// titles match the link text, and so the <c>%2F</c>-encoded <c>wikiUrl</c> of a
/// <c>/Legends</c> character matches the literal-slash hrefs that point at it.
/// </summary>
internal static class CharacterLinkDiscovery
{
    /// <summary>
    /// Filter for pages whose infobox links to <paramref name="wikiUrl"/>, in its stored
    /// (<c>%2F</c>) or decoded (<c>/</c>) form, with an optional <c>#fragment</c>.
    /// </summary>
    public static BsonDocument IncomingLinkFilter(string wikiUrl) =>
        new(
            "infobox.Data",
            new BsonDocument(
                "$elemMatch",
                new BsonDocument("Links", new BsonDocument("$elemMatch", new BsonDocument("Href", new BsonDocument("$regex", MongoSafe.Regex(WikiLinkLookup.HrefPattern(wikiUrl))))))
            )
        );

    /// <summary>
    /// Resolve infobox links to PageIds in the source's continuity: <see cref="WikiLinkLookup.Resolve"/>,
    /// then <see cref="ContinuityTwins.Align"/>. Unresolved links are dropped; order is kept,
    /// duplicates removed.
    /// </summary>
    public static List<int> ResolveLinks(IEnumerable<HyperLink> links, IReadOnlyDictionary<string, int> lookup, ContinuityTwins twins, Continuity sourceContinuity)
    {
        var ids = new List<int>();
        var seen = new HashSet<int>();
        foreach (var link in links)
        {
            var id = WikiLinkLookup.Resolve(NullIfEmpty(link.Href), NullIfEmpty(link.Content), lookup);
            if (id == 0)
                continue;
            id = twins.Align(sourceContinuity, id);
            if (seen.Add(id))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// Load the pages a character's infobox links can resolve to (by stored URL, by title
    /// decoded from the href, by link text), plus their Canon/Legends twins, and resolve the
    /// links to PageIds in <paramref name="sourceContinuity"/>.
    /// </summary>
    public static async Task<List<int>> ResolveOutgoingAsync(IMongoCollection<Page> pages, IReadOnlyCollection<HyperLink> links, Continuity sourceContinuity, CancellationToken ct)
    {
        if (links.Count == 0)
            return [];

        var hrefs = links.Select(l => l.Href).Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList();
        var titles = links.SelectMany(l => new[] { WikiLinkLookup.TitleFromHref(l.Href), l.Content }).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).Distinct().ToList();

        var candidates = await LoadRefsAsync(pages, Builders<Page>.Filter.Or(Builders<Page>.Filter.In(p => p.WikiUrl, hrefs), Builders<Page>.Filter.In(p => p.Title, titles)), ct);

        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
            WikiLinkLookup.Register(lookup, c.PageId, c.WikiUrl, c.Title);

        var resolved = ResolveLinks(links, lookup, ContinuityTwins.Empty, sourceContinuity);
        if (resolved.Count == 0)
            return resolved;

        // Twins of the resolved targets: X ↔ X/Legends.
        var byId = candidates.GroupBy(c => c.PageId).ToDictionary(g => g.Key, g => g.First());
        var twinTitles = resolved
            .Where(byId.ContainsKey)
            .Select(id => byId[id].Title)
            .Select(t => t.EndsWith(ContinuityTwins.LegendsSuffix, StringComparison.OrdinalIgnoreCase) ? t[..^ContinuityTwins.LegendsSuffix.Length] : t + ContinuityTwins.LegendsSuffix)
            .Distinct()
            .ToList();
        var twinPages = twinTitles.Count == 0 ? [] : await LoadRefsAsync(pages, Builders<Page>.Filter.In(p => p.Title, twinTitles), ct);

        var twins = ContinuityTwins.Build(candidates.Concat(twinPages).Select(p => (p.PageId, p.Title, p.Continuity)));
        return resolved.Select(id => twins.Align(sourceContinuity, id)).Distinct().ToList();
    }

    static async Task<List<PageRef>> LoadRefsAsync(IMongoCollection<Page> pages, FilterDefinition<Page> filter, CancellationToken ct) =>
        await pages.Find(filter).Project(p => new PageRef(p.PageId, p.Title, p.WikiUrl, p.Continuity)).ToListAsync(ct);

    static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    sealed record PageRef(int PageId, string Title, string WikiUrl, Continuity Continuity);
}
