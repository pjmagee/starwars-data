using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.KnowledgeGraph.Ontology;

/// <summary>
/// The Phase 5 step that generates <c>kg.ontology</c> (spec 048 phase 1, issue #62): builds the
/// ontology from the freshly written <c>kg.*</c>, attaches a few example edges to each issue and
/// stores the versioned document (newest 5 kept). The ontology is a by-product of the KG build:
/// a failure here is logged and never fails the build.
/// </summary>
public static class KgOntologyStore
{
    const int ExamplesPerIssue = 3;
    const int ExampleQueryConcurrency = 8;

    public static async Task<KgOntology?> TryBuildAndSaveAsync(IMongoDatabase db, ILogger logger, CancellationToken ct = default)
    {
        try
        {
            var started = DateTime.UtcNow;
            var ontology = await KgOntologyBuilder.BuildFromDatabaseAsync(db, ct);
            ontology.Issues = await AttachExamplesAsync(db, ontology.Issues, ct);
            await KgOntologyProvider.SaveAsync(db, ontology, ct: ct);
            logger.LogInformation(
                "InfoboxGraph: ontology {Id} stored in {Seconds:F1}s: {Classes} classes, {Relations} relations, {Issues} issues ({Range} range violations)",
                ontology.Id,
                (DateTime.UtcNow - started).TotalSeconds,
                ontology.Classes.Count,
                ontology.Relations.Count,
                ontology.Issues.Count,
                ontology.Issues.Count(i => i.Kind == "range-violation")
            );
            return ontology;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "InfoboxGraph: building kg.ontology failed; the KG build itself succeeded");
            return null;
        }
    }

    /// <summary>A few edges behind each issue, read from <c>kg.edges</c> (label-indexed).</summary>
    static async Task<List<OntologyIssue>> AttachExamplesAsync(IMongoDatabase db, List<OntologyIssue> issues, CancellationToken ct)
    {
        var edges = db.GetCollection<RelationshipEdge>(Collections.KgEdges);
        var f = Builders<RelationshipEdge>.Filter;
        var projection = Builders<RelationshipEdge>.Projection.Expression(e => new OntologyIssueExample(e.FromId, e.FromName, e.FromType, e.ToId, e.ToName, e.ToType));
        using var gate = new SemaphoreSlim(ExampleQueryConcurrency);

        var tasks = issues.Select(async issue =>
        {
            var filter = issue.Kind switch
            {
                "range-violation" => f.Eq(e => e.Label, issue.Label) & f.Eq(e => e.ToType, issue.ToType),
                "unresolved-target" => f.Eq(e => e.Label, issue.Label) & f.In(e => e.ToType, [null, ""]),
                "undeclared-label" => f.Eq(e => e.Label, issue.Label),
                _ => null,
            };
            if (filter is null)
                return issue;
            await gate.WaitAsync(ct);
            try
            {
                var examples = await edges.Find(filter).Project(projection).Limit(ExamplesPerIssue).ToListAsync(ct);
                return issue with { Examples = examples };
            }
            finally
            {
                gate.Release();
            }
        });
        return [.. await Task.WhenAll(tasks)];
    }
}
