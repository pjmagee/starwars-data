using System.Text.Json;
using Microsoft.Extensions.AI;
using StarWarsData.Models;
using StarWarsData.Services.AI.Guardrails;

namespace StarWarsData.Tests.Unit.Guardrails;

/// <summary>
/// Spec 046 FR-2: the MongoDB MCP read tools can only ever reach the public corpus.
/// Covers the policy (<see cref="MongoReadToolGuard"/>) and the wrapper the agents are
/// actually given (<see cref="GuardedMongoReadFunction"/>).
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class MongoReadToolGuardTests
{
    const string Db = "starwars-dev";

    static MongoReadToolGuard Guard() => MongoReadToolGuard.ForPublicCorpus(Db);

    static Dictionary<string, object?> Args(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(kv => kv.Key, kv => (object?)kv.Value);

    static string Json(object? value) => value is JsonElement e ? e.GetRawText() : JsonSerializer.Serialize(value);

    // ── Database injection + argument hygiene ───────────────────────────

    [TestMethod]
    public void Database_IsAlwaysInjected_WhateverTheModelSent()
    {
        var args = Args("""{"database":"starwars-prod","collection":"kg.nodes","filter":{"type":"Character"},"limit":5,"responseBytesLimit":999999999}""");

        Assert.IsNull(Guard().Apply("find", args));

        Assert.AreEqual(Db, args["database"]);
        Assert.IsFalse(args.ContainsKey("responseBytesLimit"), "arguments the policy does not know are dropped");
        Assert.AreEqual(5, args["limit"]);
    }

    [TestMethod]
    public void Find_LimitIsClamped_AndDefaulted()
    {
        var big = Args("""{"collection":"kg.nodes","limit":100000}""");
        Assert.IsNull(Guard().Apply("find", big));
        Assert.AreEqual(MongoReadToolGuard.MaxFindLimit, big["limit"]);

        var none = Args("""{"collection":"kg.nodes"}""");
        Assert.IsNull(Guard().Apply("find", none));
        Assert.AreEqual(10, none["limit"]);
    }

    // ── Collection allowlist ────────────────────────────────────────────

    [TestMethod]
    [DataRow("kg.nodes")]
    [DataRow("kg.edges")]
    [DataRow("kg.labels")]
    [DataRow("kg.nodes.enriched")]
    [DataRow("raw.pages")]
    [DataRow("galaxy.years")]
    [DataRow("timeline.Battle")]
    [DataRow("timeline.Event")]
    public void PublicCorpusCollections_AreReadable(string collection)
    {
        foreach (var tool in new[] { "find", "count" })
            Assert.IsNull(Guard().Apply(tool, Args($$"""{"collection":"{{collection}}"}""")), $"{tool} on {collection}");
        Assert.IsNull(Guard().Apply("aggregate", Args($$"""{"collection":"{{collection}}","pipeline":[{"$count":"n"}]}""")));
    }

    [TestMethod]
    [DataRow("chat.sessions", DisplayName = "other users' conversations")]
    [DataRow("chat.user_settings", DisplayName = "user settings (BYOK keys)")]
    [DataRow("admin.job_toggles")]
    [DataRow("admin.spend_daily")]
    [DataRow("hangfire.job")]
    [DataRow("genai.character_timelines")]
    [DataRow("genai.holocron_checkpoints")]
    [DataRow("migrations")]
    [DataRow("raw.job_state")]
    [DataRow("kg.enrichment_jobs")]
    [DataRow("kg.holocron_audits")]
    [DataRow("search.chunks")]
    [DataRow("system.users")]
    [DataRow("KG.NODES", DisplayName = "case variants are not the allowlisted name")]
    [DataRow("timeline.", DisplayName = "bare prefix")]
    [DataRow("timeline.Battle.$cmd", DisplayName = "prefix with extra namespace")]
    [DataRow("timeline.x$y")]
    [DataRow("", DisplayName = "empty")]
    public void EverythingElse_IsRefused_ForEveryTool(string collection)
    {
        foreach (var (tool, extra) in new[] { ("find", ""), ("count", ""), ("aggregate", ",\"pipeline\":[]") })
        {
            var refusal = Guard().Apply(tool, Args($$"""{"collection":{{JsonSerializer.Serialize(collection)}}{{extra}}}"""));
            Assert.IsNotNull(refusal, $"{tool} on '{collection}' must be refused");
            Assert.Contains("not available", refusal);
        }
    }

    [TestMethod]
    public void MissingOrNonStringCollection_IsRefused()
    {
        Assert.IsNotNull(Guard().Apply("find", Args("""{"filter":{}}""")));
        Assert.IsNotNull(Guard().Apply("find", Args("""{"collection":{"$ne":null}}""")));
        Assert.IsNotNull(Guard().Apply("find", Args("""{"collection":["kg.nodes","chat.sessions"]}""")));
    }

    [TestMethod]
    public void UnknownTool_IsRefused() => Assert.IsNotNull(Guard().Apply("delete-many", Args("""{"collection":"kg.nodes"}""")));

    // ── Aggregation pipelines ───────────────────────────────────────────

    [TestMethod]
    public void Aggregate_ReadOnlyPipeline_Passes_AndGetsATrailingLimit()
    {
        var args = Args(
            """
            {"collection":"kg.nodes","pipeline":[
              {"$match":{"type":"Character"}},
              {"$lookup":{"from":"kg.edges","localField":"_id","foreignField":"fromId","as":"edges","pipeline":[{"$match":{"label":"apprentice_of"}},{"$limit":5}]}},
              {"$unionWith":{"coll":"timeline.Battle","pipeline":[{"$project":{"title":1}}]}},
              {"$facet":{"byType":[{"$sortByCount":"$type"}],"total":[{"$count":"n"}]}},
              {"$graphLookup":{"from":"kg.edges","startWith":"$_id","connectFromField":"toId","connectToField":"fromId","as":"chain"}}
            ]}
            """
        );

        Assert.IsNull(Guard().Apply("aggregate", args));

        using var pipeline = JsonDocument.Parse(Json(args["pipeline"]));
        Assert.AreEqual(6, pipeline.RootElement.GetArrayLength(), "a result cap is appended");
        Assert.AreEqual(MongoReadToolGuard.MaxAggregateDocuments, pipeline.RootElement[5].GetProperty("$limit").GetInt32());
        Assert.AreEqual(Db, args["database"]);
    }

    [TestMethod]
    [DataRow("""[{"$out":"kg.nodes"}]""", "$out", DisplayName = "$out")]
    [DataRow("""[{"$merge":{"into":"kg.nodes"}}]""", "$merge", DisplayName = "$merge")]
    [DataRow("""[{"$match":{}},{"$out":{"db":"starwars-prod","coll":"kg.nodes"}}]""", "$out", DisplayName = "$out to another database")]
    [DataRow("""[{"$lookup":{"from":"chat.sessions","localField":"_id","foreignField":"userId","as":"s"}}]""", "chat.sessions", DisplayName = "$lookup into chat.sessions")]
    [DataRow("""[{"$lookup":{"from":{"db":"starwars-prod","coll":"kg.nodes"},"pipeline":[],"as":"s"}}]""", "$lookup.from", DisplayName = "cross-database $lookup")]
    [DataRow("""[{"$lookup":{"pipeline":[{"$documents":[{"x":1}]}],"as":"s"}}]""", "$lookup.from", DisplayName = "$lookup without from")]
    [DataRow("""[{"$unionWith":"chat.sessions"}]""", "chat.sessions", DisplayName = "$unionWith string")]
    [DataRow("""[{"$unionWith":{"coll":"admin.spend_daily","pipeline":[]}}]""", "admin.spend_daily", DisplayName = "$unionWith object")]
    [DataRow("""[{"$graphLookup":{"from":"chat.user_settings","startWith":"$_id","connectFromField":"a","connectToField":"b","as":"c"}}]""", "chat.user_settings", DisplayName = "$graphLookup")]
    [DataRow("""[{"$lookup":{"from":"kg.edges","as":"e","pipeline":[{"$unionWith":"chat.sessions"}]}}]""", "chat.sessions", DisplayName = "nested pipeline in $lookup")]
    [DataRow("""[{"$facet":{"a":[{"$lookup":{"from":"hangfire.job","as":"j","pipeline":[]}}]}}]""", "hangfire.job", DisplayName = "nested pipeline in $facet")]
    [DataRow("""[{"$unionWith":{"coll":"kg.edges","pipeline":[{"$merge":{"into":"kg.edges"}}]}}]""", "$merge", DisplayName = "write stage in nested pipeline")]
    [DataRow("""[{"$match":{"$where":"sleep(100000)"}}]""", "$where", DisplayName = "$where")]
    [DataRow("""[{"$addFields":{"x":{"$function":{"body":"function(){return 1}","args":[],"lang":"js"}}}}]""", "$function", DisplayName = "$function")]
    [DataRow("""[{"$group":{"_id":null,"x":{"$accumulator":{"init":"function(){}","accumulate":"function(){}","merge":"function(){}","lang":"js"}}}}]""", "$accumulator", DisplayName = "$accumulator")]
    [DataRow("""[{"$collStats":{"count":{}}}]""", "$collStats", DisplayName = "diagnostic stage")]
    [DataRow("""[{"$currentOp":{"allUsers":true}}]""", "$currentOp", DisplayName = "admin stage")]
    [DataRow("""[{"$listSessions":{}}]""", "$listSessions", DisplayName = "$listSessions")]
    [DataRow("""[{"$changeStream":{}}]""", "$changeStream", DisplayName = "$changeStream")]
    [DataRow("""[{"$match":{},"$out":"x"}]""", "exactly one", DisplayName = "two operators in one stage")]
    [DataRow("""["$out"]""", "exactly one", DisplayName = "stage is not an object")]
    public void Aggregate_UnsafePipeline_IsRefused(string pipelineJson, string expectedInMessage)
    {
        var refusal = Guard().Apply("aggregate", Args($$"""{"collection":"kg.nodes","pipeline":{{pipelineJson}}}"""));

        Assert.IsNotNull(refusal, "pipeline must be refused");
        Assert.Contains(expectedInMessage, refusal);
    }

    [TestMethod]
    public void Aggregate_PipelineSentAsJsonText_IsParsedAndValidated()
    {
        // Models sometimes pass the pipeline as a string. It must not bypass validation.
        var bad = new Dictionary<string, object?> { ["collection"] = "kg.nodes", ["pipeline"] = """[{"$out":"kg.nodes"}]""" };
        Assert.IsNotNull(Guard().Apply("aggregate", bad));

        var good = new Dictionary<string, object?> { ["collection"] = "kg.nodes", ["pipeline"] = """[{"$match":{"type":"Planet"}}]""" };
        Assert.IsNull(Guard().Apply("aggregate", good));
        Assert.AreEqual(JsonValueKind.Array, ((JsonElement)good["pipeline"]!).ValueKind, "the MCP server receives a real array");

        Assert.IsNotNull(Guard().Apply("aggregate", new Dictionary<string, object?> { ["collection"] = "kg.nodes", ["pipeline"] = "not json" }));
        Assert.IsNotNull(Guard().Apply("aggregate", new Dictionary<string, object?> { ["collection"] = "kg.nodes" }));
    }

    [TestMethod]
    public void FindAndCount_ServerSideJavaScript_IsRefused()
    {
        Assert.Contains("$where", Guard().Apply("find", Args("""{"collection":"kg.nodes","filter":{"$where":"this.a == 1"}}"""))!);
        Assert.Contains("$function", Guard().Apply("count", Args("""{"collection":"kg.nodes","query":{"$expr":{"$function":{"body":"x","args":[],"lang":"js"}}}}"""))!);
        Assert.Contains("JSON object", Guard().Apply("find", Args("""{"collection":"kg.nodes","filter":[1,2]}"""))!);
    }

    // ── The wrapper the agents are given ────────────────────────────────

    sealed class FakeMcpTool(string name) : AIFunction
    {
        public List<Dictionary<string, object?>> Calls { get; } = [];

        public override string Name => name;

        public override string Description => "Run a query.";

        public override JsonElement JsonSchema { get; } =
            JsonDocument
                .Parse("""{"type":"object","properties":{"database":{"type":"string"},"collection":{"type":"string"},"pipeline":{"type":"array"}},"required":["database","collection","pipeline"]}""")
                .RootElement.Clone();

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Calls.Add(new Dictionary<string, object?>(arguments));
            return new("[{\"n\":42}]");
        }
    }

    [TestMethod]
    public void Wrapper_HidesDatabaseFromTheModel_AndListsReadableCollections()
    {
        var guarded = new GuardedMongoReadFunction(new FakeMcpTool("aggregate"), Guard());

        Assert.AreEqual("aggregate", guarded.Name);
        var properties = guarded.JsonSchema.GetProperty("properties");
        Assert.IsFalse(properties.TryGetProperty("database", out _), "the model must not be offered a database parameter");
        CollectionAssert.AreEquivalent(new[] { "collection", "pipeline" }, guarded.JsonSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Contains(Collections.KgNodes, properties.GetProperty("collection").GetProperty("description").GetString()!);
        Assert.Contains("timeline.", guarded.Description);
        Assert.DoesNotContain("chat.", guarded.Description);
    }

    [TestMethod]
    public async Task Wrapper_AllowedCall_ReachesTheServerWithInjectedDatabase()
    {
        var inner = new FakeMcpTool("aggregate");
        var guarded = new GuardedMongoReadFunction(inner, Guard());

        var result = await guarded.InvokeAsync(new AIFunctionArguments(Args("""{"database":"admin","collection":"kg.nodes","pipeline":[{"$count":"n"}]}""")), TestContext.CancellationToken);

        Assert.AreEqual("[{\"n\":42}]", result?.ToString());
        var sent = inner.Calls.Single();
        Assert.AreEqual(Db, sent["database"]);
        Assert.AreEqual("kg.nodes", Json(sent["collection"]).Trim('"'));
    }

    [TestMethod]
    public async Task Wrapper_RefusedCall_NeverReachesTheServer_AndTellsTheModelWhy()
    {
        var inner = new FakeMcpTool("aggregate");
        var guarded = new GuardedMongoReadFunction(inner, Guard());

        var result = await guarded.InvokeAsync(new AIFunctionArguments(Args("""{"database":"starwars-dev","collection":"chat.sessions","pipeline":[]}""")), TestContext.CancellationToken);

        Assert.IsEmpty(inner.Calls, "a refused call must not reach the MCP server");
        var json = (JsonElement)result!;
        Assert.IsTrue(json.GetProperty("blocked").GetBoolean());
        Assert.Contains("chat.sessions", json.GetProperty("message").GetString()!);
        Assert.Contains("kg.nodes", json.GetProperty("message").GetString()!);
    }

    public TestContext TestContext { get; set; } = null!;
}
