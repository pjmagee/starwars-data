using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Services.KnowledgeGraph.Ontology;

/// <summary>
/// The knowledge graph's application ontology (spec 048, research prototype): the class
/// hierarchy over node types and the relationship schema (domain, range, inverse, symmetric,
/// transitive, synonyms), generated from <c>kg.nodes</c> / <c>kg.edges</c> plus
/// <see cref="Definitions.FieldSemantics"/> and the curated layer in <see cref="OntologyCuration"/>.
///
/// <para>Stored as one document per build in <c>kg.ontology</c> (newest wins) and cached in
/// memory by <see cref="KgOntologyProvider"/>. It is derived data: nothing in it may be edited
/// by hand in the database — fix the curation or the ETL source and rebuild (Principle VI).</para>
/// </summary>
[BsonIgnoreExtraElements]
public sealed class KgOntology
{
    /// <summary>Bumped when the document shape changes; readers ignore other versions.</summary>
    public const int CurrentSchemaVersion = 1;

    [BsonId]
    public string Id { get; set; } = "";

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public DateTime BuiltAt { get; set; }

    /// <summary>Node and edge totals the build saw; a cheap staleness check against the live collections.</summary>
    public long Nodes { get; set; }

    public long Edges { get; set; }

    public List<OntologyClass> Classes { get; set; } = [];

    public List<OntologyRelation> Relations { get; set; } = [];

    /// <summary>Data-quality findings: edges outside their declared range, unresolved targets, undeclared labels.</summary>
    public List<OntologyIssue> Issues { get; set; } = [];

    // ── Runtime index (not stored) ───────────────────────────────────────

    Dictionary<string, OntologyClass>? _classes;
    Dictionary<string, OntologyRelation>? _relations;
    Dictionary<string, (OntologyRelation Relation, bool Inverse)>? _spellings;

    Dictionary<string, OntologyClass> ClassIndex => _classes ??= Classes.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

    Dictionary<string, OntologyRelation> RelationIndex => _relations ??= Relations.ToDictionary(r => r.Label, StringComparer.OrdinalIgnoreCase);

    Dictionary<string, (OntologyRelation, bool)> SpellingIndex => _spellings ??= BuildSpellings();

    Dictionary<string, (OntologyRelation, bool)> BuildSpellings()
    {
        var map = new Dictionary<string, (OntologyRelation, bool)>(StringComparer.OrdinalIgnoreCase);
        // Stored labels first: they win over any synonym or reverse spelling.
        foreach (var r in Relations)
            map[r.Label] = (r, false);
        foreach (var r in Relations.Where(r => !string.IsNullOrEmpty(r.Inverse) && !r.Symmetric))
            map.TryAdd(r.Inverse!, (r, true));
        foreach (var r in Relations)
        {
            foreach (var s in r.Synonyms)
                map.TryAdd(Normalise(s), (r, false));
            foreach (var s in r.InverseSynonyms)
                map.TryAdd(Normalise(s), (r, !r.Symmetric));
        }
        return map;
    }

    internal static string Normalise(string phrase) => string.Join('_', phrase.Trim().ToLowerInvariant().Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries));

    public OntologyClass? Class(string name) => ClassIndex.GetValueOrDefault(name);

    public OntologyRelation? Relation(string label) => RelationIndex.GetValueOrDefault(label);

    /// <summary>
    /// Maps a stored label, a reverse label or a natural-language synonym ("trained", "master of",
    /// "homeworld") to the stored relation and the direction to walk it in. Null when unknown.
    /// </summary>
    public (OntologyRelation Relation, bool Inverse)? ResolveRelation(string labelOrPhrase)
    {
        if (string.IsNullOrWhiteSpace(labelOrPhrase))
            return null;
        return SpellingIndex.TryGetValue(Normalise(labelOrPhrase), out var hit) ? hit : null;
    }

    /// <summary>The node type and every class above it, most specific first.</summary>
    public IEnumerable<string> Ancestry(string type)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var c = Class(type); c is not null && seen.Add(c.Name); c = c.Parent is null ? null : Class(c.Parent))
            yield return c.Name;
    }

    /// <summary>True when <paramref name="type"/> is <paramref name="cls"/> or under it.</summary>
    public bool IsA(string type, string cls) => Ancestry(type).Contains(cls, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The types an edge walked in this direction starts from (domain for forward, range for
    /// inverse), as observed in the data. Symmetric relations use both.
    /// </summary>
    public static IEnumerable<OntologyTypeCount> SourceTypes(OntologyRelation r, bool inverse) =>
        r.Symmetric ? r.Domain.Concat(r.Range)
        : inverse ? r.Range
        : r.Domain;

    public static IEnumerable<OntologyTypeCount> TargetTypes(OntologyRelation r, bool inverse) =>
        r.Symmetric ? r.Domain.Concat(r.Range)
        : inverse ? r.Domain
        : r.Range;

    /// <summary>
    /// Relations that leave any of <paramref name="types"/>, either way round, ranked by how many
    /// edges of those types use them. The spelling returned is the one to pass to a traversal.
    /// </summary>
    public List<(string Spelling, OntologyRelation Relation, bool Inverse, long Edges)> RelationsFrom(IReadOnlyCollection<string> types, int limit = 12)
    {
        var set = new HashSet<string>(types, StringComparer.OrdinalIgnoreCase);
        var hits = new List<(string, OntologyRelation, bool, long)>();
        foreach (var r in Relations)
        {
            var fwd = r.Domain.Where(d => set.Contains(d.Type)).Sum(d => d.Edges);
            if (fwd > 0)
                hits.Add((r.Label, r, false, fwd));
            if (r.Symmetric || string.IsNullOrEmpty(r.Inverse))
                continue;
            var rev = r.Range.Where(d => set.Contains(d.Type)).Sum(d => d.Edges);
            if (rev > 0)
                hits.Add((r.Inverse!, r, true, rev));
        }
        return hits.OrderByDescending(h => h.Item4).Take(limit).ToList();
    }
}

/// <summary>A class: either a node type (as stored in <c>kg.nodes.type</c>) or an abstract grouping above types.</summary>
public sealed record OntologyClass(
    string Name,
    string? Parent,
    /// <summary><c>abstract</c> (a grouping, no nodes of its own) or <c>type</c> (a real <c>kg.nodes.type</c>).</summary>
    string Kind,
    /// <summary><c>in-universe</c>, <c>real-world</c> or <c>mixed</c>, from the nodes' realm.</summary>
    string Realm,
    long Nodes,
    long Canon,
    long Legends,
    /// <summary>Infobox scalar properties declared for the type (empty for abstract classes).</summary>
    List<string> Properties
);

public sealed record OntologyTypeCount(string Type, long Edges);

/// <summary>A relationship label with its schema, all derived from the edges that exist.</summary>
public sealed record OntologyRelation(
    string Label,
    string? Inverse,
    string? Category,
    string? Description,
    bool Symmetric,
    /// <summary>Walked hop by hop as a lineage (<see cref="Definitions.HierarchyRegistry"/>).</summary>
    bool Transitive,
    /// <summary>Declared in FieldSemantics (false: an infobox field name stored as a label without a definition).</summary>
    bool Declared,
    long Edges,
    long CanonEdges,
    /// <summary>Share of edges with a year bound (fromYear or toYear).</summary>
    double DatedShare,
    /// <summary>Share of edges whose target could not be resolved to a node type.</summary>
    double UnresolvedShare,
    /// <summary>Source types covering ≥ 95 % of the edges (max 8), most used first.</summary>
    List<OntologyTypeCount> Domain,
    /// <summary>Target types covering ≥ 95 % of the resolved edges (max 8), most used first.</summary>
    List<OntologyTypeCount> Range,
    List<string> DomainClasses,
    List<string> RangeClasses,
    /// <summary>Phrases that mean this relation read forward ("trained by" → apprentice_of).</summary>
    List<string> Synonyms,
    /// <summary>Phrases that mean the inverse ("trained", "mentor of" → apprentice_of walked backwards).</summary>
    List<string> InverseSynonyms
);

/// <summary>
/// A data-quality finding the ontology makes visible (feeds ETL fixes, never runtime patches).
/// <paramref name="Examples"/> holds a few edges behind the finding, attached by the Phase 5 build
/// (<see cref="KgOntologyStore"/>); null when the ontology was built in memory.
/// </summary>
public sealed record OntologyIssue(string Kind, string Label, string? FromType, string? ToType, long Edges, string Detail, List<OntologyIssueExample>? Examples = null);

/// <summary>One edge behind an <see cref="OntologyIssue"/>: enough to open both pages and see what the infobox said.</summary>
public sealed record OntologyIssueExample(int FromId, string FromName, string FromType, int ToId, string ToName, string? ToType);
