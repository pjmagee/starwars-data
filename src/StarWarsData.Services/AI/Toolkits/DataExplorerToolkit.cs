using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;
using StarWarsData.Services.AI.RequestContext;
using StarWarsData.Services.KnowledgeGraph;

namespace StarWarsData.Services;

/// <summary>
/// FALLBACK tools over the raw <c>raw.pages</c> collection (Ask agent only): two tools,
/// <c>search_pages</c> and <c>get_page</c>, replacing the previous eleven (spec 046 FR-5,
/// ADR-013). They exist for the rare fact that lives in raw infobox text but was not
/// modelled into <c>kg.*</c>; the knowledge-graph toolkits are the front door (Principle VI).
///
/// Each page carries an embedded <c>infobox</c> whose <c>Template</c> identifies the type
/// (Character, Battle, Species …). <c>infoboxType</c> filters by that template — it is not a
/// collection name. Continuity defaults from the ambient site filter like every other toolkit.
/// </summary>
public class DataExplorerToolkit
{
    readonly IMongoClient _mongoClient;
    readonly IOptions<SettingsOptions> _settings;
    readonly IToolFilterContext _filter;

    /// <summary>Repeated in every result so the model (and any post-hook) knows this is not KG data.</summary>
    public const string SourceNote = "raw wiki infobox text — fallback, less canonical than the knowledge graph";

    const string InfoboxTypeParamDescription = "Infobox type of the pages, e.g. Character, Battle, Species.";

    public DataExplorerToolkit(IMongoClient mongoClient, IOptions<SettingsOptions> settings, IToolFilterContext? filterContext = null)
    {
        _mongoClient = mongoClient;
        _settings = settings;
        _filter = filterContext ?? FixedToolFilterContext.None;
    }

    IMongoCollection<BsonDocument> Pages => _mongoClient.GetDatabase(_settings.Value.DatabaseName).GetCollection<BsonDocument>(Collections.Pages);

    // ── Query execution seams (overridden by unit tests to capture the filters) ──

    protected virtual Task<List<BsonDocument>> FindPagesAsync(BsonDocument filter, BsonDocument projection, int limit) => Pages.Find(filter).Project(projection).Limit(limit).ToListAsync();

    protected virtual Task<List<BsonDocument>> AggregatePagesAsync(BsonDocument[] pipeline) => Pages.Aggregate<BsonDocument>(pipeline).ToListAsync();

    // ── Pure filter / pipeline builders ──────────────────────────────────

    static string EscapeRegex(string input) => Regex.Escape(MongoSafe.Sanitize(input));

    /// <summary>
    /// Equality on <c>infobox.Template</c> plus the continuity clause. This is the single place
    /// a continuity value reaches a <c>raw.pages</c> query.
    /// </summary>
    internal static BsonDocument BuildTypeFilter(string infoboxType, Continuity? continuity)
    {
        var filter = new BsonDocument(PageBsonFields.InfoboxTemplate, $"{Collections.TemplateUrlPrefix}{MongoSafe.Sanitize(infoboxType).Trim()}");
        if (continuity is Continuity.Canon or Continuity.Legends)
            filter[PageBsonFields.Continuity] = continuity.Value.ToString();
        return filter;
    }

    /// <summary>
    /// Pages of one infobox type matching every supplied criterion: title words, a field
    /// value, and/or a link to another page.
    /// </summary>
    internal static BsonDocument BuildSearchFilter(string infoboxType, string? name, string? label, string? value, string? linksTo, Continuity? continuity)
    {
        var filter = BuildTypeFilter(infoboxType, continuity);
        var clauses = new BsonArray();

        if (!string.IsNullOrWhiteSpace(name))
        {
            var words = EntityResolver.Words(EntityResolver.Fold(MongoSafe.Sanitize(name)));
            if (words.Length > 0)
                clauses.Add(
                    ElemMatch(
                        new BsonDocument { { InfoboxBsonFields.Label, InfoboxFieldLabels.Titles }, { InfoboxBsonFields.Values, new BsonRegularExpression(EntityResolver.AllWordsPattern(words), "i") } }
                    )
                );
        }

        if (!string.IsNullOrWhiteSpace(label))
        {
            var match = new BsonDocument(InfoboxBsonFields.Label, MongoSafe.Sanitize(label).Trim());
            if (!string.IsNullOrWhiteSpace(value))
                match[InfoboxBsonFields.Values] = new BsonRegularExpression(EscapeRegex(value.Trim()), "i");
            clauses.Add(ElemMatch(match));
        }

        if (!string.IsNullOrWhiteSpace(linksTo))
            clauses.Add(
                ElemMatch(
                    new BsonDocument(InfoboxBsonFields.Links, new BsonDocument("$elemMatch", new BsonDocument(InfoboxBsonFields.Href, new BsonRegularExpression(EscapeRegex(linksTo.Trim()), "i"))))
                )
            );

        if (clauses.Count > 0)
            filter["$and"] = clauses;
        return filter;

        static BsonDocument ElemMatch(BsonDocument inner) => new(PageBsonFields.InfoboxData, new BsonDocument("$elemMatch", inner));
    }

    /// <summary>Field labels present on an infobox type, most common first.</summary>
    internal static BsonDocument[] BuildLabelsPipeline(string infoboxType, Continuity? continuity, int limit) =>
        [
            new BsonDocument("$match", BuildTypeFilter(infoboxType, continuity)),
            new BsonDocument("$unwind", "$" + PageBsonFields.InfoboxData),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + PageBsonFields.InfoboxDataLabel }, { "count", new BsonDocument("$sum", 1) } }),
            new BsonDocument("$sort", new BsonDocument("count", -1)),
            new BsonDocument("$limit", limit),
        ];

    /// <summary>Most common values of one field on an infobox type.</summary>
    internal static BsonDocument[] BuildValuesPipeline(string infoboxType, string label, Continuity? continuity, int limit)
    {
        var match = BuildTypeFilter(infoboxType, continuity);
        match[PageBsonFields.InfoboxDataLabel] = label;
        return
        [
            new BsonDocument("$match", match),
            new BsonDocument("$unwind", "$" + PageBsonFields.InfoboxData),
            new BsonDocument("$match", new BsonDocument(PageBsonFields.InfoboxDataLabel, label)),
            new BsonDocument("$unwind", "$" + PageBsonFields.InfoboxDataValues),
            new BsonDocument("$group", new BsonDocument { { MongoFields.Id, "$" + PageBsonFields.InfoboxDataValues }, { "count", new BsonDocument("$sum", 1) } }),
            new BsonDocument("$sort", new BsonDocument("count", -1)),
            new BsonDocument("$limit", limit),
        ];
    }

    static BsonDocument SearchProjection(string? label)
    {
        var keep = new BsonArray { InfoboxFieldLabels.Titles };
        if (!string.IsNullOrWhiteSpace(label))
            keep.Add(label.Trim());

        return new BsonDocument
        {
            { MongoFields.Id, 1 },
            { PageBsonFields.Title, 1 },
            { PageBsonFields.Continuity, 1 },
            { PageBsonFields.WikiUrl, 1 },
            {
                InfoboxBsonFields.Data,
                new BsonDocument(
                    "$filter",
                    new BsonDocument
                    {
                        { "input", "$" + PageBsonFields.InfoboxData },
                        { "as", "d" },
                        { "cond", new BsonDocument("$in", new BsonArray { "$$d.Label", keep }) },
                    }
                )
            },
        };
    }

    static List<string> LabelValues(BsonDocument page, string label) =>
        page.TryGetValue(InfoboxBsonFields.Data, out var data) && data.IsBsonArray
            ? data
                .AsBsonArray.OfType<BsonDocument>()
                .Where(x => x.GetValue(InfoboxBsonFields.Label, "").AsString == label)
                .SelectMany(x => x.GetValue(InfoboxBsonFields.Values, new BsonArray()).AsBsonArray.Where(v => v.IsString).Select(v => v.AsString))
                .ToList()
            : [];

    static string PageName(BsonDocument page) =>
        LabelValues(page, InfoboxFieldLabels.Titles).FirstOrDefault() ?? (page.TryGetValue(PageBsonFields.Title, out var title) && title.IsString ? title.AsString : "");

    static string Text(BsonDocument page, string field) => page.TryGetValue(field, out var v) && v.IsString ? v.AsString : "";

    // ── search_pages ─────────────────────────────────────────────────────

    [Description(
        """
        FALLBACK ONLY — raw wiki infobox text, for when the knowledge-graph tools returned nothing.
        Finds pages of one infobox type by title words (`name`), by a field value (`label` +
        `value`, e.g. label="Born", value="19 BBY") and/or by a link to another page (`linksTo`).
        Self-correcting: an unknown infobox type returns the valid types, an unknown label returns
        the labels that exist, a label with no matching value returns its most common values.
        Results are less canonical than the knowledge graph — tell the user when you rely on them.
        """
    )]
    public async Task<PageSearchResultDto> SearchPages(
        [Description(InfoboxTypeParamDescription)] string infoboxType,
        [Description("Words of the page title, e.g. \"Battle of Yavin\".")] string? name = null,
        [Description("Infobox field label to match, e.g. Born, Homeworld, Date, Outcome. Case-sensitive.")] string? label = null,
        [Description("Text the field must contain, e.g. \"Tatooine\". Omit to list the field's common values.")] string? value = null,
        [Description("wikiUrl of a page that the results must link to.")] string? linksTo = null,
        [Description(GraphRAGToolkit.ContinuityParamDescription)] string? continuity = null,
        [Description("Max pages (default 10, max 25).")] int limit = 10
    )
    {
        var scope = _filter.ResolveContinuity(continuity);
        var result = await SearchPagesAsync(infoboxType, name, label, value, linksTo, limit, scope);
        return scope.PolicyNote is null ? result : result with { Note = scope.WithPolicyNote(result.Note) };
    }

    async Task<PageSearchResultDto> SearchPagesAsync(string infoboxType, string? name, string? label, string? value, string? linksTo, int limit, ContinuityScope scope)
    {
        limit = Math.Clamp(limit, 1, 25);
        infoboxType = (infoboxType ?? "").Trim();
        label = string.IsNullOrWhiteSpace(label) ? null : MongoSafe.Sanitize(label).Trim();
        var hasCriteria = !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(linksTo) || (label is not null && !string.IsNullOrWhiteSpace(value));

        if (hasCriteria)
        {
            // Over-fetch so title matches can be ranked (exact before partial) instead of
            // returned in storage order.
            var docs = await FindPagesAsync(
                BuildSearchFilter(infoboxType, name, label, value, linksTo, scope.Filter),
                SearchProjection(label),
                string.IsNullOrWhiteSpace(name) ? limit : Math.Max(limit, 60)
            );
            if (docs.Count > 0)
            {
                var pages = docs.Select(d => new PageMatchDto(
                        Id: d[MongoFields.Id].ToInt32(),
                        Name: PageName(d),
                        Continuity: Text(d, PageBsonFields.Continuity),
                        WikiUrl: Text(d, PageBsonFields.WikiUrl),
                        MatchValue: label is not null ? LabelValues(d, label) : null
                    ))
                    .ToList();
                return new PageSearchResultDto(RankByName(pages, name).Take(limit).ToList(), SourceNote);
            }
        }

        // Nothing matched (or nothing was asked): work out WHY so the next call is not a guess.
        var labels = (await AggregatePagesAsync(BuildLabelsPipeline(infoboxType, scope.Filter, 40)))
            .Where(d => d[MongoFields.Id].IsString)
            .Select(d => new LabelPageCountDto(d[MongoFields.Id].AsString, d["count"].ToInt32()))
            .ToList();

        if (labels.Count == 0)
        {
            var validTypes = await ListInfoboxTypesAsync();
            var caseMatch = validTypes.FirstOrDefault(t => t.Equals(infoboxType, StringComparison.OrdinalIgnoreCase));
            var note =
                caseMatch is not null && caseMatch != infoboxType ? $"Infobox types are case-sensitive: use '{caseMatch}'."
                : caseMatch is not null ? $"No {infoboxType} pages{(scope.Filter is { } c ? $" in {c}" : "")}."
                : $"'{infoboxType}' is not an infobox type. Pick one from validInfoboxTypes.";
            return new PageSearchResultDto([], SourceNote, ValidInfoboxTypes: validTypes, Note: note);
        }

        if (label is not null && !labels.Any(l => l.Label == label))
        {
            var caseMatch = labels.FirstOrDefault(l => l.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
            return new PageSearchResultDto(
                [],
                SourceNote,
                AvailableLabels: labels,
                Note: caseMatch is not null ? $"Labels are case-sensitive: use '{caseMatch.Label}'." : $"'{label}' is not a field on {infoboxType} pages. Pick one from availableLabels."
            );
        }

        if (label is not null)
        {
            var values = (await AggregatePagesAsync(BuildValuesPipeline(infoboxType, label, scope.Filter, 25)))
                .Where(d => d[MongoFields.Id].IsString)
                .Select(d => new ValueCountDto(d[MongoFields.Id].AsString, d["count"].ToInt32()))
                .ToList();
            return new PageSearchResultDto(
                [],
                SourceNote,
                CommonValues: values,
                Note: string.IsNullOrWhiteSpace(value)
                    ? $"Most common values of '{label}' on {infoboxType} pages."
                    : $"No {infoboxType} page has '{label}' containing '{value}'. commonValues shows what the field holds."
            );
        }

        return new PageSearchResultDto(
            [],
            SourceNote,
            AvailableLabels: labels,
            Note: hasCriteria ? $"No {infoboxType} page matched. availableLabels lists the fields you can filter on." : $"Fields on {infoboxType} pages."
        );
    }

    /// <summary>Order title matches with the same rungs as the entity resolver (exact → prefix → words).</summary>
    static IEnumerable<PageMatchDto> RankByName(List<PageMatchDto> pages, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return pages;
        var query = EntityResolver.Parse(name);
        return pages
            .Select(p => (Page: p, Match: EntityResolver.Classify(query, new EntityCandidate(p.Id, p.Name, "", Continuity.Unknown, Realm.Unknown, []))))
            .OrderBy(x => x.Match?.Kind ?? EntityMatchKind.Partial + 1)
            .ThenBy(x => x.Page.Name.Length)
            .Select(x => x.Page);
    }

    async Task<List<string>> ListInfoboxTypesAsync()
    {
        var pipeline = new[]
        {
            new BsonDocument("$match", new BsonDocument(PageBsonFields.Infobox, new BsonDocument("$ne", BsonNull.Value))),
            new BsonDocument("$group", new BsonDocument(MongoFields.Id, "$" + PageBsonFields.InfoboxTemplate)),
        };
        var docs = await AggregatePagesAsync(pipeline);
        return docs.Where(d => d[MongoFields.Id].IsString)
            .Select(d => RecordService.SanitizeTemplateName(d[MongoFields.Id].AsString))
            .Where(n => !string.IsNullOrWhiteSpace(n) && n != "Unknown")
            .Distinct()
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ── get_page ─────────────────────────────────────────────────────────

    [Description(
        """
        FALLBACK ONLY — the raw infobox rows of one wiki page by pageId: every field, or only
        `labels`. Use get_entity_details first; this is for raw text the knowledge graph does not
        carry (duplicate fields, unparsed values). Tell the user when you rely on it.
        """
    )]
    public async Task<PageDetailDto?> GetPage(
        [Description("PageId of the page.")] int id,
        [Description("Only these infobox field labels, e.g. [\"Born\", \"Parent(s)\"]. Omit for all fields.")] List<string>? labels = null
    )
    {
        var docs = await FindPagesAsync(
            new BsonDocument(MongoFields.Id, id),
            new BsonDocument
            {
                { PageBsonFields.Title, 1 },
                { PageBsonFields.Continuity, 1 },
                { PageBsonFields.WikiUrl, 1 },
                { PageBsonFields.Infobox, 1 },
            },
            1
        );
        var doc = docs.FirstOrDefault();
        if (doc is null)
            return null;

        var infobox = doc.TryGetValue(PageBsonFields.Infobox, out var ib) && ib.IsBsonDocument ? ib.AsBsonDocument : new BsonDocument();
        var rows =
            infobox.TryGetValue(InfoboxBsonFields.Data, out var data) && data.IsBsonArray
                ? data
                    .AsBsonArray.OfType<BsonDocument>()
                    .Select(d => new InfoboxDataRowDto(
                        Label: d.GetValue(InfoboxBsonFields.Label, "").AsString,
                        Values: d.GetValue(InfoboxBsonFields.Values, new BsonArray()).AsBsonArray.Where(v => v.IsString).Select(v => v.AsString).ToList()
                    ))
                    .ToList()
                : [];

        string? note = null;
        var wanted = MongoSafe.SanitizeAll(labels).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count > 0)
        {
            var selected = rows.Where(r => wanted.Contains(r.Label)).ToList();
            if (selected.Count == 0)
                note = $"None of [{string.Join(", ", wanted)}] is a field on this page; returned every field instead.";
            else
                rows = selected;
        }

        var template = infobox.TryGetValue("Template", out var t) && t.IsString ? RecordService.SanitizeTemplateName(t.AsString) : "";
        return new PageDetailDto(
            Id: id,
            Name: rows.FirstOrDefault(r => r.Label == InfoboxFieldLabels.Titles)?.Values.FirstOrDefault() ?? Text(doc, PageBsonFields.Title),
            InfoboxType: template,
            Continuity: Text(doc, PageBsonFields.Continuity),
            WikiUrl: Text(doc, PageBsonFields.WikiUrl),
            Data: rows,
            Source: SourceNote,
            Note: note
        );
    }

    public IReadOnlyList<AITool> AsAIFunctions(JsonSerializerOptions serializerOptions)
    {
        return
        [
            ToolArgumentCoercion.Create(SearchPages, ToolNames.DataExplorer.SearchPages, serializerOptions),
            ToolArgumentCoercion.Create(GetPage, ToolNames.DataExplorer.GetPage, serializerOptions),
        ];
    }
}
