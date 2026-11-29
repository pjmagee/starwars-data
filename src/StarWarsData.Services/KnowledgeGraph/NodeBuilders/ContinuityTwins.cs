using StarWarsData.Models.Entities;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// Canon ↔ Legends page pairs that describe the same subject. Wookieepedia names
/// the Legends article <c>&lt;Title&gt;/Legends</c> when a Canon article <c>&lt;Title&gt;</c>
/// exists. Phase 5 uses the pairs to keep an edge in its source article's continuity:
/// a Legends infobox link that resolves to the Canon page is re-targeted to the
/// <c>/Legends</c> twin, and the reverse for a Canon source (issue #51). A link with
/// no twin is a genuine cross-continuity link and is left alone.
/// </summary>
public sealed class ContinuityTwins
{
    /// <summary>Suffix Wookieepedia appends to the Legends twin of a Canon title.</summary>
    public const string LegendsSuffix = "/Legends";

    public static readonly ContinuityTwins Empty = new(new Dictionary<int, int>(), new Dictionary<int, int>());

    readonly IReadOnlyDictionary<int, int> _canonToLegends;
    readonly IReadOnlyDictionary<int, int> _legendsToCanon;

    public ContinuityTwins(IReadOnlyDictionary<int, int> canonToLegends, IReadOnlyDictionary<int, int> legendsToCanon)
    {
        _canonToLegends = canonToLegends;
        _legendsToCanon = legendsToCanon;
    }

    public int Count => _canonToLegends.Count;

    /// <summary>
    /// Pair every <c>X/Legends</c> Legends page with a Canon page titled <c>X</c>.
    /// Pages whose continuity is not Canon/Legends never pair.
    /// </summary>
    public static ContinuityTwins Build(IEnumerable<(int PageId, string Title, Continuity Continuity)> pages)
    {
        var canonByTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var legendsByBaseTitle = new List<(string BaseTitle, int PageId)>();

        foreach (var (pageId, title, continuity) in pages)
        {
            if (continuity == Continuity.Canon)
                canonByTitle.TryAdd(title, pageId);
            else if (continuity == Continuity.Legends && title.EndsWith(LegendsSuffix, StringComparison.OrdinalIgnoreCase) && title.Length > LegendsSuffix.Length)
                legendsByBaseTitle.Add((title[..^LegendsSuffix.Length], pageId));
        }

        var canonToLegends = new Dictionary<int, int>();
        var legendsToCanon = new Dictionary<int, int>();
        foreach (var (baseTitle, legendsId) in legendsByBaseTitle)
        {
            if (!canonByTitle.TryGetValue(baseTitle, out var canonId))
                continue;
            if (canonToLegends.TryAdd(canonId, legendsId))
                legendsToCanon.TryAdd(legendsId, canonId);
        }

        return new ContinuityTwins(canonToLegends, legendsToCanon);
    }

    /// <summary>
    /// Return the page in the source's continuity for a resolved link target:
    /// the <c>/Legends</c> twin for a Legends source pointing at a Canon page, the
    /// Canon twin for a Canon source pointing at a <c>/Legends</c> page, otherwise
    /// <paramref name="targetPageId"/> unchanged.
    /// </summary>
    public int Align(Continuity sourceContinuity, int targetPageId) =>
        sourceContinuity switch
        {
            Continuity.Legends when _canonToLegends.TryGetValue(targetPageId, out var legendsId) => legendsId,
            Continuity.Canon when _legendsToCanon.TryGetValue(targetPageId, out var canonId) => canonId,
            _ => targetPageId,
        };
}
