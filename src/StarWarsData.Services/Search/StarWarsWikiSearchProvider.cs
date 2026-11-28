using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services;

// AGUI package's SerializeResultContent emits bare string results raw/unquoted;
// the client-side DeserializeResultIfAvailable then does JsonSerializer.Deserialize<JsonElement>
// on that raw content with no try/catch, crashing on any non-JSON string.
// Returning a record forces serialization through the object arm (valid JSON).
public sealed record WikiSearchResult(string Markdown);

/// <summary>
/// Agent Framework context provider that exposes an on-demand wiki search tool.
/// Uses MongoDB regex text search against the Pages collection.
/// When <c>TextSearchProvider</c> ships in a future Microsoft.Agents.AI release,
/// this class can be replaced by it with a <c>searchAsync</c> delegate.
/// </summary>
public sealed class StarWarsWikiSearchProvider : MessageAIContextProvider
{
    private readonly IMongoCollection<BsonDocument> _pages;
    private readonly ILogger? _logger;
    private readonly AITool[] _tools;

    public StarWarsWikiSearchProvider(IMongoCollection<BsonDocument> pagesCollection, ILoggerFactory? loggerFactory = null)
    {
        _pages = pagesCollection;
        _logger = loggerFactory?.CreateLogger<StarWarsWikiSearchProvider>();

        _tools =
        [
            AIFunctionFactory.Create(
                (string query, CancellationToken ct) => SearchAsync(query, null, ct),
                ToolNames.Wiki.KeywordSearch,
                StarWarsData.Services.AI.AgentToolCatalog.KeywordSearchDescription
            ),
        ];
    }

    protected override ValueTask<IEnumerable<ChatMessage>> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        // OnDemand mode: return no extra messages, just expose the tool
        return new(Enumerable.Empty<ChatMessage>());
    }

    protected override ValueTask<AIContext> ProvideAIContextAsync(AIContextProvider.InvokingContext context, CancellationToken cancellationToken = default)
    {
        return new(new AIContext { Tools = _tools });
    }

    public Task<WikiSearchResult> SearchAsync(string query, CancellationToken ct) => SearchAsync(query, null, ct);

    /// <summary>
    /// $text filter over title + content, restricted to one continuity when a filter is active
    /// (spec 046 FR-3: the keyword tool honours the site filter like every other agent tool).
    /// </summary>
    internal static BsonDocument BuildTextFilter(string query, Continuity? continuity) => WithContinuity(new BsonDocument("$text", new BsonDocument("$search", MongoSafe.Sanitize(query))), continuity);

    /// <summary>Title regex fallback for phrases the text index tokenises differently.</summary>
    internal static BsonDocument BuildTitleFilter(string query, Continuity? continuity) => WithContinuity(new BsonDocument(PageBsonFields.Title, MongoSafe.Regex(query, escape: true)), continuity);

    static BsonDocument WithContinuity(BsonDocument filter, Continuity? continuity)
    {
        if (continuity is Continuity.Canon or Continuity.Legends)
            filter[PageBsonFields.Continuity] = continuity.Value.ToString();
        return filter;
    }

    public async Task<WikiSearchResult> SearchAsync(string query, Continuity? continuity, CancellationToken ct)
    {
        _logger?.LogInformation("Wiki search: {Query} (continuity {Continuity})", query, continuity?.ToString() ?? "all");

        var projection = Builders<BsonDocument>.Projection.Include(PageBsonFields.Title).Include(PageBsonFields.WikiUrl).Include("content").Include("infobox.Template").Include("infobox.Data");

        // Use $text search (searches title + content via text index, ranked by relevance)
        var textProjection = projection.MetaTextScore("score");
        var docs = await _pages.Find(BuildTextFilter(query, continuity)).Project(textProjection).Sort(Builders<BsonDocument>.Sort.MetaTextScore("score")).Limit(5).ToListAsync(ct);

        // Fallback to regex on title if text search returns nothing
        // (handles exact phrase matches the text index may tokenize differently)
        if (docs.Count == 0)
        {
            _logger?.LogInformation("Text search returned no results, falling back to regex for: {Query}", query);
            docs = await _pages.Find(BuildTitleFilter(query, continuity)).Project(projection).Limit(5).ToListAsync(ct);
        }

        if (docs.Count == 0)
        {
            _logger?.LogInformation("Wiki search returned no results for: {Query}", query);
            return new WikiSearchResult(continuity is null ? "No wiki pages found for that query." : $"No {continuity} wiki pages found for that query.");
        }

        var sb = new StringBuilder();
        sb.AppendLine("## Star Wars Wiki Context");
        sb.AppendLine("Use this information when answering. Cite the source page when relevant.");
        sb.AppendLine();

        foreach (var doc in docs)
        {
            var title = doc.GetValue(PageBsonFields.Title, "").AsString;
            var wikiUrl = doc.GetValue(PageBsonFields.WikiUrl, "").AsString;
            var content = doc.Contains("content") ? doc["content"].AsString : "";

            sb.AppendLine($"### {title}");
            if (!string.IsNullOrEmpty(wikiUrl))
                sb.AppendLine($"Source: {wikiUrl}");

            // Include infobox summary if present
            if (doc.Contains(PageBsonFields.Infobox) && doc[PageBsonFields.Infobox].IsBsonDocument)
            {
                var infobox = doc[PageBsonFields.Infobox].AsBsonDocument;
                if (infobox.Contains(InfoboxBsonFields.Data) && infobox[InfoboxBsonFields.Data].IsBsonArray)
                {
                    var data = infobox[InfoboxBsonFields.Data].AsBsonArray;
                    var props = new List<string>();
                    foreach (var item in data.Take(10))
                    {
                        if (!item.IsBsonDocument)
                            continue;
                        var label = item.AsBsonDocument.GetValue(InfoboxBsonFields.Label, "").AsString;
                        var values =
                            item.AsBsonDocument.Contains(InfoboxBsonFields.Values) && item[InfoboxBsonFields.Values].IsBsonArray
                                ? string.Join(", ", item[InfoboxBsonFields.Values].AsBsonArray.Select(v => v.AsString))
                                : "";
                        var links =
                            item.AsBsonDocument.Contains(InfoboxBsonFields.Links) && item[InfoboxBsonFields.Links].IsBsonArray
                                ? string.Join(
                                    ", ",
                                    item[InfoboxBsonFields.Links].AsBsonArray.Where(l => l.IsBsonDocument).Select(l => l.AsBsonDocument.GetValue(InfoboxBsonFields.Content, "").AsString)
                                )
                                : "";
                        var value =
                            !string.IsNullOrEmpty(values) ? values
                            : !string.IsNullOrEmpty(links) ? links
                            : "";
                        if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(value))
                            props.Add($"- {label}: {value}");
                    }
                    if (props.Count > 0)
                    {
                        sb.AppendLine("**Key facts:**");
                        foreach (var p in props)
                            sb.AppendLine(p);
                    }
                }
            }

            // Include article excerpt (first ~500 chars)
            if (!string.IsNullOrEmpty(content))
            {
                var excerpt = content.Length > 500 ? content[..500] + "…" : content;
                sb.AppendLine();
                sb.AppendLine(excerpt);
            }

            sb.AppendLine();
        }

        _logger?.LogInformation("Wiki search returned {Count} results for: {Query}", docs.Count, query);
        return new WikiSearchResult(sb.ToString());
    }
}
