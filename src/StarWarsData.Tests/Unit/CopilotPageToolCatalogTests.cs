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
        Assert.Contains("OpenWookieepediaArticleAsync(int? pageId, string? title, CancellationToken cancellationToken)", src);
        CollectionAssert.AreEqual(new[] { "pageId:integer?", "title:string?" }, SchemaParameters(tool));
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

    /// <summary>"int? pageId" → "pageId:integer?" (the same shape <see cref="SchemaParameters"/> derives from the JSON schema).</summary>
    static string ParameterSignature(string declaration)
    {
        var parts = declaration.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
        return $"{parts[^1]}:{json}{(nullable ? "?" : "")}";
    }

    static List<string> SchemaParameters(AIFunction tool)
    {
        var list = new List<string>();
        if (!tool.JsonSchema.TryGetProperty("properties", out var props))
            return list;
        foreach (var p in props.EnumerateObject())
        {
            var type = p.Value.GetProperty("type");
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()!).ToList() : [type.GetString()!];
            list.Add($"{p.Name}:{types.First(t => t != "null")}{(types.Contains("null") ? "?" : "")}");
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
