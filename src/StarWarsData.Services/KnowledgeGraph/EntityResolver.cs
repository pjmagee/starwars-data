using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.KnowledgeGraph;

/// <summary>How a candidate's name (or alias) matched the query — best first.</summary>
public enum EntityMatchKind
{
    /// <summary>Canonical name equals the query (case/diacritic/punctuation-insensitive).</summary>
    ExactName,

    /// <summary>An infobox alias (<c>properties.Titles</c> etc.) or the name minus its <c>/Legends</c> suffix equals the query.</summary>
    ExactAlias,

    /// <summary>Equal once a leading honorific is dropped from the query ("Count Dooku" → "Dooku").</summary>
    ExactSansHonorific,

    /// <summary>Equal once the name's trailing parenthetical qualifier is dropped ("Ahsoka (novel)").</summary>
    ExactSansQualifier,

    /// <summary>Name or alias starts with the query at a word boundary.</summary>
    Prefix,

    /// <summary>Every query word is a whole word of the name or of one alias.</summary>
    AllWords,

    /// <summary>Every query word is the start of some word in the name or an alias.</summary>
    Partial,
}

/// <summary>The slice of a <c>kg.nodes</c> document the resolver ranks on.</summary>
public sealed record EntityCandidate(
    int PageId,
    string Name,
    string Type,
    Continuity Continuity,
    Realm Realm,
    IReadOnlyList<string> Aliases,
    string? WikiUrl = null,
    int? StartYear = null,
    int? EndYear = null
);

/// <summary>A candidate with its match classification, popularity (edge degree) and final score.</summary>
public sealed record RankedEntity(EntityCandidate Candidate, EntityMatchKind Match, string? MatchedAlias, int Degree, double Score);

/// <summary>Result of one name resolution, including what self-recovery did.</summary>
public sealed record EntityResolution(string Query, IReadOnlyList<RankedEntity> Candidates, IReadOnlyList<string> Notes);

/// <summary>
/// Pure ranking logic behind the agent's entity lookup (spec 046 FR-4). Replaces the old
/// "unanchored regex, sort alphabetically, limit" search that returned
/// "Unidentified human Jedi (Yoda)" for "Yoda" and nothing for "Count Dooku".
///
/// Order of evidence: exact name &gt; exact alias &gt; exact minus honorific &gt; exact minus
/// parenthetical qualifier &gt; prefix &gt; all words &gt; partial words, blended with popularity
/// (edge degree, log-scaled) so that a hub entity matched by words ("Leia Organa" →
/// "Leia Skywalker Organa Solo", ~190 edges) outranks a trivia page matched by prefix
/// ("Leia Organa's sparring partner", 1 edge).
///
/// Alias sources. <c>kg.nodes</c> stores no wiki redirects (the page downloader skips them), so
/// "known aliases" come from two places inside <c>kg.*</c>: the infobox title list on the node,
/// and — the strong one — <b>link anchor text</b>: <c>kg.edges.toName</c> keeps the text other
/// pages used when linking to an entity ("Rebel Alliance" on 398 edges into "Alliance to
/// Restore the Republic", "Leia Organa" on 142 edges into "Leia Skywalker Organa Solo").
/// Anchor usage is passed to <see cref="Rank"/> as evidence and scored by how often it occurs.
///
/// No I/O here: <see cref="KnowledgeGraphQueryService.ResolveEntitiesAsync"/> fetches the
/// candidates and degrees; everything in this class is unit-tested directly.
/// </summary>
public static class EntityResolver
{
    /// <summary>Node properties that carry alternate names. <c>Titles</c> is on every node; the others are rare.</summary>
    public static readonly string[] AliasProperties = ["Titles", "Aliases", "Alternate name(s)"];

    const string LegendsSuffix = "/legends";
    const string CanonSuffix = "/canon";

    // Two-word honorifics are tried before single words so "Jedi Master Yoda" loses both words.
    static readonly string[] TwoWordHonorifics =
    [
        "jedi master",
        "jedi knight",
        "sith lord",
        "dark lord",
        "grand moff",
        "grand admiral",
        "grand master",
        "supreme chancellor",
        "supreme leader",
        "vice admiral",
        "rear admiral",
    ];

    static readonly HashSet<string> Honorifics = new(StringComparer.Ordinal)
    {
        "the",
        "count",
        "countess",
        "lord",
        "lady",
        "master",
        "general",
        "admiral",
        "captain",
        "commander",
        "commodore",
        "colonel",
        "major",
        "lieutenant",
        "sergeant",
        "senator",
        "chancellor",
        "emperor",
        "empress",
        "princess",
        "prince",
        "queen",
        "king",
        "moff",
        "governor",
        "viceroy",
        "duke",
        "duchess",
        "baron",
        "baroness",
        "darth",
        "padawan",
        "sir",
        "dr",
        "doctor",
        "professor",
        "director",
        "chief",
        "mister",
        "mr",
        "mrs",
        "ms",
    };

    /// <summary>In-universe types a bare name most plausibly refers to. A small nudge, never a filter.</summary>
    static readonly HashSet<string> CoreTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Character",
        "Organization",
        "Government",
        "Religion",
        "CelestialBody",
        "System",
        "Species",
        "Battle",
        "War",
        "Family",
        "Droid",
        "IndividualShip",
        "StarshipClass",
        "SpaceStation",
        "City",
        "Military_unit",
        "Company",
        "Sector",
        "Location",
        "Structure",
        "Event",
        "Mission",
    };

    // Base letter → the accented forms Wookieepedia titles actually use ("Padmé", "Dathomiri Æ…").
    static readonly Dictionary<char, string> DiacriticVariants = new()
    {
        ['a'] = "aàáâãäåāă",
        ['c'] = "cçćč",
        ['d'] = "dđ",
        ['e'] = "eèéêëēėęě",
        ['i'] = "iìíîïīį",
        ['l'] = "lł",
        ['n'] = "nñńň",
        ['o'] = "oòóôõöøōő",
        ['r'] = "rř",
        ['s'] = "sśšş",
        ['u'] = "uùúûüūůű",
        ['y'] = "yýÿ",
        ['z'] = "zźżž",
    };

    // ── Normalisation ────────────────────────────────────────────────────

    /// <summary>
    /// Lower-case, strip diacritics, unify apostrophes/dashes, turn every other
    /// non-alphanumeric run into one space. "Padmé  Amidala" → "padme amidala";
    /// "Obi-Wan Kenobi" → "obi wan kenobi". Slashes and parentheses are kept so the
    /// <c>/Legends</c> suffix and trailing qualifiers stay recognisable.
    /// </summary>
    public static string Fold(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var decomposed = value.Trim().Trim('"', '“', '”').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;
        foreach (var raw in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark)
                continue;

            var c = char.ToLowerInvariant(raw);
            c = c switch
            {
                'ø' => 'o',
                'ł' => 'l',
                'đ' => 'd',
                _ => c,
            };

            if (char.IsLetterOrDigit(c) || c is '/' or '(' or ')')
            {
                sb.Append(c);
                lastWasSpace = false;
            }
            else if (c is '\'' or '’' or '‘' or '`')
            {
                // Apostrophes vanish: "Organa's" → "organas", "d'al'" → "dal".
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>Alphanumerics only — makes "C-3PO", "C 3PO" and "C3PO" compare equal.</summary>
    public static string Compact(string folded) => string.Concat(folded.Where(char.IsLetterOrDigit));

    /// <summary>Words of a folded string (alphanumeric runs).</summary>
    public static string[] Words(string folded) => folded.Split([' ', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Drop leading honorifics from a folded query: "count dooku" → "dooku",
    /// "jedi master yoda" → "yoda", "the jedi order" → "jedi order". Never strips the last word.
    /// </summary>
    public static string StripHonorifics(string folded)
    {
        var current = folded;
        while (true)
        {
            var before = current;
            foreach (var two in TwoWordHonorifics)
            {
                if (current.StartsWith(two + " ", StringComparison.Ordinal))
                {
                    current = current[(two.Length + 1)..];
                    break;
                }
            }

            var space = current.IndexOf(' ');
            if (space > 0 && Honorifics.Contains(current[..space]))
                current = current[(space + 1)..];

            if (current == before)
                return current;
        }
    }

    /// <summary>Remove a trailing <c>/Legends</c> or <c>/Canon</c> continuity suffix from a folded name.</summary>
    public static string StripContinuitySuffix(string foldedName)
    {
        if (foldedName.EndsWith(LegendsSuffix, StringComparison.Ordinal))
            return foldedName[..^LegendsSuffix.Length].TrimEnd();
        if (foldedName.EndsWith(CanonSuffix, StringComparison.Ordinal))
            return foldedName[..^CanonSuffix.Length].TrimEnd();
        return foldedName;
    }

    /// <summary>Remove one trailing parenthetical qualifier: "ahsoka (novel)" → "ahsoka".</summary>
    public static string StripQualifier(string foldedName)
    {
        if (!foldedName.EndsWith(')'))
            return foldedName;
        var open = foldedName.LastIndexOf('(');
        return open > 0 ? foldedName[..open].TrimEnd() : foldedName;
    }

    static bool Same(string foldedA, string foldedB) => foldedA.Length > 0 && (foldedA == foldedB || Compact(foldedA) == Compact(foldedB));

    // ── Query ────────────────────────────────────────────────────────────

    /// <summary>A query pre-folded once: the text as typed and, when different, without honorifics.</summary>
    public sealed record ResolverQuery(string Raw, string Folded, string SansHonorific)
    {
        public bool HasHonorific => SansHonorific != Folded;

        public string[] FoldedWords { get; } = Words(Folded);

        public string[] SansHonorificWords { get; } = Words(SansHonorific);

        public bool IsEmpty => Folded.Length == 0;
    }

    public static ResolverQuery Parse(string? query)
    {
        var folded = StripContinuitySuffix(Fold(query));
        return new ResolverQuery(query?.Trim() ?? string.Empty, folded, StripHonorifics(folded));
    }

    // ── Alternate readings of a query ────────────────────────────────────

    /// <summary>
    /// "Darth Sidious (Emperor Palpatine)" → ("Darth Sidious", "Emperor Palpatine"): a name with
    /// a second name in trailing parentheses, which people write for "X, also known as Y". Null
    /// when there is no trailing parenthetical or either side is empty. The caller only uses
    /// this when the text as written is not itself an entity name ("Ahsoka (novel)" is).
    /// </summary>
    public static (string Outer, string Inner)? SplitAlias(string? raw)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (!text.EndsWith(')'))
            return null;
        var open = text.LastIndexOf('(');
        if (open <= 0)
            return null;
        var outer = text[..open].Trim();
        var inner = text[(open + 1)..^1].Trim();
        return Fold(outer).Length == 0 || Fold(inner).Length == 0 ? null : (outer, inner);
    }

    /// <summary>How a query names a family, if it does.</summary>
    /// <param name="Forms">Page-title spellings to try, most likely first ("Skywalker family", "House of Skywalker", …).</param>
    /// <param name="Explicit">True when the query says family / clan / house; false for a bare plural surname ("Skywalkers").</param>
    public sealed record FamilyReading(IReadOnlyList<string> Forms, bool Explicit);

    static readonly string[] FamilyWords = ["family", "clan", "dynasty", "bloodline", "lineage"];

    /// <summary>
    /// Reads a query as a family name: "Skywalker family", "the Skywalkers", "Skywalker family tree",
    /// "House of Organa", "Clan Wren", "Skywalker clan". Wookieepedia titles family pages
    /// "X family", "House of X", "Clan X" or occasionally the bare plural ("Fetts"), so every
    /// spelling is offered. Null when the query does not look like a family.
    /// </summary>
    public static FamilyReading? ReadAsFamily(string? raw)
    {
        var words = Words(StripContinuitySuffix(Fold(raw))).ToList();
        if (words.Count > 1 && words[0] == "the")
            words.RemoveAt(0);
        if (words.Count > 1 && words[^1] == "tree")
            words.RemoveAt(words.Count - 1);
        if (words.Count == 0 || words.Count > 4)
            return null;

        string? stem = null;
        var isExplicit = false;
        if (words.Count >= 2 && FamilyWords.Contains(words[^1]))
        {
            stem = string.Join(' ', words.Take(words.Count - 1));
            isExplicit = true;
        }
        else if (words.Count >= 3 && words[0] is "house" or "clan" && words[1] == "of")
        {
            stem = string.Join(' ', words.Skip(2));
            isExplicit = true;
        }
        else if (words.Count >= 2 && words[0] is "house" or "clan")
        {
            stem = string.Join(' ', words.Skip(1));
            isExplicit = true;
        }
        else if (words.Count == 1 && words[0].Length > 3 && words[0].EndsWith('s') && !words[0].EndsWith("ss", StringComparison.Ordinal))
        {
            stem = words[0][..^1];
        }

        if (string.IsNullOrEmpty(stem) || FamilyWords.Contains(stem))
            return null;
        // A plural stem ("the Skywalkers family") is tried in both forms.
        var stems = stem.EndsWith('s') && stem.Length > 3 && !stem.Contains(' ') ? new[] { stem, stem[..^1] } : [stem];
        var forms = stems.SelectMany(s => new[] { $"{s} family", $"House of {s}", $"Clan {s}", $"{s} clan" }).ToList();
        if (!isExplicit)
            forms.Add(words[0]); // a family page titled with the bare plural
        return new FamilyReading(forms, isExplicit);
    }

    /// <summary>
    /// Merge the rankings of two readings of one query (the two halves of "X (Y)"): entities
    /// both readings found come first — that agreement is the strongest evidence — then the rest,
    /// best match kind and score first.
    /// </summary>
    public static List<RankedEntity> MergeAlternatives(IReadOnlyList<RankedEntity> first, IReadOnlyList<RankedEntity> second)
    {
        var positionInSecond = second.Select((r, i) => (r.Candidate.PageId, i)).ToDictionary(x => x.PageId, x => x.i);
        var both = first
            .Select((r, i) => (Entity: r, Rank: i))
            .Where(x => positionInSecond.ContainsKey(x.Entity.Candidate.PageId))
            .OrderBy(x => x.Rank + positionInSecond[x.Entity.Candidate.PageId])
            .Select(x => x.Entity)
            .ToList();
        var seen = both.Select(r => r.Candidate.PageId).ToHashSet();
        var rest = first.Concat(second).Where(r => seen.Add(r.Candidate.PageId)).OrderBy(r => r.Match).ThenByDescending(r => r.Score);
        return [.. both, .. rest];
    }

    // ── Classification ───────────────────────────────────────────────────

    /// <summary>
    /// Classify how <paramref name="candidate"/> matches <paramref name="query"/>, or null
    /// when it does not match at all. Returns the alias that produced the match when the
    /// canonical name was not what matched.
    /// </summary>
    public static (EntityMatchKind Kind, string? Alias)? Classify(ResolverQuery query, EntityCandidate candidate)
    {
        if (query.IsEmpty)
            return null;

        var foldedName = Fold(candidate.Name);
        var baseName = StripContinuitySuffix(foldedName);
        // Infobox titles are sometimes the page title split over several lines ("Leia Organa" +
        // "A Princess, A General, A Mentor" for one TV episode). A "title" that is merely a piece
        // of the page name is not an alternate name, so it must not earn the alias rung.
        var aliases = candidate.Aliases.Select(a => (Raw: a, Folded: Fold(a))).Where(a => a.Folded.Length > 0 && !baseName.Contains(a.Folded, StringComparison.Ordinal)).ToList();

        if (Same(foldedName, query.Folded))
            return (EntityMatchKind.ExactName, null);

        // "Jedi Order/Legends" is the Legends twin of "Jedi Order": an exact hit, one rung below
        // the page whose title is literally the query.
        if (Same(baseName, query.Folded))
            return (EntityMatchKind.ExactAlias, null);
        foreach (var a in aliases)
        {
            if (Same(a.Folded, query.Folded))
                return (EntityMatchKind.ExactAlias, a.Raw);
        }

        if (query.HasHonorific)
        {
            if (Same(baseName, query.SansHonorific))
                return (EntityMatchKind.ExactSansHonorific, null);
            foreach (var a in aliases)
            {
                if (Same(a.Folded, query.SansHonorific))
                    return (EntityMatchKind.ExactSansHonorific, a.Raw);
            }
        }

        var unqualified = StripQualifier(baseName);
        if (unqualified != baseName && (Same(unqualified, query.Folded) || (query.HasHonorific && Same(unqualified, query.SansHonorific))))
            return (EntityMatchKind.ExactSansQualifier, null);

        if (StartsWithWords(baseName, query.Folded) || (query.HasHonorific && StartsWithWords(baseName, query.SansHonorific)))
            return (EntityMatchKind.Prefix, null);
        foreach (var a in aliases)
        {
            if (StartsWithWords(a.Folded, query.Folded))
                return (EntityMatchKind.Prefix, a.Raw);
        }

        var nameWords = Words(baseName);
        if (ContainsAllWords(nameWords, query.FoldedWords, wholeWord: true) || (query.HasHonorific && ContainsAllWords(nameWords, query.SansHonorificWords, wholeWord: true)))
            return (EntityMatchKind.AllWords, null);
        foreach (var a in aliases)
        {
            var aliasWords = Words(a.Folded);
            if (ContainsAllWords(aliasWords, query.FoldedWords, wholeWord: true) || (query.HasHonorific && ContainsAllWords(aliasWords, query.SansHonorificWords, wholeWord: true)))
                return (EntityMatchKind.AllWords, a.Raw);
        }

        if (ContainsAllWords(nameWords, query.FoldedWords, wholeWord: false) || (query.HasHonorific && ContainsAllWords(nameWords, query.SansHonorificWords, wholeWord: false)))
            return (EntityMatchKind.Partial, null);
        foreach (var a in aliases)
        {
            if (ContainsAllWords(Words(a.Folded), query.FoldedWords, wholeWord: false))
                return (EntityMatchKind.Partial, a.Raw);
        }

        return null;
    }

    static bool StartsWithWords(string foldedName, string foldedQuery) =>
        foldedName.Length > foldedQuery.Length && foldedName.StartsWith(foldedQuery, StringComparison.Ordinal) && !char.IsLetterOrDigit(foldedName[foldedQuery.Length]);

    static bool ContainsAllWords(string[] nameWords, string[] queryWords, bool wholeWord)
    {
        if (queryWords.Length == 0)
            return false;
        foreach (var q in queryWords)
        {
            var found = false;
            foreach (var w in nameWords)
            {
                if (wholeWord ? w == q : w.StartsWith(q, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return false;
        }
        return true;
    }

    // ── Scoring ──────────────────────────────────────────────────────────

    /// <summary>
    /// Base score per match kind. The exact rungs sit far above the partial rungs: popularity
    /// (capped at 56, reached only by hubs with 16,000+ edges) cannot lift an ordinary partial
    /// match over a true exact one. The gaps between <see cref="EntityMatchKind.ExactSansQualifier"/>
    /// and the partial rungs are deliberately small, so that a hub entity ("Leia Skywalker
    /// Organa Solo") beats a trivia page that merely shares a prefix or carries a qualifier
    /// ("Leia (The Star Wars)").
    /// </summary>
    public static double BaseScore(EntityMatchKind kind) =>
        kind switch
        {
            EntityMatchKind.ExactName => 100,
            EntityMatchKind.ExactAlias => 92,
            EntityMatchKind.ExactSansHonorific => 88,
            EntityMatchKind.ExactSansQualifier => 58,
            EntityMatchKind.Prefix => 44,
            EntityMatchKind.AllWords => 40,
            _ => 20,
        };

    const double RealmMismatchPenalty = 15;

    /// <summary>Popularity contribution: 4 points per doubling of edge degree, capped.</summary>
    public static double PopularityScore(int degree) => Math.Min(56, 4 * Math.Log2(1 + Math.Max(0, degree)));

    /// <summary>
    /// How much of the alias rung an anchor-text alias earns: one stray link is weak evidence
    /// (0.3), ten or more uses is as good as a declared alias (1.0).
    /// </summary>
    public static double AnchorStrength(int uses) => uses <= 0 ? 0 : Math.Min(1.0, 0.3 + 0.7 * Math.Log2(uses) / Math.Log2(10));

    public static double Score(ResolverQuery query, EntityCandidate candidate, EntityMatchKind kind, int degree, Continuity? preferredContinuity, Realm? preferredRealm, double aliasStrength = 1.0)
    {
        var baseScore = BaseScore(kind);
        if (kind == EntityMatchKind.ExactAlias && aliasStrength < 1.0)
            baseScore = BaseScore(EntityMatchKind.ExactSansQualifier) + (baseScore - BaseScore(EntityMatchKind.ExactSansQualifier)) * Math.Clamp(aliasStrength, 0, 1);
        var score = baseScore + PopularityScore(degree);

        // Coverage: of two partial matches, the one whose name is mostly the query is closer.
        if (kind is EntityMatchKind.Prefix or EntityMatchKind.AllWords or EntityMatchKind.Partial)
        {
            var nameWords = Words(StripContinuitySuffix(Fold(candidate.Name))).Length;
            if (nameWords > 0)
                score += 8.0 * Math.Min(1.0, (double)query.SansHonorificWords.Length / nameWords);
        }

        // Type relevance: a bare name far more often means the person/place/faction than a
        // comic issue or magazine article that happens to carry the name.
        if (string.Equals(candidate.Type, "Character", StringComparison.OrdinalIgnoreCase))
            score += 5;
        else if (CoreTypes.Contains(candidate.Type))
            score += 3;

        // A bare name ("Ahsoka") far more often means the in-universe entity than the series,
        // novel or magazine article named after it. An exact real-world title still wins on its rung.
        var wantsRealWorld = preferredRealm == Realm.Real;
        if (candidate.Realm == Realm.Real && !wantsRealWorld)
            score -= RealmMismatchPenalty;
        else if (candidate.Realm == Realm.Starwars && wantsRealWorld)
            score -= RealmMismatchPenalty;

        // Placeholder pages ("Unidentified human Jedi (Yoda)") are almost never the target.
        if (candidate.Name.StartsWith("Unidentified ", StringComparison.OrdinalIgnoreCase))
            score -= 10;

        // With no continuity filter, prefer the Canon page of a Canon/Legends pair. A site
        // filter (or explicit argument) has already removed the other continuity upstream.
        if (preferredContinuity is null && candidate.Continuity == Continuity.Canon)
            score += 12;

        return score;
    }

    /// <summary>
    /// Classify, score and order candidates. Non-matching candidates are dropped.
    /// <paramref name="anchorUses"/> maps a pageId to the number of edges whose link text is
    /// exactly the query: such a candidate is an alias match even when its own name and titles
    /// do not contain the query at all.
    /// </summary>
    public static List<RankedEntity> Rank(
        ResolverQuery query,
        IEnumerable<EntityCandidate> candidates,
        IReadOnlyDictionary<int, int> degrees,
        Continuity? preferredContinuity = null,
        Realm? preferredRealm = null,
        IReadOnlyDictionary<int, int>? anchorUses = null
    )
    {
        var ranked = new List<RankedEntity>();
        var unmatched = new List<EntityCandidate>();
        foreach (var c in candidates)
        {
            var match = Classify(query, c);
            var uses = anchorUses is not null ? anchorUses.GetValueOrDefault(c.PageId) : 0;
            var degree = degrees.GetValueOrDefault(c.PageId);

            // Score the name match and the anchor-alias match independently; keep the better.
            (EntityMatchKind Kind, string? Alias, double Score)? best = null;
            if (match is { } m)
                best = (m.Kind, m.Alias, Score(query, c, m.Kind, degree, preferredContinuity, preferredRealm));
            if (uses > 0)
            {
                var anchorScore = Score(query, c, EntityMatchKind.ExactAlias, degree, preferredContinuity, preferredRealm, AnchorStrength(uses));
                if (best is null || anchorScore > best.Value.Score)
                    best = (EntityMatchKind.ExactAlias, query.Raw, anchorScore);
            }

            if (best is { } b)
                ranked.Add(new RankedEntity(c, b.Kind, b.Alias, degree, b.Score));
            else
                unmatched.Add(c);
        }

        if (preferredContinuity is null)
            PromoteCanonTwins(ranked, unmatched, degrees);

        return ranked.OrderByDescending(r => r.Score).ThenByDescending(r => r.Degree).ThenBy(r => r.Candidate.Name.Length).ThenBy(r => r.Candidate.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Canon-first for Canon/Legends twins. Wookieepedia names the Legends version of a subject
    /// "X/Legends" precisely because a Canon page for the same subject exists. With no continuity
    /// filter, when such a Legends page wins on an exact or alias match but its Canon twin only
    /// matched loosely (or not by name at all — "Separatists" is an anchor alias of the Legends
    /// Confederacy only), lift the Canon twin just above it. Both stay in the list.
    /// </summary>
    static void PromoteCanonTwins(List<RankedEntity> ranked, List<EntityCandidate> unmatched, IReadOnlyDictionary<int, int> degrees)
    {
        var legendsTwins = ranked
            .Where(r => r.Candidate.Continuity == Continuity.Legends && r.Match <= EntityMatchKind.ExactSansQualifier && Fold(r.Candidate.Name).EndsWith(LegendsSuffix, StringComparison.Ordinal))
            .OrderByDescending(r => r.Score)
            .ToList();

        foreach (var legends in legendsTwins)
        {
            var canonPool = ranked.Where(r => r.Candidate.Continuity == Continuity.Canon).Select(r => r.Candidate).Concat(unmatched.Where(c => c.Continuity == Continuity.Canon));
            var twin = canonPool.Where(c => IsCanonTwin(legends.Candidate, c)).OrderByDescending(c => degrees.GetValueOrDefault(c.PageId)).FirstOrDefault();
            if (twin is null)
                continue;

            var existing = ranked.FindIndex(r => r.Candidate.PageId == twin.PageId);
            var promotedScore = legends.Score + 0.5;
            if (existing >= 0)
            {
                if (ranked[existing].Score < promotedScore)
                    ranked[existing] = ranked[existing] with { Score = promotedScore, Match = legends.Match, MatchedAlias = ranked[existing].MatchedAlias ?? legends.MatchedAlias };
            }
            else
            {
                ranked.Add(new RankedEntity(twin, legends.Match, legends.MatchedAlias, degrees.GetValueOrDefault(twin.PageId), promotedScore));
                unmatched.Remove(twin);
            }
        }
    }

    /// <summary>
    /// Is <paramref name="canon"/> the Canon page of the subject whose Legends page is
    /// <paramref name="legends"/>? Same type, and either the same title once "/Legends" is
    /// removed, an alias cross-reference, or one title's words containing the other's
    /// ("Leia Organa Solo/Legends" ↔ "Leia Skywalker Organa Solo").
    /// </summary>
    public static bool IsCanonTwin(EntityCandidate legends, EntityCandidate canon)
    {
        if (!string.Equals(legends.Type, canon.Type, StringComparison.OrdinalIgnoreCase))
            return false;

        var legendsBase = StripContinuitySuffix(Fold(legends.Name));
        var canonName = Fold(canon.Name);
        if (legendsBase == canonName)
            return true;

        if (legends.Aliases.Any(a => Fold(a) == canonName) || canon.Aliases.Any(a => Fold(a) == legendsBase))
            return true;

        var legendsWords = Words(legendsBase);
        var canonWords = Words(canonName);
        if (legendsWords.Length < 2 || canonWords.Length < 2)
            return false;
        return legendsWords.All(w => canonWords.Contains(w)) || canonWords.All(w => legendsWords.Contains(w));
    }

    /// <summary>
    /// Cheap pre-ranking used to decide which candidates are worth a degree lookup when a
    /// broad query matched hundreds of names. Exact rungs always survive.
    /// </summary>
    public static List<EntityCandidate> Shortlist(ResolverQuery query, IEnumerable<EntityCandidate> candidates, int max)
    {
        return candidates
            .Select(c => (Candidate: c, Match: Classify(query, c)))
            .Where(x => x.Match is not null)
            .OrderBy(x => x.Match!.Value.Kind)
            .ThenBy(x => x.Candidate.Name.StartsWith("Unidentified ", StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Candidate.Realm == Realm.Real)
            .ThenBy(x => Words(Fold(x.Candidate.Name)).Length)
            .Take(max)
            .Select(x => x.Candidate)
            .ToList();
    }

    // ── Presentation ─────────────────────────────────────────────────────

    /// <summary>
    /// One short line that tells two same-named candidates apart:
    /// "Character · Canon · 896 BBY–4 ABY · aka Darth Tyranus · 254 connections".
    /// </summary>
    public static string Disambiguator(RankedEntity entity)
    {
        var c = entity.Candidate;
        var parts = new List<string>
        {
            c.Type,
            c.Continuity is Continuity.Canon or Continuity.Legends ? c.Continuity.ToString()
            : c.Realm == Realm.Real ? "Real world"
            : "Unclassified",
        };

        if (FormatYears(c.StartYear, c.EndYear, c.Realm) is { } years)
            parts.Add(years);

        var foldedName = StripContinuitySuffix(Fold(c.Name));
        var aka = c
            .Aliases.Where(a => Fold(a) is { Length: > 0 } f && !foldedName.Contains(f, StringComparison.Ordinal) && !a.StartsWith('('))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        if (entity.MatchedAlias is { Length: > 0 } matched && !foldedName.Contains(Fold(matched), StringComparison.Ordinal) && !aka.Contains(matched, StringComparer.OrdinalIgnoreCase))
            aka.Insert(0, matched);
        if (aka.Count > 0)
            parts.Add("aka " + string.Join(", ", aka));

        parts.Add(entity.Degree == 1 ? "1 connection" : $"{entity.Degree} connections");
        return string.Join(" · ", parts);
    }

    public static string? FormatYears(int? start, int? end, Realm realm)
    {
        if (start is null && end is null)
            return null;
        string One(int y) =>
            realm == Realm.Real ? y.ToString(CultureInfo.InvariantCulture)
            : y < 0 ? $"{-y} BBY"
            : $"{y} ABY";
        if (start is { } s && end is { } e)
            return s == e ? One(s) : $"{One(s)}–{One(e)}";
        return start is { } only ? $"from {One(only)}" : $"until {One(end!.Value)}";
    }

    public static string MatchLabel(EntityMatchKind kind) =>
        kind switch
        {
            EntityMatchKind.ExactName => "exact",
            EntityMatchKind.ExactAlias => "alias",
            EntityMatchKind.ExactSansHonorific => "exact-without-title",
            EntityMatchKind.ExactSansQualifier => "exact-with-qualifier",
            EntityMatchKind.Prefix => "prefix",
            EntityMatchKind.AllWords => "all-words",
            _ => "partial",
        };

    // ── MongoDB candidate filters (pure builders) ────────────────────────

    /// <summary>
    /// Regex source for one folded word/phrase that tolerates diacritics on the stored side
    /// and any punctuation between characters of the query ("c3po" finds "C-3PO",
    /// "obi wan" finds "Obi-Wan", "padme" finds "Padmé").
    /// </summary>
    public static string LoosePattern(string folded, bool separatorsBetweenEveryChar)
    {
        var sb = new StringBuilder(folded.Length * 6);
        var pendingSeparator = false;
        var first = true;
        foreach (var c in folded)
        {
            if (!char.IsLetterOrDigit(c))
            {
                pendingSeparator = true;
                continue;
            }

            if (!first)
            {
                if (pendingSeparator)
                    sb.Append(@"[\W_]*");
                else if (separatorsBetweenEveryChar)
                    sb.Append(@"['’\-]?");
            }

            sb.Append(DiacriticVariants.TryGetValue(c, out var variants) ? $"[{variants}]" : Regex.Escape(c.ToString()));
            pendingSeparator = false;
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>^(query|query-sans-honorific)( (qualifier)|/Legends)?$ — the guaranteed-inclusion exact rungs.</summary>
    public static string ExactPattern(ResolverQuery query)
    {
        var alternatives = new List<string> { LoosePattern(query.Folded, separatorsBetweenEveryChar: true) };
        if (query.HasHonorific)
            alternatives.Add(LoosePattern(query.SansHonorific, separatorsBetweenEveryChar: true));
        return $@"^(?:{string.Join('|', alternatives)})(?:\s*\(.*\))?(?:/(?:Legends|Canon))?$";
    }

    /// <summary>^(query|query-sans-honorific) followed by a non-word character.</summary>
    public static string PrefixPattern(ResolverQuery query)
    {
        var alternatives = new List<string> { LoosePattern(query.Folded, separatorsBetweenEveryChar: true) };
        if (query.HasHonorific)
            alternatives.Add(LoosePattern(query.SansHonorific, separatorsBetweenEveryChar: true));
        return $@"^(?:{string.Join('|', alternatives)})(?![\p{{L}}\p{{N}}])";
    }

    /// <summary>All query words present as word-starts, in any order (lookaheads).</summary>
    public static string AllWordsPattern(string[] foldedWords) =>
        "^" + string.Concat(foldedWords.Distinct().Select(w => $@"(?=.*(?<![\p{{L}}\p{{N}}]){LoosePattern(w, separatorsBetweenEveryChar: false)})"));

    /// <summary>
    /// Shared scope clause for every candidate query: optional type, continuity and realm.
    /// Realm follows the site convention — a realm filter also admits <c>Unknown</c>.
    /// </summary>
    public static BsonDocument ScopeFilter(string? type, Continuity? continuity, Realm? realm)
    {
        var scope = new BsonDocument();
        if (!string.IsNullOrWhiteSpace(type))
            scope[GraphNodeBsonFields.Type] = type;
        if (continuity is Continuity.Canon or Continuity.Legends)
            scope[GraphNodeBsonFields.Continuity] = continuity.Value.ToString();
        if (realm is { } r and not Realm.Unknown)
            scope[GraphNodeBsonFields.Realm] = new BsonDocument("$in", new BsonArray { r.ToString(), Realm.Unknown.ToString() });
        return scope;
    }

    static BsonDocument NameOrAlias(string pattern)
    {
        var rx = new BsonRegularExpression(pattern, "i");
        var or = new BsonArray { new BsonDocument(GraphNodeBsonFields.Name, rx) };
        foreach (var p in AliasProperties)
            or.Add(new BsonDocument($"{GraphNodeBsonFields.Properties}.{p}", rx));
        return new BsonDocument("$or", or);
    }

    static BsonDocument And(BsonDocument scope, BsonDocument match)
    {
        var filter = new BsonDocument(scope);
        foreach (var el in match)
            filter[el.Name] = el.Value;
        return filter;
    }

    /// <summary>Exact name/alias (with optional qualifier or continuity suffix).</summary>
    public static BsonDocument ExactFilter(ResolverQuery query, string? type, Continuity? continuity, Realm? realm) => And(ScopeFilter(type, continuity, realm), NameOrAlias(ExactPattern(query)));

    /// <summary>Names starting with the query. Name only — it is the indexed field.</summary>
    public static BsonDocument PrefixFilter(ResolverQuery query, string? type, Continuity? continuity, Realm? realm) =>
        And(ScopeFilter(type, continuity, realm), new BsonDocument(GraphNodeBsonFields.Name, new BsonRegularExpression(PrefixPattern(query), "i")));

    /// <summary>Names or aliases containing every query word (as typed, or without the honorific).</summary>
    public static BsonDocument AllWordsFilter(ResolverQuery query, string? type, Continuity? continuity, Realm? realm)
    {
        var clauses = new BsonArray();
        foreach (var el in NameOrAlias(AllWordsPattern(query.FoldedWords))["$or"].AsBsonArray)
            clauses.Add(el);
        if (query.HasHonorific && query.SansHonorificWords.Length > 0)
        {
            foreach (var el in NameOrAlias(AllWordsPattern(query.SansHonorificWords))["$or"].AsBsonArray)
                clauses.Add(el);
        }
        return And(ScopeFilter(type, continuity, realm), new BsonDocument("$or", clauses));
    }

    /// <summary>Fields the resolver needs from <c>kg.nodes</c> — never the full document.</summary>
    public static BsonDocument CandidateProjection()
    {
        var projection = new BsonDocument
        {
            { GraphNodeBsonFields.Name, 1 },
            { GraphNodeBsonFields.Type, 1 },
            { GraphNodeBsonFields.Continuity, 1 },
            { GraphNodeBsonFields.Realm, 1 },
            { GraphNodeBsonFields.WikiUrl, 1 },
            { GraphNodeBsonFields.StartYear, 1 },
            { GraphNodeBsonFields.EndYear, 1 },
        };
        foreach (var p in AliasProperties)
            projection[$"{GraphNodeBsonFields.Properties}.{p}"] = 1;
        return projection;
    }

    public static EntityCandidate ToCandidate(BsonDocument doc)
    {
        var aliases = new List<string>();
        if (doc.TryGetValue(GraphNodeBsonFields.Properties, out var props) && props.IsBsonDocument)
        {
            foreach (var p in AliasProperties)
            {
                if (props.AsBsonDocument.TryGetValue(p, out var values) && values.IsBsonArray)
                    aliases.AddRange(values.AsBsonArray.Where(v => v.IsString).Select(v => v.AsString));
            }
        }

        return new EntityCandidate(
            PageId: doc[MongoFields.Id].ToInt32(),
            Name: doc.GetValue(GraphNodeBsonFields.Name, "").AsString,
            Type: doc.GetValue(GraphNodeBsonFields.Type, "").AsString,
            Continuity: Enum.TryParse<Continuity>(doc.GetValue(GraphNodeBsonFields.Continuity, "Unknown").AsString, out var c) ? c : Continuity.Unknown,
            Realm: Enum.TryParse<Realm>(doc.GetValue(GraphNodeBsonFields.Realm, "Unknown").AsString, out var r) ? r : Realm.Unknown,
            Aliases: aliases,
            WikiUrl: doc.TryGetValue(GraphNodeBsonFields.WikiUrl, out var url) && url.IsString ? url.AsString : null,
            StartYear: doc.TryGetValue(GraphNodeBsonFields.StartYear, out var sy) && sy.IsNumeric ? sy.ToInt32() : null,
            EndYear: doc.TryGetValue(GraphNodeBsonFields.EndYear, out var ey) && ey.IsNumeric ? ey.ToInt32() : null
        );
    }
}
