using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using StarWarsData.Models;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// Data-access policy for the MongoDB MCP read tools an agent may call (spec 046 FR-2, ADR-014).
/// The model never chooses the database and can only name a collection on an explicit allowlist
/// of public, read-only corpus collections. Everything is validated server-side, on the
/// arguments the MCP server will actually receive:
/// <list type="bullet">
///   <item><c>database</c> is overwritten with the configured database — whatever the model sent.</item>
///   <item><c>collection</c> must be allowlisted (exact name, or a <c>timeline.&lt;Type&gt;</c> collection).</item>
///   <item>aggregation stages come from a stage ALLOWLIST (so <c>$out</c>, <c>$merge</c> and every
///         admin/diagnostic stage are rejected by construction); <c>$lookup</c> / <c>$graphLookup</c> /
///         <c>$unionWith</c> may only join allowlisted collections; nested pipelines are validated recursively.</item>
///   <item>server-side JavaScript operators (<c>$where</c>, <c>$function</c>, <c>$accumulator</c>) are rejected anywhere.</item>
///   <item>unknown arguments are dropped; result size is capped (<c>limit</c>, trailing <c>$limit</c>).</item>
/// </list>
/// </summary>
public sealed class MongoReadToolGuard
{
    public const string Find = "find";
    public const string Aggregate = "aggregate";
    public const string Count = "count";

    /// <summary>Most documents one <c>find</c> may return to the model.</summary>
    public const int MaxFindLimit = 50;

    /// <summary>Most documents one <c>aggregate</c> may return to the model.</summary>
    public const int MaxAggregateDocuments = 200;

    const int MaxPipelineStages = 20;
    const int MaxNestingDepth = 3;

    /// <summary>
    /// The public read-only corpus: what the site already shows every visitor. Deliberately
    /// excluded — and therefore unreachable — are <c>chat.*</c> (other users' conversations and
    /// settings), <c>admin.*</c>, <c>hangfire.*</c>, <c>genai.*</c>, <c>migrations</c>, the KG
    /// pipeline ledgers (<c>kg.crawl_state</c>, <c>kg.batch_jobs</c>, <c>kg.enrichment_jobs</c>, …),
    /// <c>raw.job_state</c> and <c>search.chunks</c> (embedding vectors; use semantic_search).
    /// </summary>
    public static readonly IReadOnlySet<string> PublicCorpusCollections = new HashSet<string>(StringComparer.Ordinal)
    {
        Collections.Pages,
        Collections.KgNodes,
        Collections.KgEdges,
        Collections.KgLabels,
        Collections.KgNodesEnriched,
        Collections.KgEdgesEnriched,
        Collections.GalaxyYears,
    };

    static readonly HashSet<string> s_allowedStages = new(StringComparer.Ordinal)
    {
        "$match",
        "$project",
        "$addFields",
        "$set",
        "$unset",
        "$group",
        "$sort",
        "$limit",
        "$skip",
        "$unwind",
        "$count",
        "$sortByCount",
        "$bucket",
        "$bucketAuto",
        "$facet",
        "$replaceRoot",
        "$replaceWith",
        "$sample",
        "$lookup",
        "$graphLookup",
        "$unionWith",
    };

    /// <summary>Operators that execute JavaScript on the server, or write. Rejected at any depth.</summary>
    static readonly HashSet<string> s_forbiddenOperators = new(StringComparer.Ordinal) { "$where", "$function", "$accumulator", "$out", "$merge" };

    static readonly Dictionary<string, string[]> s_allowedArguments = new(StringComparer.OrdinalIgnoreCase)
    {
        [Find] = ["collection", "filter", "projection", "sort", "limit"],
        [Aggregate] = ["collection", "pipeline"],
        [Count] = ["collection", "query"],
    };

    readonly string _databaseName;
    readonly IReadOnlySet<string> _collections;
    readonly string? _collectionPrefix;

    /// <param name="databaseName">The only database the tools will ever query.</param>
    /// <param name="collections">Exact collection names the model may read.</param>
    /// <param name="collectionPrefix">Optional prefix family (e.g. <c>timeline.</c>) whose collections are also readable.</param>
    public MongoReadToolGuard(string databaseName, IReadOnlySet<string> collections, string? collectionPrefix = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        _databaseName = databaseName;
        _collections = collections;
        _collectionPrefix = collectionPrefix;
    }

    /// <summary>The production policy: public corpus collections plus the per-type <c>timeline.*</c> collections.</summary>
    public static MongoReadToolGuard ForPublicCorpus(string databaseName) => new(databaseName, PublicCorpusCollections, Collections.TimelinePrefix);

    public string DatabaseName => _databaseName;

    /// <summary>Human-readable list for tool descriptions and error messages.</summary>
    public string DescribeAllowedCollections() =>
        string.Join(", ", _collections.Order(StringComparer.Ordinal)) + (_collectionPrefix is null ? "" : $", {_collectionPrefix}<InfoboxType> (e.g. {_collectionPrefix}Battle)");

    public bool IsCollectionAllowed(string? collection)
    {
        if (string.IsNullOrEmpty(collection))
            return false;
        if (_collections.Contains(collection))
            return true;
        if (_collectionPrefix is null || !collection.StartsWith(_collectionPrefix, StringComparison.Ordinal) || collection.Length == _collectionPrefix.Length)
            return false;
        // A real per-type collection name: letters, digits, space, underscore, hyphen. No "$", no further dots.
        return collection.AsSpan(_collectionPrefix.Length).IndexOfAnyExcept(s_timelineNameChars) < 0;
    }

    static readonly System.Buffers.SearchValues<char> s_timelineNameChars = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 _-");

    /// <summary>
    /// Validates and rewrites the arguments of one call in place. Returns null when the call may
    /// proceed, otherwise the reason it was refused (safe to show the model).
    /// </summary>
    public string? Apply(string toolName, IDictionary<string, object?> arguments)
    {
        if (!s_allowedArguments.TryGetValue(toolName, out var allowedArguments))
            return $"Tool '{toolName}' is not an allowed MongoDB read tool.";

        // The model never picks the database; drop anything else it was not asked for.
        foreach (var key in arguments.Keys.ToList())
        {
            if (!allowedArguments.Contains(key, StringComparer.OrdinalIgnoreCase))
                arguments.Remove(key);
        }
        arguments["database"] = _databaseName;

        var collection = AsString(arguments.TryGetValue("collection", out var c) ? c : null);
        if (!IsCollectionAllowed(collection))
            return $"Collection '{collection}' is not available. Readable collections: {DescribeAllowedCollections()}.";

        foreach (var documentArgument in (string[])["filter", "query", "projection", "sort"])
        {
            if (!arguments.TryGetValue(documentArgument, out var raw) || raw is null)
                continue;
            if (!TryToNode(raw, out var node))
                return $"Argument '{documentArgument}' must be a JSON object.";
            if (node is null)
            {
                arguments.Remove(documentArgument);
                continue;
            }
            if (node is not JsonObject)
                return $"Argument '{documentArgument}' must be a JSON object.";
            if (FindForbiddenOperator(node) is { } forbidden)
                return $"Operator '{forbidden}' is not allowed.";
            arguments[documentArgument] = JsonSerializer.SerializeToElement(node);
        }

        if (toolName.Equals(Find, StringComparison.OrdinalIgnoreCase))
        {
            var requested = arguments.TryGetValue("limit", out var l) ? AsInt(l) : null;
            arguments["limit"] = Math.Clamp(requested ?? 10, 1, MaxFindLimit);
        }

        if (toolName.Equals(Aggregate, StringComparison.OrdinalIgnoreCase))
        {
            if (!arguments.TryGetValue("pipeline", out var rawPipeline) || !TryToNode(rawPipeline, out var pipelineNode) || pipelineNode is not JsonArray pipeline)
                return "Argument 'pipeline' must be a JSON array of stages.";
            if (ValidatePipeline(pipeline, depth: 0) is { } problem)
                return problem;
            pipeline.Add(new JsonObject { ["$limit"] = MaxAggregateDocuments });
            arguments["pipeline"] = JsonSerializer.SerializeToElement(pipeline);
        }

        return null;
    }

    string? ValidatePipeline(JsonArray pipeline, int depth)
    {
        if (depth > MaxNestingDepth)
            return "Pipeline is nested too deeply.";
        if (pipeline.Count > MaxPipelineStages)
            return $"Pipeline has too many stages (max {MaxPipelineStages}).";

        foreach (var stageNode in pipeline)
        {
            if (stageNode is not JsonObject stage || stage.Count != 1)
                return "Each pipeline stage must be an object with exactly one stage operator.";
            var (name, body) = stage.First();
            if (!s_allowedStages.Contains(name))
                return $"Stage '{name}' is not allowed. Allowed stages: {string.Join(", ", s_allowedStages.Order(StringComparer.Ordinal))}.";
            if (FindForbiddenOperator(body) is { } forbidden)
                return $"Operator '{forbidden}' is not allowed.";

            var problem = name switch
            {
                "$lookup" or "$graphLookup" => ValidateJoin(name, body, depth),
                "$unionWith" => ValidateUnion(body, depth),
                "$facet" => ValidateFacet(body, depth),
                _ => null,
            };
            if (problem is not null)
                return problem;
        }
        return null;
    }

    string? ValidateJoin(string stage, JsonNode? body, int depth)
    {
        if (body is not JsonObject obj)
            return $"{stage} must be an object.";
        // "from" is mandatory here: a $lookup without it reads from $documents / the current db in
        // ways this policy does not model, and a non-string "from" is the cross-database form.
        if (obj["from"] is not JsonValue from || !from.TryGetValue<string>(out var collection))
            return $"{stage}.from must be the name of a readable collection.";
        if (!IsCollectionAllowed(collection))
            return $"{stage}.from '{collection}' is not available. Readable collections: {DescribeAllowedCollections()}.";
        return obj["pipeline"] switch
        {
            null => null,
            JsonArray nested => ValidatePipeline(nested, depth + 1),
            _ => $"{stage}.pipeline must be an array.",
        };
    }

    string? ValidateUnion(JsonNode? body, int depth)
    {
        string? collection;
        JsonNode? nested = null;
        switch (body)
        {
            case JsonValue value when value.TryGetValue<string>(out var name):
                collection = name;
                break;
            case JsonObject obj when obj["coll"] is JsonValue coll && coll.TryGetValue<string>(out var name):
                collection = name;
                nested = obj["pipeline"];
                break;
            default:
                return "$unionWith must name a readable collection (string, or { coll, pipeline }).";
        }
        if (!IsCollectionAllowed(collection))
            return $"$unionWith collection '{collection}' is not available. Readable collections: {DescribeAllowedCollections()}.";
        return nested switch
        {
            null => null,
            JsonArray pipeline => ValidatePipeline(pipeline, depth + 1),
            _ => "$unionWith.pipeline must be an array.",
        };
    }

    string? ValidateFacet(JsonNode? body, int depth)
    {
        if (body is not JsonObject facets)
            return "$facet must be an object of named pipelines.";
        foreach (var (_, facet) in facets)
        {
            if (facet is not JsonArray pipeline)
                return "Each $facet entry must be a pipeline array.";
            if (ValidatePipeline(pipeline, depth + 1) is { } problem)
                return problem;
        }
        return null;
    }

    /// <summary>First forbidden operator used as a KEY anywhere under <paramref name="node"/>, or null.</summary>
    static string? FindForbiddenOperator(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (s_forbiddenOperators.Contains(key))
                        return key;
                    if (FindForbiddenOperator(child) is { } nested)
                        return nested;
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    if (FindForbiddenOperator(child) is { } nested)
                        return nested;
                }
                break;
        }
        return null;
    }

    /// <summary>
    /// Normalises an argument value (JsonElement from the model, a CLR object, or a JSON string —
    /// models sometimes send a pipeline as text) to a <see cref="JsonNode"/>. False when it is not JSON.
    /// </summary>
    static bool TryToNode(object? value, out JsonNode? node)
    {
        node = null;
        try
        {
            switch (value)
            {
                case null:
                    return true;
                case JsonNode n:
                    node = n.DeepClone();
                    break;
                case JsonElement { ValueKind: JsonValueKind.String } e:
                    node = JsonNode.Parse(e.GetString()!);
                    break;
                case JsonElement e:
                    node = JsonNode.Parse(e.GetRawText());
                    break;
                case string s:
                    node = JsonNode.Parse(s);
                    break;
                default:
                    node = JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions);
                    break;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    static string? AsString(object? value) =>
        value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => null,
        };

    static int? AsInt(object? value) =>
        value switch
        {
            int n => n,
            long n => (int)Math.Clamp(n, int.MinValue, int.MaxValue),
            double d => (int)Math.Clamp(d, int.MinValue, int.MaxValue),
            JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
            JsonElement { ValueKind: JsonValueKind.String } e when int.TryParse(e.GetString(), out var n) => n,
            string s when int.TryParse(s, out var n) => n,
            _ => null,
        };
}

/// <summary>
/// Wraps one MongoDB MCP read tool so every call passes <see cref="MongoReadToolGuard"/> first.
/// The schema shown to the model has no <c>database</c> parameter and lists the readable
/// collections; a refused call returns a structured error the model can act on instead of
/// reaching the MCP server. This is the ONLY way an agent is given a Mongo tool.
/// </summary>
public sealed class GuardedMongoReadFunction : DelegatingAIFunction
{
    readonly MongoReadToolGuard _guard;
    readonly ILogger? _logger;
    readonly JsonElement _schema;
    readonly string _description;

    public GuardedMongoReadFunction(AIFunction innerFunction, MongoReadToolGuard guard, ILogger? logger = null)
        : base(innerFunction)
    {
        _guard = guard;
        _logger = logger;
        _schema = RewriteSchema(innerFunction.JsonSchema, guard);
        _description = $"{innerFunction.Description} Read-only, Star Wars corpus only. Readable collections: {guard.DescribeAllowedCollections()}. The database is fixed — do not pass one.";
    }

    public override JsonElement JsonSchema => _schema;

    public override string Description => _description;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var refusal = _guard.Apply(Name, arguments);
        if (refusal is not null)
        {
            GuardrailTelemetry.Record(_logger, GuardrailTelemetry.Names.MongoRead, "refused", $"{Name}: {refusal}");
            return JsonSerializer.SerializeToElement(new JsonObject { ["blocked"] = true, ["message"] = refusal });
        }
        return await base.InvokeCoreAsync(arguments, cancellationToken);
    }

    /// <summary>Removes <c>database</c> from the advertised schema and documents the readable collections.</summary>
    static JsonElement RewriteSchema(JsonElement schema, MongoReadToolGuard guard)
    {
        if (schema.ValueKind != JsonValueKind.Object || JsonNode.Parse(schema.GetRawText()) is not JsonObject root)
            return schema;
        if (root["properties"] is JsonObject properties)
        {
            properties.Remove("database");
            if (properties["collection"] is JsonObject collection)
                collection["description"] = $"Collection to read. One of: {guard.DescribeAllowedCollections()}.";
        }
        if (root["required"] is JsonArray required)
        {
            for (var i = required.Count - 1; i >= 0; i--)
            {
                if (required[i] is JsonValue v && v.TryGetValue<string>(out var name) && name == "database")
                    required.RemoveAt(i);
            }
        }
        return JsonSerializer.SerializeToElement(root);
    }
}
