using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services.KnowledgeGraph.Definitions;

namespace StarWarsData.Services.KnowledgeGraph.Ontology;

/// <summary>One <c>kg.nodes</c> group: how many nodes of a type exist per continuity and realm.</summary>
public sealed record OntologyTypeRow(string Type, string? Continuity, string? Realm, long Nodes);

/// <summary>One <c>kg.edges</c> group: label × source type × target type, with counts.</summary>
public sealed record OntologyTripleRow(string Label, string? ReverseLabel, string FromType, string? ToType, long Edges, long CanonEdges, long DatedEdges);

/// <summary>
/// Builds <see cref="KgOntology"/> (spec 048). <see cref="Build"/> is pure — rows in, ontology
/// out — so it is unit-tested without a database; <see cref="BuildFromDatabaseAsync"/> runs the
/// two aggregations over <c>kg.nodes</c> / <c>kg.edges</c> (about 2 s on the dev graph).
/// </summary>
public static class KgOntologyBuilder
{
    /// <summary>Share of a relation's edges its listed domain / range must cover.</summary>
    const double Coverage = 0.95;
    const int MaxTypesPerSide = 8;

    /// <summary>Declared-range violations smaller than this are noise, not an issue worth listing.</summary>
    const long MinIssueEdges = 25;

    public static KgOntology Build(IReadOnlyCollection<OntologyTypeRow> types, IReadOnlyCollection<OntologyTripleRow> triples, DateTime builtAt)
    {
        var issues = new List<OntologyIssue>();
        var classes = BuildClasses(types, issues);
        var parentOf = classes.ToDictionary(c => c.Name, c => c.Parent, StringComparer.OrdinalIgnoreCase);
        var transitive = HierarchyRegistry.Lineages.Select(l => l.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declared = FieldSemantics.Relationships.Values.GroupBy(d => d.Label, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var declaredRanges = FieldSemantics
            .Relationships.Values.GroupBy(d => d.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(d => d.ExpectedTargetTypes).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        var relations = new List<OntologyRelation>();
        foreach (var group in triples.GroupBy(t => t.Label, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(t => t.Edges)))
        {
            var label = group.Key;
            var rows = group.ToList();
            var edges = rows.Sum(r => r.Edges);
            var unresolved = rows.Where(r => string.IsNullOrEmpty(r.ToType)).Sum(r => r.Edges);
            declared.TryGetValue(label, out var def);
            var inverse = !string.IsNullOrEmpty(def?.Reverse) ? def!.Reverse : rows.Select(r => r.ReverseLabel).FirstOrDefault(r => !string.IsNullOrEmpty(r));
            var domain = Cover(rows.GroupBy(r => r.FromType).Select(g => new OntologyTypeCount(g.Key, g.Sum(r => r.Edges))));
            var range = Cover(rows.Where(r => !string.IsNullOrEmpty(r.ToType)).GroupBy(r => r.ToType!).Select(g => new OntologyTypeCount(g.Key, g.Sum(r => r.Edges))));
            OntologyCuration.Synonyms.TryGetValue(label, out var synonyms);

            relations.Add(
                new OntologyRelation(
                    Label: label,
                    Inverse: string.IsNullOrEmpty(inverse) ? null : inverse,
                    Category: string.IsNullOrEmpty(def?.Category) ? null : def!.Category,
                    Description: string.IsNullOrEmpty(def?.Description) ? null : def!.Description,
                    Symmetric: !string.IsNullOrEmpty(inverse) && inverse.Equals(label, StringComparison.OrdinalIgnoreCase),
                    Transitive: transitive.Contains(label),
                    Declared: def is not null,
                    Edges: edges,
                    CanonEdges: rows.Sum(r => r.CanonEdges),
                    DatedShare: edges == 0 ? 0 : Math.Round((double)rows.Sum(r => r.DatedEdges) / edges, 3),
                    UnresolvedShare: edges == 0 ? 0 : Math.Round((double)unresolved / edges, 3),
                    Domain: domain,
                    Range: range,
                    DomainClasses: Generalise(domain, parentOf),
                    RangeClasses: Generalise(range, parentOf),
                    Synonyms: [.. synonyms.Forward ?? []],
                    InverseSynonyms: [.. synonyms.Inverse ?? []]
                )
            );

            // ── Data-quality findings (spec 048 question 2f) ──
            if (def is null && edges >= MinIssueEdges)
                issues.Add(
                    new OntologyIssue("undeclared-label", label, null, null, edges, "Stored as a label but not declared in FieldSemantics.Relationships: no inverse, category or expected range.")
                );
            if (edges >= MinIssueEdges && unresolved >= MinIssueEdges && (double)unresolved / edges >= 0.2)
                issues.Add(new OntologyIssue("unresolved-target", label, null, null, unresolved, $"{(double)unresolved / edges:P0} of the edges have no target type: the linked page is not a node."));
            if (declaredRanges.TryGetValue(label, out var expected) && expected.Count > 0)
            {
                var allowed = expected.SelectMany(t => Siblings(t, parentOf, classes)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var outside in rows.Where(r => !string.IsNullOrEmpty(r.ToType) && !allowed.Contains(r.ToType!)).GroupBy(r => r.ToType!))
                {
                    var n = outside.Sum(r => r.Edges);
                    if (n >= MinIssueEdges)
                        issues.Add(
                            new OntologyIssue(
                                "range-violation",
                                label,
                                string.Join(",", outside.Select(r => r.FromType).Distinct().Take(3)),
                                outside.Key,
                                n,
                                $"Declared range is {string.Join("/", expected)}; {outside.Key} is not under the same class."
                            )
                        );
                }
            }
        }

        return new KgOntology
        {
            Id = $"v{KgOntology.CurrentSchemaVersion}-{builtAt:yyyyMMddHHmmss}",
            BuiltAt = builtAt,
            Nodes = types.Sum(t => t.Nodes),
            Edges = triples.Sum(t => t.Edges),
            Classes = classes,
            Relations = relations,
            Issues = issues.OrderByDescending(i => i.Edges).ToList(),
        };
    }

    static List<OntologyClass> BuildClasses(IReadOnlyCollection<OntologyTypeRow> rows, List<OntologyIssue> issues)
    {
        var parentOfType = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cls, (_, members)) in OntologyCuration.AbstractClasses)
        foreach (var t in members)
            parentOfType[t] = cls;

        var classes = new List<OntologyClass> { new(OntologyCuration.Root, null, "abstract", "mixed", 0, 0, 0, []) };
        classes.AddRange(OntologyCuration.AbstractClasses.Select(kv => new OntologyClass(kv.Key, kv.Value.Parent, "abstract", "mixed", 0, 0, 0, [])));

        foreach (var g in rows.GroupBy(r => r.Type, StringComparer.Ordinal).OrderByDescending(g => g.Sum(r => r.Nodes)))
        {
            var total = g.Sum(r => r.Nodes);
            var real = g.Where(r => r.Realm == "Real").Sum(r => r.Nodes);
            var realm =
                real == 0 ? "in-universe"
                : real == total ? "real-world"
                : real > total / 2 ? "real-world"
                : "mixed";
            if (!parentOfType.TryGetValue(g.Key, out var parent))
            {
                parent = OntologyCuration.Root;
                issues.Add(new OntologyIssue("unclassified-type", g.Key, g.Key, null, total, "Node type has no abstract class in OntologyCuration.AbstractClasses."));
            }
            classes.Add(
                new OntologyClass(
                    g.Key,
                    parent,
                    "type",
                    realm,
                    total,
                    g.Where(r => r.Continuity == "Canon").Sum(r => r.Nodes),
                    g.Where(r => r.Continuity == "Legends").Sum(r => r.Nodes),
                    [.. InfoboxDefinitionRegistry.ForTemplate(g.Key).Properties.Order(StringComparer.OrdinalIgnoreCase)]
                )
            );
        }

        // Roll node counts up to the abstract classes.
        var byName = classes.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var totals = new Dictionary<string, (long n, long c, long l)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in classes.Where(c => c.Kind == "type"))
            for (var p = t.Parent; p is not null && byName.TryGetValue(p, out var pc); p = pc.Parent)
            {
                var cur = totals.GetValueOrDefault(p);
                totals[p] = (cur.n + t.Nodes, cur.c + t.Canon, cur.l + t.Legends);
            }
        return classes.Select(c => c.Kind == "abstract" && totals.TryGetValue(c.Name, out var x) ? c with { Nodes = x.n, Canon = x.c, Legends = x.l } : c).ToList();
    }

    /// <summary>The most-used types until <see cref="Coverage"/> of the edges is covered.</summary>
    static List<OntologyTypeCount> Cover(IEnumerable<OntologyTypeCount> counts)
    {
        var ordered = counts.OrderByDescending(c => c.Edges).ToList();
        var total = ordered.Sum(c => c.Edges);
        var result = new List<OntologyTypeCount>();
        long running = 0;
        foreach (var c in ordered)
        {
            result.Add(c);
            running += c.Edges;
            if (running >= Coverage * total || result.Count == MaxTypesPerSide)
                break;
        }
        return result;
    }

    /// <summary>The abstract classes of the listed types, most edges first.</summary>
    static List<string> Generalise(List<OntologyTypeCount> types, Dictionary<string, string?> parentOf) =>
        types.GroupBy(t => parentOf.GetValueOrDefault(t.Type) ?? OntologyCuration.Root).OrderByDescending(g => g.Sum(t => t.Edges)).Select(g => g.Key).ToList();

    /// <summary>
    /// A declared expected type and every type under the same abstract class: FieldSemantics says
    /// <c>in_region → Location</c>, and a Region is a Place like a Location is.
    /// </summary>
    static IEnumerable<string> Siblings(string declaredType, Dictionary<string, string?> parentOf, List<OntologyClass> classes)
    {
        yield return declaredType;
        // A declared type with no nodes in this build is still placed by the curation.
        var parent = parentOf.GetValueOrDefault(declaredType) ?? OntologyCuration.AbstractClasses.FirstOrDefault(kv => kv.Value.Types.Contains(declaredType, StringComparer.OrdinalIgnoreCase)).Key;
        if (parent is null || parent == OntologyCuration.Root)
            yield break;
        // The parent's whole subtree (Place includes AstronomicalPlace's types).
        var under = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { parent };
        bool changed;
        do
        {
            changed = false;
            foreach (var c in classes)
                if (c.Parent is not null && under.Contains(c.Parent) && under.Add(c.Name))
                    changed = true;
        } while (changed);
        foreach (var t in under)
            yield return t;
    }

    // ── Database ─────────────────────────────────────────────────────────

    public static async Task<KgOntology> BuildFromDatabaseAsync(IMongoDatabase db, CancellationToken ct = default)
    {
        var nodes = db.GetCollection<BsonDocument>(Collections.KgNodes);
        var edges = db.GetCollection<BsonDocument>(Collections.KgEdges);
        var options = new AggregateOptions { AllowDiskUse = true };

        var typeTask = nodes
            .Aggregate<BsonDocument>(
                new BsonDocument[]
                {
                    new BsonDocument(
                        "$group",
                        new BsonDocument
                        {
                            {
                                "_id",
                                new BsonDocument
                                {
                                    { "t", "$type" },
                                    { "c", "$continuity" },
                                    { "r", "$realm" },
                                }
                            },
                            { "n", new BsonDocument("$sum", 1) },
                        }
                    ),
                },
                options,
                ct
            )
            .ToListAsync(ct);

        var tripleTask = edges
            .Aggregate<BsonDocument>(
                new BsonDocument[]
                {
                    new BsonDocument(
                        "$group",
                        new BsonDocument
                        {
                            {
                                "_id",
                                new BsonDocument
                                {
                                    { "l", "$label" },
                                    { "r", "$reverseLabel" },
                                    { "f", "$fromType" },
                                    { "t", "$toType" },
                                }
                            },
                            { "n", new BsonDocument("$sum", 1) },
                            { "canon", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$continuity", "Canon" }), 1, 0 })) },
                            {
                                "dated",
                                new BsonDocument(
                                    "$sum",
                                    new BsonDocument(
                                        "$cond",
                                        new BsonArray
                                        {
                                            new BsonDocument(
                                                "$or",
                                                new BsonArray
                                                {
                                                    new BsonDocument("$ne", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$fromYear", BsonNull.Value }), BsonNull.Value }),
                                                    new BsonDocument("$ne", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$toYear", BsonNull.Value }), BsonNull.Value }),
                                                }
                                            ),
                                            1,
                                            0,
                                        }
                                    )
                                )
                            },
                        }
                    ),
                },
                options,
                ct
            )
            .ToListAsync(ct);

        await Task.WhenAll(typeTask, tripleTask);

        static string? Str(BsonDocument d, string k) => d.TryGetValue(k, out var v) && v.IsString ? v.AsString : null;

        var types = typeTask
            .Result.Select(d =>
            {
                var id = d["_id"].AsBsonDocument;
                return new OntologyTypeRow(Str(id, "t") ?? "", Str(id, "c"), Str(id, "r"), d["n"].ToInt64());
            })
            .Where(r => r.Type.Length > 0)
            .ToList();
        var triples = tripleTask
            .Result.Select(d =>
            {
                var id = d["_id"].AsBsonDocument;
                return new OntologyTripleRow(Str(id, "l") ?? "", Str(id, "r"), Str(id, "f") ?? "", Str(id, "t"), d["n"].ToInt64(), d["canon"].ToInt64(), d["dated"].ToInt64());
            })
            .Where(r => r.Label.Length > 0 && r.FromType.Length > 0)
            .ToList();

        return Build(types, triples, DateTime.UtcNow);
    }
}
