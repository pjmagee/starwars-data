using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.AI.Agents.Holocron;

/// <summary>Machine-readable reasons written to <c>staleReason</c> and <c>kg.events.reason</c>.</summary>
public static class HolocronStaleReasons
{
    /// <summary>The page a node enrichment targets is gone from <c>kg.nodes</c>.</summary>
    public const string PageDeleted = "page_deleted";

    /// <summary>One endpoint of an edge enrichment is gone from <c>kg.nodes</c>.</summary>
    public const string EndpointDeleted = "endpoint_deleted";

    /// <summary>The page was edited after the enrichment was made and no cited excerpt is still on it.</summary>
    public const string EvidenceChanged = "evidence_changed";

    /// <summary>Every page the evidence quotes is gone from <c>raw.pages</c>.</summary>
    public const string EvidenceSourceDeleted = "evidence_source_deleted";

    /// <summary>Legacy reason (before issue #69): an endpoint's full-page hash changed.</summary>
    public const string LegacyContentChanged = "content_changed";

    /// <summary>Reactivation reason: re-checking the evidence found it still holds.</summary>
    public const string EvidenceHolds = "evidence_holds";
}

/// <summary>Outcome of checking one evidence item, or an enrichment's evidence as a whole.</summary>
public enum EvidenceVerdict
{
    /// <summary>The quoted text is still on its source page (or the page hasn't changed since).</summary>
    Holds,

    /// <summary>The source page changed after the enrichment was made and the excerpt is no longer on it.</summary>
    Changed,

    /// <summary>The source page is gone from <c>raw.pages</c>.</summary>
    SourceDeleted,

    /// <summary>Not enough to decide (no page reference, empty excerpt). Never flips status.</summary>
    Unverifiable,
}

/// <summary>Current state of a cited chunk, if it still exists.</summary>
public sealed record EvidenceChunkState(string ChunkId, int PageId, string ContentHash);

/// <summary>
/// Current state of a page the evidence quotes. <see cref="NormalizedText"/> is
/// <see cref="HolocronEvidenceCheck.Normalize"/> of the page content plus its infobox; it is
/// only loaded when <see cref="HolocronEvidenceCheck.NeedsPageText"/> says the check needs it.
/// </summary>
public sealed record EvidencePageState(int PageId, DateTime? LastModified, string? NormalizedText);

/// <summary>
/// The staleness rule (issue #69): an enrichment is stale only when its evidence no longer holds.
///
/// <para>Each evidence item is checked against the current state of the page it quotes, cheapest test first:</para>
/// <list type="number">
///   <item>The cited chunk still exists with the hash recorded at creation: holds.</item>
///   <item>The source page is gone from <c>raw.pages</c>: source deleted.</item>
///   <item>The page has not been edited since the enrichment was made (<c>lastModified &lt;= createdAt</c>): holds.
///         This keeps evidence that was cited against a sibling chunk, or lightly paraphrased, from being
///         flagged when nothing on the wiki changed.</item>
///   <item>Otherwise, the excerpt must still be on the page: markdown links, punctuation, case and diacritics
///         are normalised away, "…" truncation is honoured, and at least
///         <see cref="CoverageThreshold"/> of the excerpt's words must be covered by word 3-grams found on the page,
///         so a one-word copy-edit doesn't count as a change.</item>
/// </list>
///
/// <para>The page, not the cited chunk, is the reference text: the wiki sync deletes every chunk of a changed
/// page and re-chunking mints new chunk ids, so a missing chunk says nothing about the evidence.</para>
///
/// <para>The enrichment holds if any evidence item holds; it is stale only if, otherwise, at least one item
/// is positively changed or deleted. Unverifiable evidence never flips status in either direction.</para>
/// </summary>
public static class HolocronEvidenceCheck
{
    /// <summary>Share of an excerpt's words that must be found (in word 3-grams) on the current page.</summary>
    public const double CoverageThreshold = 0.8;

    const int ShingleSize = 3;

    static readonly Regex MarkdownImage = new(@"!\[[^\]]*\]\((?:[^()]|\([^()]*\))*\)", RegexOptions.Compiled);
    static readonly Regex MarkdownLink = new(@"\[([^\]]*)\]\((?:[^()]|\([^()]*\))*\)", RegexOptions.Compiled);
    static readonly Regex HtmlTag = new(@"<[^>]+>", RegexOptions.Compiled);
    static readonly Regex Citation = new(@"\[\d+\]", RegexOptions.Compiled);
    static readonly Regex Ellipsis = new(@"\.\.\.|…", RegexOptions.Compiled);

    /// <summary>
    /// Reduce text to lower-case letter/digit words separated by single spaces, padded with a
    /// space at each end so <c>Contains(" word ")</c> matches whole words only. Markdown links keep
    /// their anchor text; images, HTML tags, <c>[1]</c> citation markers and diacritics are dropped.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return " ";

        var s = MarkdownImage.Replace(text, " ");
        s = MarkdownLink.Replace(s, "$1");
        s = HtmlTag.Replace(s, " ");
        s = System.Net.WebUtility.HtmlDecode(s);
        s = Citation.Replace(s, " ");
        s = s.Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(s.Length + 2);
        sb.Append(' ');
        var pendingSpace = false;
        foreach (var ch in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && sb.Length > 1)
                    sb.Append(' ');
                pendingSpace = false;
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                pendingSpace = true;
            }
        }
        sb.Append(' ');
        return sb.ToString();
    }

    /// <summary>
    /// Split an excerpt at "..." / "…" into word lists. The word next to an ellipsis may be cut
    /// mid-word ("Phineas and Ferb: St…"), so it is dropped when the fragment has other words.
    /// </summary>
    public static IReadOnlyList<string[]> Fragments(string? excerpt)
    {
        if (string.IsNullOrWhiteSpace(excerpt))
            return [];
        var parts = Ellipsis.Split(excerpt);
        var result = new List<string[]>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var words = Normalize(parts[i]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (i > 0 && words.Length > 1)
                words = words[1..];
            if (i < parts.Length - 1 && words.Length > 1)
                words = words[..^1];
            if (words.Length > 0)
                result.Add(words);
        }
        return result;
    }

    /// <summary>
    /// Share (0–1) of the excerpt's words found on the page: a fragment found verbatim counts
    /// in full; otherwise each word counts when some word 3-gram containing it is on the page.
    /// Null when the excerpt has no words.
    /// </summary>
    public static double? Coverage(string? excerpt, string normalizedPageText)
    {
        var fragments = Fragments(excerpt);
        if (fragments.Count == 0)
            return null;

        var total = 0;
        var covered = 0;
        foreach (var words in fragments)
        {
            total += words.Length;
            if (normalizedPageText.Contains(' ' + string.Join(' ', words) + ' ', StringComparison.Ordinal))
            {
                covered += words.Length;
                continue;
            }
            if (words.Length < ShingleSize)
                continue;

            var hit = new bool[words.Length];
            for (var i = 0; i + ShingleSize <= words.Length; i++)
            {
                var shingle = ' ' + string.Join(' ', words, i, ShingleSize) + ' ';
                if (normalizedPageText.Contains(shingle, StringComparison.Ordinal))
                {
                    for (var k = i; k < i + ShingleSize; k++)
                        hit[k] = true;
                }
            }
            covered += hit.Count(h => h);
        }
        return (double)covered / total;
    }

    /// <summary>The page an evidence item quotes: its <c>sourcePageId</c>, else the cited chunk's page.</summary>
    public static int? SourcePageOf(EnrichmentEvidence evidence, IReadOnlyDictionary<string, EvidenceChunkState> chunks)
    {
        if (evidence.SourcePageId > 0)
            return evidence.SourcePageId;
        if (!string.IsNullOrEmpty(evidence.ChunkId) && chunks.TryGetValue(evidence.ChunkId, out var chunk))
            return chunk.PageId;
        return null;
    }

    /// <summary>True when the chunk-hash shortcut proves the item holds without reading any page.</summary>
    static bool ChunkUnchanged(EnrichmentEvidence evidence, IReadOnlyDictionary<string, EvidenceChunkState> chunks) =>
        !string.IsNullOrEmpty(evidence.ChunkContentHash)
        && !string.IsNullOrEmpty(evidence.ChunkId)
        && chunks.TryGetValue(evidence.ChunkId, out var chunk)
        && string.Equals(chunk.ContentHash, evidence.ChunkContentHash, StringComparison.Ordinal);

    /// <summary>
    /// True when checking this item will need the page text: the page exists and was edited after
    /// <paramref name="createdAt"/>, and the chunk-hash shortcut doesn't settle it. Lets the caller
    /// load page content only for the pages that need it.
    /// </summary>
    public static bool NeedsPageText(EnrichmentEvidence evidence, DateTime createdAt, IReadOnlyDictionary<string, EvidenceChunkState> chunks, IReadOnlyDictionary<int, EvidencePageState> pages)
    {
        if (ChunkUnchanged(evidence, chunks))
            return false;
        var pageId = SourcePageOf(evidence, chunks);
        if (pageId is null || !pages.TryGetValue(pageId.Value, out var page))
            return false;
        return !UnchangedSince(page, createdAt) && !string.IsNullOrWhiteSpace(evidence.Excerpt);
    }

    static bool UnchangedSince(EvidencePageState page, DateTime createdAt) => page.LastModified is { } lm && lm <= createdAt;

    /// <summary>Check one evidence item. See the class summary for the order of tests.</summary>
    public static EvidenceVerdict CheckItem(EnrichmentEvidence evidence, DateTime createdAt, IReadOnlyDictionary<string, EvidenceChunkState> chunks, IReadOnlyDictionary<int, EvidencePageState> pages)
    {
        if (ChunkUnchanged(evidence, chunks))
            return EvidenceVerdict.Holds;

        var pageId = SourcePageOf(evidence, chunks);
        if (pageId is null)
            return EvidenceVerdict.Unverifiable;
        if (!pages.TryGetValue(pageId.Value, out var page))
            return EvidenceVerdict.SourceDeleted;
        if (UnchangedSince(page, createdAt))
            return EvidenceVerdict.Holds;
        if (page.NormalizedText is null)
            return EvidenceVerdict.Unverifiable;

        var coverage = Coverage(evidence.Excerpt, page.NormalizedText);
        return coverage switch
        {
            null => EvidenceVerdict.Unverifiable,
            >= CoverageThreshold => EvidenceVerdict.Holds,
            _ => EvidenceVerdict.Changed,
        };
    }

    /// <summary>
    /// Combine per-item verdicts: any item holds → <see cref="EvidenceVerdict.Holds"/>; else any
    /// changed → <see cref="EvidenceVerdict.Changed"/>; else any source deleted →
    /// <see cref="EvidenceVerdict.SourceDeleted"/>; else <see cref="EvidenceVerdict.Unverifiable"/>.
    /// </summary>
    public static EvidenceVerdict Combine(IEnumerable<EvidenceVerdict> items)
    {
        var list = items as IReadOnlyCollection<EvidenceVerdict> ?? items.ToList();
        if (list.Contains(EvidenceVerdict.Holds))
            return EvidenceVerdict.Holds;
        if (list.Contains(EvidenceVerdict.Changed))
            return EvidenceVerdict.Changed;
        if (list.Contains(EvidenceVerdict.SourceDeleted))
            return EvidenceVerdict.SourceDeleted;
        return EvidenceVerdict.Unverifiable;
    }

    /// <summary>Check all of an enrichment's evidence and combine the verdicts.</summary>
    public static EvidenceVerdict Check(
        IEnumerable<EnrichmentEvidence> evidence,
        DateTime createdAt,
        IReadOnlyDictionary<string, EvidenceChunkState> chunks,
        IReadOnlyDictionary<int, EvidencePageState> pages
    ) => Combine(evidence.Select(e => CheckItem(e, createdAt, chunks, pages)));

    /// <summary>
    /// What the daily sweep does with an Active enrichment: the stale reason to record, or null
    /// to leave it Active. A deleted target (orphan) wins over the evidence check.
    /// </summary>
    public static string? SweepReason(bool targetExists, string orphanReason, EvidenceVerdict verdict) =>
        !targetExists
            ? orphanReason
            : verdict switch
            {
                EvidenceVerdict.Changed => HolocronStaleReasons.EvidenceChanged,
                EvidenceVerdict.SourceDeleted => HolocronStaleReasons.EvidenceSourceDeleted,
                _ => null,
            };

    /// <summary>Why a Stale enrichment can't be reactivated, or null when it can.</summary>
    public static string? ReactivationBlocker(bool targetExists, bool replacedByNewer, bool hasSupersededBy, EvidenceVerdict verdict) =>
        hasSupersededBy ? "superseded"
        : replacedByNewer ? "replaced_by_newer"
        : !targetExists ? "orphaned"
        : verdict switch
        {
            EvidenceVerdict.Holds => null,
            EvidenceVerdict.Changed => HolocronStaleReasons.EvidenceChanged,
            EvidenceVerdict.SourceDeleted => HolocronStaleReasons.EvidenceSourceDeleted,
            _ => "unverifiable",
        };

    /// <summary>
    /// Ids of enrichments that a newer, non-Rejected enrichment for the same target replaced.
    /// Supersession is not written as <c>supersededBy</c> by any current code path, so "replaced"
    /// is read from the rows themselves: a later row with the same target key wins. Rows of
    /// different operations on the same edge (Annotate vs FillGap) have different keys and
    /// coexist.
    /// </summary>
    public static HashSet<string> ReplacedByNewer(IEnumerable<(string Id, string TargetKey, DateTime CreatedAt, EnrichmentStatus Status)> rows)
    {
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in rows.Where(r => r.Status != EnrichmentStatus.Rejected).GroupBy(r => r.TargetKey, StringComparer.Ordinal))
        {
            var ordered = group.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id, StringComparer.Ordinal).ToList();
            foreach (var older in ordered.Skip(1))
                replaced.Add(older.Id);
        }
        return replaced;
    }

    /// <summary>Supersession key of a node enrichment.</summary>
    public static string NodeTargetKey(int pageId, string fieldPath) => $"node|{pageId}|{fieldPath}";

    /// <summary>Supersession key of an edge enrichment.</summary>
    public static string EdgeTargetKey(int fromId, int toId, string label, EnrichmentOperation op) => $"edge|{fromId}|{toId}|{label.ToLowerInvariant()}|{op}";
}
