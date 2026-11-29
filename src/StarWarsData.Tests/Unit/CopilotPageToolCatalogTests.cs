using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using StarWarsData.Tests.Infrastructure.Evals;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Drift guard for <see cref="CopilotPageToolCatalog"/>: the Copilot evals (spec 046) declare
/// the frontend tools a page sends, mirrored by hand because the Blazor Frontend cannot be
/// referenced from tests. These tests re-parse the page sources and fail when a tool's name,
/// description or parameter list changes without the mirror being updated — otherwise the evals
/// would quietly measure a tool surface production no longer has.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public partial class CopilotPageToolCatalogTests
{
    static readonly (string Page, string Source)[] PageSources =
    [
        ("galaxy_map", "Components/Pages/GalaxyMapUnified.razor"),
        ("knowledge_graph", "Components/Pages/KnowledgeGraph.razor"),
        ("timeline", "Components/Pages/Timeline.razor"),
    ];

    sealed record Declared(string Name, string Description, List<string> Parameters);

    [TestMethod]
    [DataRow("galaxy_map")]
    [DataRow("knowledge_graph")]
    [DataRow("timeline")]
    public void PageTools_MatchTheRazorSource(string page)
    {
        var source = PageSources.Single(p => p.Page == page).Source;
        var declared = ParseRazor(File.ReadAllText(Path.Combine(FrontendRoot(), source)));
        var mirrored = CopilotPageToolCatalog.Create(page, new PageToolScript());

        CollectionAssert.AreEqual(declared.Select(d => d.Name).ToList(), mirrored.Select(t => t.Name).ToList(), $"{page}: tool names/order differ from {source}");
        foreach (var (d, m) in declared.Zip(mirrored))
        {
            Assert.AreEqual(d.Description, m.Description, $"{d.Name}: description differs from {source}");
            CollectionAssert.AreEqual(d.Parameters, SchemaParameters(m), $"{d.Name}: parameters differ from {source}");
        }
    }

    [TestMethod]
    public void Sp4Tool_MatchesTheFrontendFactory()
    {
        var src = File.ReadAllText(Path.Combine(FrontendRoot(), "Services/WookieepediaArticleToolFactory.cs"));
        var raw = RawStringRegex().Match(src);
        Assert.IsTrue(raw.Success, "could not find ModelFacingDescription in WookieepediaArticleToolFactory.cs");

        var tool = CopilotPageToolCatalog.Global(new PageToolScript()).Single();
        Assert.AreEqual("sp4_open_wookieepedia_article", tool.Name);
        Assert.Contains($"Sp4OpenWookieepediaArticle = \"{tool.Name}\"", File.ReadAllText(Path.Combine(FrontendRoot(), "Services/ToolNames.cs")));
        Assert.AreEqual(Normalize(raw.Groups[1].Value), Normalize(tool.Description));
        Assert.Contains("OpenWookieepediaArticleAsync(int? pageId = null, string? title = null, CancellationToken cancellationToken = default)", src);
        CollectionAssert.AreEqual(new[] { "pageId:integer?=", "title:string?=" }, SchemaParameters(tool));
    }

    /// <summary>
    /// A nullable page-tool parameter without a default value is still <c>required</c> in the
    /// schema the model receives. The model then either sends eight explicit nulls or omits one,
    /// and an omitted required argument fails binding and ends the whole Copilot turn (seen on
    /// <c>knowledge_graph_set_node_filters</c>, spec 046 integration run). Every "any subset of
    /// these" parameter must therefore be optional — in the razor source and in the mirror.
    /// </summary>
    [TestMethod]
    [DataRow("galaxy_map")]
    [DataRow("knowledge_graph")]
    [DataRow("timeline")]
    public void PageTools_NullableParametersAreOptional(string page)
    {
        var source = PageSources.Single(p => p.Page == page).Source;
        foreach (var tool in ParseRazor(File.ReadAllText(Path.Combine(FrontendRoot(), source))))
        {
            var nullableButRequired = tool.Parameters.Where(p => p.Contains('?') && !p.EndsWith('=')).ToList();
            Assert.IsEmpty(nullableButRequired, $"{tool.Name} in {source}: give these nullable parameters a default (= null) so the model may omit them: {string.Join(", ", nullableButRequired)}");
        }

        foreach (var tool in CopilotPageToolCatalog.Create(page, new PageToolScript()))
        {
            var required = tool.JsonSchema.TryGetProperty("required", out var req) ? req.EnumerateArray().Select(r => r.GetString()!).ToHashSet() : [];
            var nullableButRequired = SchemaParameters(tool).Where(p => p.Contains('?') && required.Contains(p.Split(':')[0])).ToList();
            Assert.IsEmpty(nullableButRequired, $"{tool.Name}: schema still requires nullable parameters: {string.Join(", ", nullableButRequired)}");
        }
    }

    [TestMethod]
    public void SetNodeFilters_CanBeCalledWithAnySubsetOfItsFilters()
    {
        var script = new PageToolScript();
        var tool = CopilotPageToolCatalog.Create("knowledge_graph", script).Single(t => t.Name == "knowledge_graph_set_node_filters");

        Assert.IsFalse(tool.JsonSchema.TryGetProperty("required", out var required) && required.GetArrayLength() > 0, "no filter argument is required");

        // The call the model actually wants to make: only the filters it has values for.
        var result = tool.InvokeAsync(
                new AIFunctionArguments(
                    new Dictionary<string, object?>
                    {
                        ["type"] = "Starship",
                        ["yearFrom"] = -22,
                        ["yearTo"] = -19,
                    }
                )
            )
            .AsTask()
            .GetAwaiter()
            .GetResult();

        StringAssert.Contains(result?.ToString(), "type=Starship");
        StringAssert.Contains(result?.ToString(), "yearFrom=-22");
    }

    [TestMethod]
    public void Script_RecordsInvocationsAndHonoursPerCaseOverrides()
    {
        var script = new PageToolScript(new Dictionary<string, string> { ["knowledge_graph_list_nodes"] = "- #453271 · Tantive IV" });
        var tools = CopilotPageToolCatalog.Create("knowledge_graph", script).ToDictionary(t => t.Name);

        Assert.AreEqual("- #453271 · Tantive IV", script.Invoke("knowledge_graph_list_nodes", ("limit", 5)));
        Assert.AreEqual("Opened the detail page for Tantive IV (pageId 453271).", script.Invoke("knowledge_graph_open_node", ("pageId", 453271), ("name", "Tantive IV")));
        CollectionAssert.AreEqual(new[] { "knowledge_graph_list_nodes", "knowledge_graph_open_node" }, script.Invocations.Select(i => i.Name).ToArray());
        Assert.HasCount(7, tools);
    }

    // ── PageToolGuard (the Frontend's wrapper around every browser-side tool) ───────────────

    [TestMethod]
    public async Task Guard_MissingRequiredArgument_ReturnsACorrectiveResult_InsteadOfThrowing()
    {
        var selectEvent = CopilotPageToolCatalog.Create("timeline", new PageToolScript()).Single(t => t.Name == "timeline_select_event");

        // Unguarded, this is what ended a whole Copilot turn with "Unexpected error" in the browser.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await selectEvent.InvokeAsync(new AIFunctionArguments()));

        var guarded = (AIFunction)StarWarsData.Frontend.Services.PageToolGuard.Wrap([selectEvent]).Single();
        var result = (await guarded.InvokeAsync(new AIFunctionArguments()))?.ToString();

        StringAssert.Contains(result, "timeline_select_event did not run");
        StringAssert.Contains(result, "required parameter 'pageId'");
        StringAssert.Contains(result, "pageId (integer, required)");
        Assert.IsFalse(result!.Contains("(Parameter '"), "the .NET parameter-name suffix is noise for the model");
    }

    [TestMethod]
    public async Task Guard_WrongArgumentType_IsAlsoCorrective_AndAGoodCallPassesThrough()
    {
        var script = new PageToolScript();
        var guarded = StarWarsData.Frontend.Services.PageToolGuard.Wrap(CopilotPageToolCatalog.Create("knowledge_graph", script)).Cast<AIFunction>().ToDictionary(t => t.Name);
        var openNode = guarded["knowledge_graph_open_node"];

        var bad = (await openNode.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["pageId"] = JsonSerializer.SerializeToElement("not a number") })))?.ToString();
        StringAssert.Contains(bad, "knowledge_graph_open_node did not run");
        StringAssert.Contains(bad, "pageId (integer, required), name (string, optional)");
        Assert.IsEmpty(script.Invocations, "the page action must not run with unusable arguments");

        var good = (await openNode.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["pageId"] = 453271, ["name"] = "Tantive IV" })))?.ToString();
        Assert.AreEqual("Opened the detail page for Tantive IV (pageId 453271).", good);
    }

    [TestMethod]
    public void Guard_KeepsNameDescriptionAndSchema_AndDoesNotDoubleWrap()
    {
        var tools = CopilotPageToolCatalog.Create("galaxy_map", new PageToolScript());
        var wrapped = StarWarsData.Frontend.Services.PageToolGuard.Wrap(tools).Cast<AIFunction>().ToList();

        foreach (var (original, guarded) in tools.Zip(wrapped))
        {
            Assert.AreEqual(original.Name, guarded.Name);
            Assert.AreEqual(original.Description, guarded.Description);
            Assert.AreEqual(original.JsonSchema.GetRawText(), guarded.JsonSchema.GetRawText(), $"{original.Name}: the model must be offered the same schema");
        }
        var again = StarWarsData.Frontend.Services.PageToolGuard.Wrap(wrapped);
        Assert.IsTrue(again.Zip(wrapped).All(p => ReferenceEquals(p.First, p.Second)));
    }

    [TestMethod]
    public async Task Guard_AFailureInsideThePageAction_StillPropagates()
    {
        var broken = AIFunctionFactory.Create((int pageId) => pageId == 0 ? throw new InvalidOperationException("page state is broken") : "ok", "galaxy_map_navigate", "Navigate.");
        var guarded = (AIFunction)StarWarsData.Frontend.Services.PageToolGuard.Wrap([broken]).Single();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await guarded.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?> { ["pageId"] = 0 })));
    }

    // ── parsing ──────────────────────────────────────────────────────────────────────────

    static List<Declared> ParseRazor(string src)
    {
        var tools = new List<Declared>();
        foreach (Match m in CreateRegex().Matches(src))
        {
            var rest = src[(m.Index + m.Length)..];
            var name = NameRegex().Match(rest);
            Assert.IsTrue(name.Success, "AIFunctionFactory.Create without a name:/description: pair");
            var end = rest.IndexOf("\n        );", name.Index + name.Length, StringComparison.Ordinal);
            var description = string.Concat(LiteralRegex().Matches(rest[(name.Index + name.Length)..end]).Select(l => Regex.Unescape(l.Groups[1].Value)));
            var parameters = m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParameterSignature).ToList();
            tools.Add(new Declared(name.Groups[1].Value, description, parameters));
        }
        Assert.IsNotEmpty(tools, "no page tools found — did the registration pattern change?");
        return tools;
    }

    /// <summary>
    /// "int? pageId = null" → "pageId:integer?=" (the same shape <see cref="SchemaParameters"/> derives
    /// from the JSON schema). The trailing "=" marks an OPTIONAL parameter: a nullable parameter
    /// without a default is still listed under <c>required</c> in the schema, and a call that
    /// omits it fails argument binding and takes the whole Copilot turn with it.
    /// </summary>
    static string ParameterSignature(string declaration)
    {
        var hasDefault = declaration.Contains('=');
        var parts = declaration.Split('=')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var type = parts[0];
        var nullable = type.EndsWith('?');
        var json = type.TrimEnd('?') switch
        {
            "int" or "long" => "integer",
            "bool" => "boolean",
            "string" => "string",
            "string[]" => "array",
            var other => throw new AssertFailedException($"unmapped page-tool parameter type '{other}'"),
        };
        return $"{parts[^1]}:{json}{(nullable ? "?" : "")}{(hasDefault ? "=" : "")}";
    }

    static List<string> SchemaParameters(AIFunction tool)
    {
        var list = new List<string>();
        if (!tool.JsonSchema.TryGetProperty("properties", out var props))
            return list;
        var required = tool.JsonSchema.TryGetProperty("required", out var req) ? req.EnumerateArray().Select(r => r.GetString()!).ToHashSet() : [];
        foreach (var p in props.EnumerateObject())
        {
            var type = p.Value.GetProperty("type");
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()!).ToList() : [type.GetString()!];
            list.Add($"{p.Name}:{types.First(t => t != "null")}{(types.Contains("null") ? "?" : "")}{(required.Contains(p.Name) ? "" : "=")}");
        }
        return list;
    }

    static string Normalize(string text) => string.Join("\n", text.Split('\n').Select(l => l.Trim())).Trim();

    static string FrontendRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "StarWarsData.Frontend");
            if (Directory.Exists(candidate))
                return candidate;
        }
        Assert.Inconclusive("StarWarsData.Frontend sources not found next to the test project (running from published binaries?).");
        return "";
    }

    [GeneratedRegex(@"AIFunctionFactory\.Create\(\s*(?:async\s*)?\(([^)]*)\)\s*=>")]
    private static partial Regex CreateRegex();

    [GeneratedRegex(@"\n\s*name:\s*""([a-z0-9_]+)"",\s*\n\s*description:\s*")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial Regex LiteralRegex();

    [GeneratedRegex("const string ModelFacingDescription = \"\"\"\\s*\\n(.*?)\\n\\s*\"\"\";", RegexOptions.Singleline)]
    private static partial Regex RawStringRegex();
}
