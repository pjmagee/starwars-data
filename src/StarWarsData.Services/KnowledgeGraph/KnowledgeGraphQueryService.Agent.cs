using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph;
using StarWarsData.Services.KnowledgeGraph.Definitions;

namespace StarWarsData.Services;

/// <summary>
/// Agent-facing queries behind the consolidated tool surface (spec 046, ADR-013): ranked
/// entity resolution, per-entity relationship summaries, time-window lookup, relationship
/// aggregation with automatic direction, and schema facts read from the data.
///
/// Every MongoDB filter/pipeline is produced by an <c>internal static Build*</c> function so
/// the continuity rule can be unit-tested without a database. Public methods are
/// <c>virtual</c> so toolkit tests can substitute a recording double.
/// </summary>
public partial class KnowledgeGraphQueryService
{
    /// <summary>How many name matches are worth a popularity (degree) lookup per query.</summary>
    const int ResolverShortlist = 250;

    /// <summary>
    /// A lifespan with a recorded start but no recorded end is only assumed to still be running
    /// this many years later. Without the bound, every ancient figure with an unknown death
    /// date is "alive" in every later year.
    /// </summary>
    internal const int OpenEndedLifespanYears = 120;

    static readonly Lazy<Dictionary<string, string>> ForwardToReverseLabels = new(() =>
        FieldSemantics.Relationships.Values.DistinctBy(d => d.Label).Where(d => !string.IsNullOrEmpty(d.Reverse)).ToDictionary(d => d.Label, d => d.Reverse, StringComparer.OrdinalIgnoreCase)
    );

    static readonly Lazy<Dictionary<string, string>> ReverseToForwardLabels = new(() =>
        FieldSemantics.Relationships.Values.Where(d => !string.IsNullOrEmpty(d.Reverse)).DistinctBy(d => d.Reverse).ToDictionary(d => d.Reverse, d => d.Label, StringComparer.OrdinalIgnoreCase)
    );

    /// <summary>The label an inbound edge reads as from the target's side ("apprentice_of" → "master_of").</summary>
    public static string ReverseOf(string label) => ForwardToReverseLabels.Value.TryGetValue(label, out var reverse) ? reverse : label;

    /// <summary>The registered reverse of <paramref name="label"/>, when FieldSemantics declares one.</summary>
    public static bool TryGetReverse(string label, out string reverse) => ForwardToReverseLabels.Value.TryGetValue(label, out reverse!);

    /// <summary>
    /// Every stored spelling of one relationship: the label itself, the forward label it is the
    /// reverse of, and its own declared reverse.
    /// </summary>
    public static HashSet<string> LabelVariants(string label)
    {
        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { label };
        if (ReverseToForwardLabels.Value.TryGetValue(label, out var forward))
            variants.Add(forward);
        if (ForwardToReverseLabels.Value.TryGetValue(label, out var reverse))
            variants.Add(reverse);
        return variants;
    }

    IMongoCollection<BsonDocument> NodesRaw => _nodes.Database.GetCollection<BsonDocument>(Collections.KgNodes);

    IMongoCollection<BsonDocument> EdgesRaw => _edges.Database.GetCollection<BsonDocument>(Collections.KgEdges);

    Task<List<string>>? _knownTypes;

    /// <summary>Distinct entity types, loaded once per process (the set only changes on a KG rebuild).</summary>
    public virtual Task<List<string>> GetKnownTypesAsync(CancellationToken ct = default) => _knownTypes ??= GetEntityTypesAsync(ct);

    /// <summary>
    /// Everyday words for an entity type → the infobox template name the knowledge graph uses.
    /// A model (or a user) says "Planet"; the graph says "CelestialBody". Applied only when the
    /// target type really exists, and always reported back to the caller.
    /// </summary>
    static readonly Dictionary<string, string[]> TypeSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Planet"] = ["CelestialBody"],
        ["Moon"] = ["CelestialBody"],
        ["World"] = ["CelestialBody"],
        ["Person"] = ["Character"],
        ["People"] = ["Character"],
        ["Faction"] = ["Organization"],
        ["Group"] = ["Organization"],
        ["Order"] = ["Religion", "Organization"],
        ["Ship"] = ["IndividualShip", "StarshipClass"],
        ["Starship"] = ["IndividualShip", "StarshipClass"],
        ["Vessel"] = ["IndividualShip"],
        ["Station"] = ["SpaceStation"],
        ["Conflict"] = ["War", "Battle"],
        ["Film"] = ["Movie"],
        ["Novel"] = ["Book"],
        ["Comic"] = ["ComicBook"],
        ["Game"] = ["VideoGame"],
        ["Show"] = ["TelevisionSeries"],
        ["Series"] = ["TelevisionSeries"],
        ["Episode"] = ["TelevisionEpisode"],
        ["Corporation"] = ["Company"],
        ["Unit"] = ["Military_unit"],
        ["Building"] = ["Structure"],
        ["Place"] = ["Location"],
        ["Creature"] = ["Species"],
        ["Race"] = ["Species"],
        ["Title"] = ["TitleOrPosition"],
        ["Rank"] = ["TitleOrPosition"],
    };

    /// <summary>
    /// Map a type name supplied by the model to a real entity type: exact match (any casing),
    /// then singular/plural, then <see cref="TypeSynonyms"/>. Returns the canonical name, or
    /// null with the closest real types so the caller can say what would work.
    /// </summary>
    public virtual async Task<(string? Type, string? Note, List<string> Closest)> ResolveTypeNameAsync(string? type, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(type))
            return (null, null, []);

        var known = await GetKnownTypesAsync(ct);
        var asked = type.Trim();
        var (resolved, note, closest) = MatchTypeName(asked, known);
        return (resolved, note, closest);
    }

    /// <summary>Pure core of <see cref="ResolveTypeNameAsync"/>.</summary>
    internal static (string? Type, string? Note, List<string> Closest) MatchTypeName(string asked, IReadOnlyCollection<string> known)
    {
        string? Find(string candidate) => known.FirstOrDefault(t => t.Equals(candidate, StringComparison.OrdinalIgnoreCase));

        if (Find(asked) is { } exact)
            return (exact, null, []);

        var singular = asked.EndsWith("s", StringComparison.OrdinalIgnoreCase) ? asked[..^1] : asked;
        if (singular != asked && Find(singular) is { } fromPlural)
            return (fromPlural, null, []);

        if (TypeSynonyms.TryGetValue(singular, out var synonyms) && synonyms.Select(Find).FirstOrDefault(t => t is not null) is { } mapped)
            return (mapped, $"'{asked}' is called {mapped} in the knowledge graph; used {mapped}.", []);

        var closest = known.Where(t => t.Contains(singular, StringComparison.OrdinalIgnoreCase) || singular.Contains(t, StringComparison.OrdinalIgnoreCase)).Take(8).ToList();
        return (null, $"'{asked}' is not an entity type in the knowledge graph." + (closest.Count > 0 ? $" Closest: {string.Join(", ", closest)}." : ""), closest);
    }

    // ── Entity resolution ────────────────────────────────────────────────

    /// <summary>
    /// Resolve a name to ranked knowledge-graph entities (see <see cref="EntityResolver"/>).
    /// Self-recovering: an unknown or over-narrow <paramref name="type"/> is dropped, and a
    /// continuity filter that matches nothing is broadened — each with a note saying so.
    /// </summary>
    public virtual async Task<EntityResolution> ResolveEntitiesAsync(string query, string? type, Continuity? continuity, Realm? realm, int limit, CancellationToken ct = default)
    {
        var parsed = EntityResolver.Parse(MongoSafe.Sanitize(query));
        if (parsed.IsEmpty)
            return new EntityResolution(query ?? string.Empty, [], ["Empty name."]);

        limit = Math.Clamp(limit, 1, 20);
        continuity = continuity is Continuity.Canon or Continuity.Legends ? continuity : null;
        var notes = new List<string>();

        var (typeFilter, typeNote, _) = await ResolveTypeNameAsync(type, ct);
        if (typeNote is not null)
            notes.Add(typeFilter is null ? typeNote + " Searched all types." : typeNote);

        var ranked = await RankCandidatesAsync(parsed, typeFilter, continuity, realm, ct);

        // The model often guesses a plausible but wrong type (Jedi Order is a Religion, Tatooine
        // a CelestialBody). When the typed search has no exact hit, an exact hit of another
        // type is almost certainly what was meant.
        if (typeFilter is not null && (ranked.Count == 0 || ranked[0].Match > EntityMatchKind.ExactSansHonorific))
        {
            var untyped = await RankCandidatesAsync(parsed, null, continuity, realm, ct);
            var exact = untyped.Where(r => r.Match <= EntityMatchKind.ExactSansHonorific).ToList();
            if (exact.Count > 0)
            {
                notes.Add($"No {typeFilter} is named '{parsed.Raw}'; the exact match is a {exact[0].Candidate.Type}.");
                ranked = exact.Concat(ranked.Where(r => exact.All(e => e.Candidate.PageId != r.Candidate.PageId))).ToList();
            }
            else if (ranked.Count == 0 && untyped.Count > 0)
            {
                notes.Add($"No {typeFilter} matched '{parsed.Raw}'; showing other entity types.");
                ranked = untyped;
            }
        }

        // "Darth Sidious (Emperor Palpatine)": when the text as written is not an entity name
        // (a real qualifier such as "Ahsoka (novel)" is, and stops here), read it as two names
        // for one entity and resolve both.
        if (!HasExactHit(ranked) && EntityResolver.SplitAlias(parsed.Raw) is var (outer, inner))
        {
            var halves = await Task.WhenAll(
                RankCandidatesAsync(EntityResolver.Parse(outer), typeFilter, continuity, realm, ct),
                RankCandidatesAsync(EntityResolver.Parse(inner), typeFilter, continuity, realm, ct)
            );
            var merged = EntityResolver.MergeAlternatives(halves[0], halves[1]);
            if (merged.Count == 0 && typeFilter is not null)
            {
                halves = await Task.WhenAll(
                    RankCandidatesAsync(EntityResolver.Parse(outer), null, continuity, realm, ct),
                    RankCandidatesAsync(EntityResolver.Parse(inner), null, continuity, realm, ct)
                );
                merged = EntityResolver.MergeAlternatives(halves[0], halves[1]);
            }
            if (merged.Count > 0)
            {
                ranked = merged;
                notes.Add($"Read '{parsed.Raw}' as two names for one entity ('{outer}' and '{inner}'); entities matching both are listed first.");
            }
        }

        // "Skywalkers" / "Skywalker family" / "House of Organa": prefer the Family entity. A bare
        // plural only wins when nothing in-universe is exactly named that ("Skywalkers" is
        // otherwise a 2004 comic story), an explicit "family" always does.
        if (EntityResolver.ReadAsFamily(parsed.Raw) is { } familyReading && (familyReading.Explicit || !HasExactHit(ranked) || ranked[0].Candidate.Realm == Realm.Real))
        {
            var perForm = await Task.WhenAll(familyReading.Forms.Select(form => RankCandidatesAsync(EntityResolver.Parse(form), KgNodeTypes.Family, continuity, realm, ct)));
            var families = perForm.SelectMany(r => r).Where(r => r.Match <= EntityMatchKind.ExactAlias).DistinctBy(r => r.Candidate.PageId).ToList();
            if (families.Count > 0 && (ranked.Count == 0 || ranked[0].Candidate.PageId != families[0].Candidate.PageId))
            {
                var familyIds = families.Select(f => f.Candidate.PageId).ToHashSet();
                ranked = [.. families, .. ranked.Where(r => !familyIds.Contains(r.Candidate.PageId))];
                notes.Add($"Read '{parsed.Raw}' as the family '{families[0].Candidate.Name}'.");
            }
        }

        if (ranked.Count == 0 && continuity is not null)
        {
            ranked = await RankCandidatesAsync(parsed, null, null, realm, ct);
            if (ranked.Count > 0)
                notes.Add($"Nothing in {continuity} matched '{parsed.Raw}'; these candidates are from other continuities — say so if you use one.");
        }

        return new EntityResolution(parsed.Raw, ranked.Take(limit).ToList(), notes);
    }

    /// <summary>True when the best candidate is the query itself (name, alias, or minus a title / qualifier) rather than a partial match.</summary>
    static bool HasExactHit(IReadOnlyList<RankedEntity> ranked) => ranked.Count > 0 && ranked[0].Match <= EntityMatchKind.ExactSansQualifier;

    async Task<List<RankedEntity>> RankCandidatesAsync(EntityResolver.ResolverQuery query, string? type, Continuity? continuity, Realm? realm, CancellationToken ct)
    {
        var projection = EntityResolver.CandidateProjection();

        // Three bounded queries. The exact rung is fetched on its own so a broad query
        // ("Battle", 2,700 names) can never crowd the true match out of the candidate cap.
        var exactTask = NodesRaw.Find(EntityResolver.ExactFilter(query, type, continuity, realm)).Project(projection).Limit(60).ToListAsync(ct);
        var prefixTask = NodesRaw.Find(EntityResolver.PrefixFilter(query, type, continuity, realm)).Project(projection).Limit(150).ToListAsync(ct);
        var wordsTask = NodesRaw.Find(EntityResolver.AllWordsFilter(query, type, continuity, realm)).Project(projection).Limit(400).ToListAsync(ct);
        var anchorTask = GetAnchorAliasUsesAsync(query, ct);
        await Task.WhenAll(exactTask, prefixTask, wordsTask, anchorTask);

        var candidates = exactTask.Result.Concat(prefixTask.Result).Concat(wordsTask.Result).Select(EntityResolver.ToCandidate).DistinctBy(c => c.PageId).ToList();
        var shortlist = EntityResolver.Shortlist(query, candidates, ResolverShortlist);

        // Anchor-alias targets may not contain the query in their own name at all
        // ("Rebel Alliance" → "Alliance to Restore the Republic"), so load the ones the name
        // queries did not return — within the same type/continuity/realm scope.
        var anchorUses = anchorTask.Result;
        var known = shortlist.Select(c => c.PageId).ToHashSet();
        var missing = anchorUses.Keys.Where(id => !known.Contains(id)).ToList();
        if (missing.Count > 0)
        {
            var scope = EntityResolver.ScopeFilter(type, continuity, realm);
            scope[MongoFields.Id] = new BsonDocument("$in", new BsonArray(missing));
            var extra = await NodesRaw.Find(scope).Project(projection).ToListAsync(ct);
            shortlist.AddRange(extra.Select(EntityResolver.ToCandidate).Where(c => known.Add(c.PageId)));
        }

        if (shortlist.Count == 0)
            return [];

        // With no continuity filter, make sure the Canon page of every "X/Legends" candidate is
        // in the pool (it is simply titled "X") so EntityResolver can rank Canon twins first.
        if (continuity is null)
        {
            const string suffix = "/Legends";
            var twinTitles = shortlist
                .Where(c => c.Continuity == Continuity.Legends && c.Name.EndsWith(suffix, StringComparison.Ordinal))
                .Select(c => c.Name[..^suffix.Length])
                .Where(title => shortlist.All(c => c.Name != title))
                .Distinct()
                .Take(40)
                .ToList();
            if (twinTitles.Count > 0)
            {
                var twinFilter = EntityResolver.ScopeFilter(type, Continuity.Canon, realm);
                twinFilter[GraphNodeBsonFields.Name] = new BsonDocument("$in", new BsonArray(twinTitles));
                var twins = await NodesRaw.Find(twinFilter).Project(projection).ToListAsync(ct);
                shortlist.AddRange(twins.Select(EntityResolver.ToCandidate).Where(c => known.Add(c.PageId)));
            }
        }

        var degrees = await GetDegreesAsync(shortlist.Select(c => c.PageId).ToList(), ct);
        return EntityResolver.Rank(query, shortlist, degrees, continuity, realm, anchorUses);
    }

    /// <summary>
    /// Case-, diacritic- and punctuation-insensitive comparison for link anchor text. Must match
    /// the collation of the <c>ix_toName_ci</c> index on <c>kg.edges</c> (migration 0020 and
    /// <c>InfoboxGraphService</c>) for the index to be used; without the index the query is a
    /// ~90 ms collection scan and still correct.
    /// </summary>
    public static readonly Collation AnchorCollation = new("en", strength: CollationStrength.Primary, alternate: CollationAlternate.Shifted);

    /// <summary>Largest number of distinct targets one anchor text is allowed to nominate.</summary>
    const int MaxAnchorTargets = 12;

    /// <summary>
    /// How many edges use the query (as typed, or without its honorific) as the LINK TEXT for
    /// each target page — <c>kg.edges.toName</c> is the anchor text of the infobox link, which
    /// makes it the knowledge graph's own record of the names other pages call an entity.
    /// </summary>
    public virtual async Task<Dictionary<int, int>> GetAnchorAliasUsesAsync(EntityResolver.ResolverQuery query, CancellationToken ct = default)
    {
        var docs = await EdgesRaw.Aggregate<BsonDocument>(BuildAnchorAliasPipeline(query, MaxAnchorTargets), new AggregateOptions { Collation = AnchorCollation }, ct).ToListAsync(ct);
        return docs.ToDictionary(d => d[MongoFields.Id].ToInt32(), d => d["n"].ToInt32());
    }

    internal static BsonDocument[] BuildAnchorAliasPipeline(EntityResolver.ResolverQuery query, int limit)
    {
        var names = new BsonArray { query.Folded };
        if (query.HasHonorific)
            names.Add(query.SansHonorific);
        return
        [
            new BsonDocument("$match", new BsonDocument(RelationshipEdgeBsonFields.ToName, new BsonDocument("$in", names))),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + RelationshipEdgeBsonFields.ToId }, { "n", new BsonDocument("$sum", 1) } }),
            new BsonDocument("$sort", new BsonDocument("n", -1)),
            new BsonDocument("$limit", limit),
        ];
    }

    /// <summary>
    /// Edge degree (outgoing + inbound) per node — the resolver's popularity signal. Both
    /// halves are covered by <c>ix_fromId_label</c> / <c>ix_toId_label</c>.
    /// </summary>
    public virtual async Task<Dictionary<int, int>> GetDegreesAsync(IReadOnlyCollection<int> pageIds, CancellationToken ct = default)
    {
        var degrees = new Dictionary<int, int>();
        if (pageIds.Count == 0)
            return degrees;

        var ids = new BsonArray(pageIds);
        var outTask = EdgesRaw.Aggregate<BsonDocument>(BuildDegreePipeline(RelationshipEdgeBsonFields.FromId, ids), cancellationToken: ct).ToListAsync(ct);
        var inTask = EdgesRaw.Aggregate<BsonDocument>(BuildDegreePipeline(RelationshipEdgeBsonFields.ToId, ids), cancellationToken: ct).ToListAsync(ct);
        await Task.WhenAll(outTask, inTask);

        foreach (var d in outTask.Result.Concat(inTask.Result))
        {
            var id = d[MongoFields.Id].ToInt32();
            degrees[id] = degrees.GetValueOrDefault(id) + d["n"].ToInt32();
        }
        return degrees;
    }

    internal static BsonDocument[] BuildDegreePipeline(string idField, BsonArray ids) =>
        [
            new BsonDocument("$match", new BsonDocument(idField, new BsonDocument("$in", ids))),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + idField }, { "n", new BsonDocument("$sum", 1) } }),
        ];

    // ── Relationship summary ─────────────────────────────────────────────

    /// <summary>
    /// Edge counts per relationship label for each entity, read from the entity's side:
    /// outgoing edges keep their label, inbound edges are counted under the reverse label
    /// (so Yoda shows <c>master_of</c> for every <c>X apprentice_of Yoda</c> edge). A relationship
    /// stored from both ends counts once, matching the node panel and <c>get_relationships</c>.
    /// </summary>
    public virtual async Task<Dictionary<int, Dictionary<string, int>>> GetRelationshipLabelCountsAsync(IReadOnlyCollection<int> pageIds, Continuity? continuity, CancellationToken ct = default)
    {
        if (pageIds.Count == 0)
            return [];

        var outTask = EdgesRaw.Aggregate<BsonDocument>(BuildLabelCountPipeline(RelationshipEdgeBsonFields.FromId, pageIds, continuity), cancellationToken: ct).ToListAsync(ct);
        var inTask = EdgesRaw.Aggregate<BsonDocument>(BuildLabelCountPipeline(RelationshipEdgeBsonFields.ToId, pageIds, continuity), cancellationToken: ct).ToListAsync(ct);
        await Task.WhenAll(outTask, inTask);

        // One row per (entity, label, other entity); an inbound edge reads under its reverse label,
        // so a relationship stored from both ends (master_of + apprentice_of) counts once (#58).
        static (int, string, int) Row(BsonDocument d, bool inbound)
        {
            var key = d[MongoFields.Id].AsBsonDocument;
            var label = key["label"].AsString;
            return (key["id"].ToInt32(), inbound ? ReverseOf(label) : label, key["other"].ToInt32());
        }

        return RelationshipDedup.CountLabels(outTask.Result.Select(d => Row(d, inbound: false)).Concat(inTask.Result.Select(d => Row(d, inbound: true))));
    }

    static string OtherEnd(string idField) => idField == RelationshipEdgeBsonFields.FromId ? RelationshipEdgeBsonFields.ToId : RelationshipEdgeBsonFields.FromId;

    internal static BsonDocument[] BuildLabelCountPipeline(string idField, IEnumerable<int> pageIds, Continuity? continuity)
    {
        var match = new BsonDocument(idField, new BsonDocument("$in", new BsonArray(pageIds)));
        ApplyContinuity(match, continuity);
        return
        [
            new BsonDocument("$match", match),
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    {
                        MongoFields.Id,
                        new BsonDocument
                        {
                            { "id", "$" + idField },
                            { "label", "$" + RelationshipEdgeBsonFields.Label },
                            { "other", "$" + OtherEnd(idField) },
                        }
                    },
                }
            ),
        ];
    }

    /// <summary>
    /// The one place a continuity value becomes a MongoDB clause for the agent queries in this
    /// file. <paramref name="includeUnclassified"/> widens Canon/Legends to also admit
    /// <c>Unknown</c> (out-of-universe media) — never the opposite continuity.
    /// </summary>
    internal static void ApplyContinuity(BsonDocument match, Continuity? continuity, bool includeUnclassified = false)
    {
        if (continuity is not (Continuity.Canon or Continuity.Legends))
            return;
        match[GraphNodeBsonFields.Continuity] = includeUnclassified
            ? new BsonDocument("$in", new BsonArray { continuity.Value.ToString(), Continuity.Unknown.ToString() })
            : continuity.Value.ToString();
    }

    // ── Time-window lookup ───────────────────────────────────────────────

    /// <summary>Temporal dimensions that describe a point in time rather than a span that can still be running.</summary>
    static bool IsPointDimension(string dimension) => dimension.Equals("publication", StringComparison.OrdinalIgnoreCase) || dimension.Equals("conflict", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Filter for "entities active in [rangeStart, rangeEnd]".
    /// <list type="bullet">
    ///   <item>No dimension: the node's start/end envelope overlaps the window.</item>
    ///   <item>Dimension (lifespan, conflict, institutional, construction, creation, publication, usage):
    ///   the node has a facet of that dimension AND either a facet year falls in the window or
    ///   its envelope overlaps it. Span dimensions also admit a start with no recorded end.</item>
    /// </list>
    /// </summary>
    internal static BsonDocument BuildTimeWindowFilter(string? type, int rangeStart, int rangeEnd, string? dimension, Continuity? continuity, Realm? realm, bool includeUnclassified = false)
    {
        var filter = EntityResolver.ScopeFilter(type, null, realm);
        ApplyContinuity(filter, continuity, includeUnclassified);

        var startsBeforeEnd = new BsonDocument("$lte", rangeEnd);
        var endsAfterStart = new BsonDocument("$gte", rangeStart);

        if (string.IsNullOrWhiteSpace(dimension))
        {
            filter[GraphNodeBsonFields.StartYear] = startsBeforeEnd;
            filter["$or"] = new BsonArray { new BsonDocument(GraphNodeBsonFields.EndYear, BsonNull.Value), new BsonDocument(GraphNodeBsonFields.EndYear, endsAfterStart) };
            return filter;
        }

        var semantic = new BsonRegularExpression($@"^{Regex.Escape(MongoSafe.Sanitize(dimension))}(\.|$)", "i");
        var hasDimension = new BsonDocument(GraphNodeBsonFields.TemporalFacets, new BsonDocument("$elemMatch", new BsonDocument(TemporalFacetBsonFields.Semantic, semantic)));
        var facetInWindow = new BsonDocument(
            GraphNodeBsonFields.TemporalFacets,
            new BsonDocument(
                "$elemMatch",
                new BsonDocument
                {
                    { TemporalFacetBsonFields.Semantic, semantic },
                    {
                        TemporalFacetBsonFields.Year,
                        new BsonDocument { { "$gte", rangeStart }, { "$lte", rangeEnd } }
                    },
                }
            )
        );
        var boundedOverlap = new BsonDocument { { GraphNodeBsonFields.StartYear, startsBeforeEnd }, { GraphNodeBsonFields.EndYear, endsAfterStart } };
        var alternatives = new BsonArray { facetInWindow, new BsonDocument("$and", new BsonArray { hasDimension, boundedOverlap }) };

        if (!IsPointDimension(dimension))
        {
            var openStart = new BsonDocument("$lte", rangeEnd);
            if (dimension.Equals("lifespan", StringComparison.OrdinalIgnoreCase))
                openStart["$gte"] = rangeStart - OpenEndedLifespanYears;
            alternatives.Add(
                new BsonDocument(
                    "$and",
                    new BsonArray
                    {
                        hasDimension,
                        new BsonDocument { { GraphNodeBsonFields.StartYear, openStart }, { GraphNodeBsonFields.EndYear, BsonNull.Value } },
                    }
                )
            );
        }

        filter["$or"] = alternatives;
        return filter;
    }

    /// <summary>
    /// Entities active in a year window, most-connected first. Returns the page of results and
    /// the total number of matches. Ranking uses edge degree over (at most) the first
    /// <paramref name="sample"/> matches, so for very large result sets the order is a
    /// popularity ranking of a sample, not of the whole set.
    /// </summary>
    public virtual async Task<(List<EntityCandidate> Entities, long Total)> FindEntitiesByTimeAsync(
        string? type,
        int rangeStart,
        int rangeEnd,
        string? dimension,
        Continuity? continuity,
        Realm? realm,
        int limit,
        bool includeUnclassified = false,
        int sample = 400,
        CancellationToken ct = default
    )
    {
        var filter = BuildTimeWindowFilter(type, Math.Min(rangeStart, rangeEnd), Math.Max(rangeStart, rangeEnd), dimension, continuity, realm, includeUnclassified);
        var docsTask = NodesRaw.Find(filter).Project(EntityResolver.CandidateProjection()).Limit(sample).ToListAsync(ct);
        var totalTask = NodesRaw.CountDocumentsAsync(filter, cancellationToken: ct);
        await Task.WhenAll(docsTask, totalTask);

        var candidates = docsTask.Result.Select(EntityResolver.ToCandidate).ToList();
        if (candidates.Count <= 1)
            return (candidates, totalTask.Result);

        var degrees = await GetDegreesAsync(candidates.Select(c => c.PageId).ToList(), ct);
        var ordered = candidates.OrderByDescending(c => degrees.GetValueOrDefault(c.PageId)).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Take(Math.Clamp(limit, 1, 50)).ToList();
        return (ordered, totalTask.Result);
    }

    /// <summary>Temporal facet semantics present on a type (or on everything), most common first.</summary>
    public virtual async Task<List<(string semantic, int count)>> GetTemporalSemanticsAsync(string? type, Continuity? continuity, CancellationToken ct = default)
    {
        var docs = await NodesRaw.Aggregate<BsonDocument>(BuildTemporalSemanticsPipeline(type, continuity), cancellationToken: ct).ToListAsync(ct);
        return docs.Where(d => d[MongoFields.Id].IsString).Select(d => (d[MongoFields.Id].AsString, d["n"].ToInt32())).ToList();
    }

    internal static BsonDocument[] BuildTemporalSemanticsPipeline(string? type, Continuity? continuity)
    {
        var match = new BsonDocument(GraphNodeBsonFields.TemporalFacets + ".0", new BsonDocument("$exists", true));
        if (!string.IsNullOrWhiteSpace(type))
            match[GraphNodeBsonFields.Type] = type;
        ApplyContinuity(match, continuity);
        return
        [
            new BsonDocument("$match", match),
            new BsonDocument("$unwind", "$" + GraphNodeBsonFields.TemporalFacets),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + GraphNodeBsonFields.TemporalFacetSemantic }, { "n", new BsonDocument("$sum", 1) } }),
            new BsonDocument("$sort", new BsonDocument("n", -1)),
        ];
    }

    // ── Relationship aggregation ─────────────────────────────────────────

    /// <summary>Which end of an edge the counted entities sit on.</summary>
    public enum EdgeSide
    {
        From,
        To,
    }

    /// <summary>
    /// Match clause for "edges with one of <paramref name="labels"/> whose
    /// <paramref name="side"/> end is the counted entity set" — a type, an explicit id list, or both.
    /// </summary>
    internal static BsonDocument BuildEdgeMatch(IEnumerable<string> labels, EdgeSide side, string? entityType, IEnumerable<int>? entityIds, string? otherType, Continuity? continuity)
    {
        var (typeField, idField, otherTypeField) =
            side == EdgeSide.From
                ? (RelationshipEdgeBsonFields.FromType, RelationshipEdgeBsonFields.FromId, RelationshipEdgeBsonFields.ToType)
                : (RelationshipEdgeBsonFields.ToType, RelationshipEdgeBsonFields.ToId, RelationshipEdgeBsonFields.FromType);

        var labelList = labels.ToList();
        var match = new BsonDocument(RelationshipEdgeBsonFields.Label, labelList.Count == 1 ? labelList[0] : new BsonDocument("$in", new BsonArray(labelList)));
        if (entityIds is not null)
            match[idField] = new BsonDocument("$in", new BsonArray(entityIds));
        if (!string.IsNullOrWhiteSpace(entityType))
            match[typeField] = entityType;
        if (!string.IsNullOrWhiteSpace(otherType))
            match[otherTypeField] = otherType;
        ApplyContinuity(match, continuity);
        return match;
    }

    /// <summary>Group matched edges by the entity at the OTHER end from <paramref name="countedSide"/>.</summary>
    internal static BsonDocument[] BuildGroupByOtherEndPipeline(BsonDocument match, EdgeSide countedSide, int limit)
    {
        var (nameField, idField, typeField) =
            countedSide == EdgeSide.From
                ? (RelationshipEdgeBsonFields.ToName, RelationshipEdgeBsonFields.ToId, RelationshipEdgeBsonFields.ToType)
                : (RelationshipEdgeBsonFields.FromName, RelationshipEdgeBsonFields.FromId, RelationshipEdgeBsonFields.FromType);
        return
        [
            new BsonDocument("$match", match),
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    {
                        MongoFields.Id,
                        new BsonDocument { { "name", "$" + nameField }, { "id", "$" + idField } }
                    },
                    { "type", new BsonDocument("$first", "$" + typeField) },
                    { "count", new BsonDocument("$sum", 1) },
                }
            ),
            new BsonDocument("$sort", new BsonDocument { { "count", -1 }, { MongoFields.Id + ".name", 1 } }),
            new BsonDocument("$limit", Math.Clamp(limit, 1, 50)),
        ];
    }

    /// <summary>One bucket of a relationship aggregation: the linked entity and how many counted entities point at it.</summary>
    public sealed record LinkedCount(string Name, int PageId, string Type, int Count);

    /// <summary>A Character belonging to a Family node, with the number of kinship edges it has (its centrality in the family).</summary>
    public sealed record FamilyMember(int PageId, string Name, Continuity Continuity, int KinshipLinks);

    /// <summary>What a relationship aggregation actually ran, so the tool can report it.</summary>
    public sealed record RelationshipCountResult(List<LinkedCount> Rows, string Label, EdgeSide CountedSide);

    /// <summary>
    /// Count entities (a whole type, or an explicit id set) grouped by the entity they link to
    /// via <paramref name="label"/>. The stored edge direction is discovered, not assumed: the
    /// label is tried with the counted entities as the edge source, then — under any of its
    /// spellings (<see cref="LabelVariants"/>) — as the edge target. The first non-empty shape wins.
    /// </summary>
    public virtual async Task<RelationshipCountResult> CountByRelationshipAsync(
        string? entityType,
        IReadOnlyCollection<int>? entityIds,
        string label,
        string? otherType,
        Continuity? continuity,
        int limit,
        CancellationToken ct = default
    )
    {
        label = MongoSafe.Sanitize(label).Trim();
        var attempts = new List<(string[] Labels, EdgeSide Side)> { ([label], EdgeSide.From) };
        var variants = LabelVariants(label);
        attempts.Add((variants.Where(v => !v.Equals(label, StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty(label).ToArray(), EdgeSide.To));
        if (variants.Count > 1)
            attempts.Add(([label], EdgeSide.To));

        foreach (var (labels, side) in attempts)
        {
            var match = BuildEdgeMatch(labels, side, entityType, entityIds, otherType, continuity);
            var docs = await EdgesRaw.Aggregate<BsonDocument>(BuildGroupByOtherEndPipeline(match, side, limit), cancellationToken: ct).ToListAsync(ct);
            if (docs.Count == 0)
                continue;
            var rows = docs.Select(d => new LinkedCount(
                    Name: d[MongoFields.Id]["name"].IsString ? d[MongoFields.Id]["name"].AsString : "",
                    PageId: d[MongoFields.Id]["id"].ToInt32(),
                    Type: d.GetValue("type", "").IsString ? d["type"].AsString : "",
                    Count: d["count"].ToInt32()
                ))
                .ToList();
            return new RelationshipCountResult(rows, labels[0], side);
        }

        return new RelationshipCountResult([], label, EdgeSide.From);
    }

    /// <summary>
    /// Ids of the entities linked to <paramref name="rootId"/> by <paramref name="label"/> in
    /// either stored direction and under any spelling of the label ("member_of" from the
    /// members, or "has_member" from the organisation).
    /// </summary>
    public virtual async Task<List<int>> GetLinkedEntityIdsAsync(int rootId, string label, string? linkedType, Continuity? continuity, int max = 5000, CancellationToken ct = default)
    {
        var variants = LabelVariants(MongoSafe.Sanitize(label).Trim());
        var inbound = BuildEdgeMatch(variants, EdgeSide.To, null, [rootId], linkedType, continuity);
        var outbound = BuildEdgeMatch(variants, EdgeSide.From, null, [rootId], linkedType, continuity);

        var projectFrom = new BsonDocument { { MongoFields.Id, 0 }, { RelationshipEdgeBsonFields.FromId, 1 } };
        var projectTo = new BsonDocument { { MongoFields.Id, 0 }, { RelationshipEdgeBsonFields.ToId, 1 } };
        var inTask = EdgesRaw.Find(inbound).Project(projectFrom).Limit(max).ToListAsync(ct);
        var outTask = EdgesRaw.Find(outbound).Project(projectTo).Limit(max).ToListAsync(ct);
        await Task.WhenAll(inTask, outTask);

        return inTask.Result.Select(d => d[RelationshipEdgeBsonFields.FromId].ToInt32()).Concat(outTask.Result.Select(d => d[RelationshipEdgeBsonFields.ToId].ToInt32())).Distinct().ToList();
    }

    /// <summary>Property-value distribution over an explicit set of nodes, with contributing sources per bucket.</summary>
    public virtual async Task<List<(string value, int count, List<NodeRefDto> sources)>> CountPropertyForNodesAsync(
        IReadOnlyCollection<int> pageIds,
        string property,
        string? entityType,
        int limit,
        int maxSources,
        CancellationToken ct = default
    )
    {
        if (pageIds.Count == 0)
            return [];
        var docs = await NodesRaw.Aggregate<BsonDocument>(BuildPropertyCountPipeline(entityType, pageIds, property, null, limit, maxSources), cancellationToken: ct).ToListAsync(ct);
        return docs.Where(d => d[MongoFields.Id].IsString).Select(d => (value: d[MongoFields.Id].AsString, count: d["count"].ToInt32(), sources: ReadSources(d))).ToList();
    }

    /// <summary>
    /// Pipeline for "nodes grouped by a property value". <paramref name="property"/> must
    /// already be validated with <see cref="IsSafePropertyName"/> — it becomes a field path.
    /// </summary>
    internal static BsonDocument[] BuildPropertyCountPipeline(string? entityType, IEnumerable<int>? pageIds, string property, Continuity? continuity, int limit, int maxSources)
    {
        var match = new BsonDocument();
        if (pageIds is not null)
            match[MongoFields.Id] = new BsonDocument("$in", new BsonArray(pageIds));
        if (!string.IsNullOrWhiteSpace(entityType))
            match[GraphNodeBsonFields.Type] = entityType;
        ApplyContinuity(match, continuity);

        var path = $"${GraphNodeBsonFields.Properties}.{property}";
        var pipeline = new List<BsonDocument>
        {
            new("$match", match),
            new("$unwind", path),
            new(
                "$group",
                new BsonDocument
                {
                    { MongoFields.Id, path },
                    { "count", new BsonDocument("$sum", 1) },
                    {
                        "sources",
                        new BsonDocument(
                            "$push",
                            new BsonDocument
                            {
                                { "pageId", "$" + MongoFields.Id },
                                { "title", "$" + GraphNodeBsonFields.Name },
                                { "wikiUrl", "$" + GraphNodeBsonFields.WikiUrl },
                            }
                        )
                    },
                }
            ),
            new("$sort", new BsonDocument { { "count", -1 }, { MongoFields.Id, 1 } }),
            new("$limit", Math.Clamp(limit, 1, 50)),
            new("$project", new BsonDocument { { "count", 1 }, { "sources", new BsonDocument("$slice", new BsonArray { "$sources", Math.Clamp(maxSources, 1, 25) }) } }),
        };
        return [.. pipeline];
    }

    /// <summary>
    /// A model-supplied property name is interpolated into a field path, so it may not contain
    /// a path separator, an operator prefix or control characters.
    /// </summary>
    public static bool IsSafePropertyName(string? property) =>
        !string.IsNullOrWhiteSpace(property)
        && property.Length <= 80
        && !property.Contains('.')
        && !property.Contains('$')
        && !property.Any(char.IsControl)
        && MongoSafe.Sanitize(property) == property;

    /// <summary>Labels of edges that END at nodes of a type (the inbound counterpart of <see cref="GetEdgeLabelsForSourceTypeAsync"/>).</summary>
    public virtual async Task<List<(string label, int count)>> GetEdgeLabelsForTargetTypeAsync(string targetType, Continuity? continuity, CancellationToken ct = default)
    {
        var match = new BsonDocument(RelationshipEdgeBsonFields.ToType, targetType);
        ApplyContinuity(match, continuity);
        var pipeline = new[]
        {
            new BsonDocument("$match", match),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + RelationshipEdgeBsonFields.Label }, { "count", new BsonDocument("$sum", 1) } }),
            new BsonDocument("$sort", new BsonDocument("count", -1)),
        };
        var docs = await EdgesRaw.Aggregate<BsonDocument>(pipeline, cancellationToken: ct).ToListAsync(ct);
        return docs.Select(d => (label: d[MongoFields.Id].AsString, count: d["count"].ToInt32())).ToList();
    }

    /// <summary>
    /// For each requested label: how many edges carry it and the type pairs it actually
    /// connects, read from <c>kg.edges</c> (the <c>kg.labels</c> registry only records the
    /// first pair it saw, which made label validation unreliable).
    /// </summary>
    public virtual async Task<List<(string label, string fromType, string toType, int count)>> GetLabelTypePairsAsync(
        IReadOnlyCollection<string> labels,
        Continuity? continuity,
        int perLabel = 6,
        CancellationToken ct = default
    )
    {
        if (labels.Count == 0)
            return [];
        var match = new BsonDocument(RelationshipEdgeBsonFields.Label, new BsonDocument("$in", new BsonArray(labels)));
        ApplyContinuity(match, continuity);
        var pipeline = new[]
        {
            new BsonDocument("$match", match),
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    {
                        MongoFields.Id,
                        new BsonDocument
                        {
                            { "label", "$" + RelationshipEdgeBsonFields.Label },
                            { "from", "$" + RelationshipEdgeBsonFields.FromType },
                            { "to", "$" + RelationshipEdgeBsonFields.ToType },
                        }
                    },
                    { "count", new BsonDocument("$sum", 1) },
                }
            ),
            new BsonDocument("$sort", new BsonDocument("count", -1)),
        };
        var docs = await EdgesRaw.Aggregate<BsonDocument>(pipeline, cancellationToken: ct).ToListAsync(ct);
        return docs.Select(d =>
            {
                var key = d[MongoFields.Id].AsBsonDocument;
                return (label: key["label"].AsString, fromType: key["from"].AsString, toType: key["to"].AsString, count: d["count"].ToInt32());
            })
            .GroupBy(x => x.label, StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.Take(perLabel))
            .ToList();
    }

    /// <summary>Nodes by id through the enriched view, so active Holocron enrichments ride along.</summary>
    public virtual async Task<List<GraphNode>> GetEnrichedNodesAsync(IReadOnlyCollection<int> pageIds, CancellationToken ct = default)
    {
        if (pageIds.Count == 0)
            return [];
        return await _nodesEnriched.Find(Builders<GraphNode>.Filter.In(n => n.PageId, pageIds)).ToListAsync(ct);
    }

    /// <summary>
    /// Rank entities by how many edges touch them — both directions, so a hub that is mostly a
    /// target (the Jedi Order: 62 outgoing, 5,800 inbound) ranks where it should. Optional
    /// type and label (any spelling) narrow the edges counted.
    /// </summary>
    public virtual async Task<List<(string name, int id, string type, int degree)>> RankEntitiesByEdgesAsync(
        string? entityType,
        string? label,
        Continuity? continuity,
        int limit,
        CancellationToken ct = default
    )
    {
        limit = Math.Clamp(limit, 1, 50);
        var labels = string.IsNullOrWhiteSpace(label) ? null : LabelVariants(MongoSafe.Sanitize(label).Trim());
        var outTask = EdgesRaw.Aggregate<BsonDocument>(BuildRankPipeline(EdgeSide.From, entityType, labels, continuity), cancellationToken: ct).ToListAsync(ct);
        var inTask = EdgesRaw.Aggregate<BsonDocument>(BuildRankPipeline(EdgeSide.To, entityType, labels, continuity), cancellationToken: ct).ToListAsync(ct);
        await Task.WhenAll(outTask, inTask);

        var totals = new Dictionary<int, (string name, string type, int degree)>();
        foreach (var d in outTask.Result.Concat(inTask.Result))
        {
            var key = d[MongoFields.Id].AsBsonDocument;
            var id = key["id"].ToInt32();
            var name = key["name"].IsString ? key["name"].AsString : "";
            var type = d.GetValue("type", "").IsString ? d["type"].AsString : "";
            totals[id] = totals.TryGetValue(id, out var current) ? (current.name, current.type, current.degree + d["degree"].ToInt32()) : (name, type, d["degree"].ToInt32());
        }

        return totals
            .OrderByDescending(kv => kv.Value.degree)
            .ThenBy(kv => kv.Value.name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(kv => (kv.Value.name, kv.Key, kv.Value.type, kv.Value.degree))
            .ToList();
    }

    /// <summary>Per-entity edge counts on one side of the edge; capped so the merge of both sides stays small.</summary>
    internal static BsonDocument[] BuildRankPipeline(EdgeSide side, string? entityType, IEnumerable<string>? labels, Continuity? continuity, int cap = 500)
    {
        var (typeField, idField, nameField) =
            side == EdgeSide.From
                ? (RelationshipEdgeBsonFields.FromType, RelationshipEdgeBsonFields.FromId, RelationshipEdgeBsonFields.FromName)
                : (RelationshipEdgeBsonFields.ToType, RelationshipEdgeBsonFields.ToId, RelationshipEdgeBsonFields.ToName);

        var match = new BsonDocument();
        if (!string.IsNullOrWhiteSpace(entityType))
            match[typeField] = entityType;
        if (labels is not null)
            match[RelationshipEdgeBsonFields.Label] = new BsonDocument("$in", new BsonArray(labels));
        ApplyContinuity(match, continuity);

        return
        [
            new BsonDocument("$match", match),
            new BsonDocument(
                "$group",
                new BsonDocument
                {
                    {
                        MongoFields.Id,
                        new BsonDocument { { "name", "$" + nameField }, { "id", "$" + idField } }
                    },
                    { "type", new BsonDocument("$first", "$" + typeField) },
                    { "degree", new BsonDocument("$sum", 1) },
                }
            ),
            new BsonDocument("$sort", new BsonDocument("degree", -1)),
            new BsonDocument("$limit", cap),
        ];
    }
}
