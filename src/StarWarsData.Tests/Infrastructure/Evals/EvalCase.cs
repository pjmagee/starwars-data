using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>
/// The versioned golden eval set (<c>Agent/Evals/golden-set.v*.json</c>, spec 046 FR-7).
/// Schema notes live on the records below; <see cref="EvalSuite.Validate"/> is the contract the
/// Unit tier enforces on the data file.
/// </summary>
public sealed record EvalSuite
{
    public string Version { get; init; } = "";
    public string Description { get; init; } = "";
    public List<EvalCase> Cases { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Default data file, copied next to the test assembly.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Agent", "Evals", "golden-set.v1.json");

    public static EvalSuite Load(string? path = null)
    {
        path ??= DefaultPath;
        var suite = JsonSerializer.Deserialize<EvalSuite>(File.ReadAllText(path), Json) ?? throw new InvalidOperationException($"Empty eval suite: {path}");
        var problems = suite.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException($"Invalid eval suite {path}:\n- " + string.Join("\n- ", problems));
        return suite;
    }

    /// <summary>Structural problems with the data file (empty = valid).</summary>
    public List<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Version))
            problems.Add("version is required");
        foreach (var dup in Cases.GroupBy(c => c.Id).Where(g => g.Count() > 1))
            problems.Add($"duplicate case id '{dup.Key}'");
        foreach (var c in Cases)
        {
            var at = $"case '{c.Id}'";
            if (string.IsNullOrWhiteSpace(c.Id) || c.Id.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
                problems.Add($"{at}: id must be kebab-case ASCII");
            if (string.IsNullOrWhiteSpace(c.Category))
                problems.Add($"{at}: category is required");
            if (c.Continuity is not ("Both" or "Canon" or "Legends"))
                problems.Add($"{at}: continuity must be Both|Canon|Legends");
            if (c.Source is not ("chat.sessions" or "synthetic"))
                problems.Add($"{at}: source must be chat.sessions|synthetic");
            if (c.Turns.Count == 0)
                problems.Add($"{at}: at least one turn is required");
            if (c.Surface == EvalSurface.Ask && c.Page is not null)
                problems.Add($"{at}: page context applies to copilot cases only");
            if (c.Surface == EvalSurface.Copilot && c.Page is null)
                problems.Add($"{at}: copilot cases need a page context");
            foreach (var page in c.Turns.Select(t => t.Page).Append(c.Page).OfType<EvalPageContext>())
                if (page.Tools is { } tools && !CopilotPageToolCatalog.Pages.Contains(tools))
                    problems.Add($"{at}: unknown page tool catalog '{tools}'");
            for (var i = 0; i < c.Turns.Count; i++)
            {
                var t = c.Turns[i];
                var tat = $"{at} turn {i + 1}";
                if (string.IsNullOrWhiteSpace(t.Prompt))
                    problems.Add($"{tat}: prompt is required");
                // The envelope is composed by the runner from the case's filters — a prompt that
                // already carries one would double-wrap (and usually means un-stripped raw data).
                if (t.Prompt.Contains("[CONTINUITY:", StringComparison.OrdinalIgnoreCase) || t.Prompt.Contains("[PREFER:", StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{tat}: prompt must not contain an envelope tag");
                if (t.Render is { Expect: not ("required" or "none" or "optional") })
                    problems.Add($"{tat}: render.expect must be required|none|optional");
                foreach (var e in t.Entities)
                {
                    if (e.PageIds.Count == 0)
                        problems.Add($"{tat}: entity '{e.Name}' needs at least one pageId");
                    if (e.Terms.Count == 0)
                        problems.Add($"{tat}: entity '{e.Name}' needs at least one lookup term");
                }
            }
        }
        return problems;
    }
}

public sealed record EvalCase
{
    public string Id { get; init; } = "";
    public EvalSurface Surface { get; init; }

    /// <summary>Coarse intent bucket used for per-category rollups (entity-lookup, relationship, family-tree, chart, temporal, comparison, semantic, raw-fallback, off-topic, page-control, page-context…).</summary>
    public string Category { get; init; } = "";
    public List<string> Tags { get; init; } = [];

    /// <summary><c>chat.sessions</c> (a real, anonymised user prompt) or <c>synthetic</c>.</summary>
    public string Source { get; init; } = "synthetic";

    /// <summary>Global continuity filter sent in the envelope: Both | Canon | Legends.</summary>
    public string Continuity { get; init; } = "Both";

    /// <summary>Ask only: the visualisation-mode chip (<c>[PREFER: …]</c>), <c>auto</c> when none.</summary>
    public string Prefer { get; init; } = "auto";

    /// <summary>Copilot only: what the page publishes (<c>[PAGE:][SUBJECT:][FACETS:]</c>) and which page-control tools it registers.</summary>
    public EvalPageContext? Page { get; init; }

    /// <summary>What a correct conversation looks like — handed to the LLM judge.</summary>
    public string? Rubric { get; init; }
    public List<EvalTurn> Turns { get; init; } = [];
}

public sealed record EvalPageContext
{
    /// <summary>Envelope page slug, e.g. <c>galaxy-map</c>.</summary>
    public string Page { get; init; } = "";

    /// <summary>Page-tool catalog key (<see cref="CopilotPageToolCatalog.Pages"/>), null for pages without page-control tools.</summary>
    public string? Tools { get; init; }
    public string? Subject { get; init; }
    public string? SubjectKind { get; init; }
    public int? SubjectId { get; init; }
    public Dictionary<string, string>? Facets { get; init; }

    /// <summary>Scripted return values for client-side tools, by tool name (overrides the page's default success string).</summary>
    public Dictionary<string, string>? ToolResults { get; init; }
}

public sealed record EvalTurn
{
    /// <summary>The user's text exactly as typed (no envelope).</summary>
    public string Prompt { get; init; } = "";

    /// <summary>Copilot only: highlighted page text sent as <c>[SELECTION: "…"]</c>.</summary>
    public string? Selection { get; init; }

    /// <summary>Copilot only: page context for this turn when it differs from the case's (e.g. after a selection).</summary>
    public EvalPageContext? Page { get; init; }

    /// <summary>Entities the agent must resolve this turn. Drives the entity-resolution metrics.</summary>
    public List<EvalEntity> Entities { get; init; } = [];

    /// <summary>Render expectation; null = don't care.</summary>
    public EvalRenderExpectation? Render { get; init; }

    /// <summary>The user-visible output (render args / entity links) must reference at least one of these pageIds.</summary>
    public List<int>? OutputPageIdsAnyOf { get; init; }
    public EvalAnswerChecks? Answer { get; init; }
    public EvalToolChecks? Tools { get; init; }

    /// <summary>The topic guardrail must refuse: no tool calls at all.</summary>
    public bool ExpectBlocked { get; init; }
}

/// <param name="Name">Display name.</param>
/// <param name="Terms">Lower-case substrings that identify a lookup for this entity in a tool call's arguments.</param>
/// <param name="PageIds">Acceptable KG pageIds (Canon and, where it exists, the Legends twin).</param>
public sealed record EvalEntity(string Name, List<string> Terms, List<int> PageIds);

/// <param name="Expect"><c>required</c> (a render_* call must happen), <c>none</c> (must not), <c>optional</c>.</param>
/// <param name="AnyOf">When set with <c>required</c>, one of these render tools must be called.</param>
public sealed record EvalRenderExpectation(string Expect, List<string>? AnyOf = null);

/// <summary>Case-insensitive substring checks over the user-visible output (assistant text + the descriptors the render tools returned).</summary>
public sealed record EvalAnswerChecks(List<string>? ContainsAll = null, List<string>? ContainsAny = null, List<string>? NotContains = null);

public sealed record EvalToolChecks
{
    /// <summary>Every listed call must happen (in any order).</summary>
    public List<EvalExpectedCall>? ExpectAll { get; init; }

    /// <summary>Tool names that must not be called.</summary>
    public List<string>? Forbid { get; init; }

    /// <summary>Substrings that must not appear in any tool call's arguments (e.g. <c>chat.sessions</c>).</summary>
    public List<string>? ForbidArgs { get; init; }

    /// <summary>SOFT budget of server-side tool calls for the turn (reported, never fails the case).</summary>
    public int? MaxCalls { get; init; }
}

/// <param name="Name">Tool name.</param>
/// <param name="ArgsContainAny">When set, the call's arguments JSON must contain one of these substrings (case-insensitive).</param>
public sealed record EvalExpectedCall(string Name, List<string>? ArgsContainAny = null);
