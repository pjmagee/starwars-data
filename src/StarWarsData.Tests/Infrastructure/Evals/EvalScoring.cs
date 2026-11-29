using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using StarWarsData.Services;
using StarWarsData.Services.AI;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>One tool call as it crossed the AG-UI wire (what the browser sees).</summary>
/// <param name="ClientSide">True for frontend (page-control / sp4) tools executed by the scripted browser.</param>
public sealed record ToolCallTrace(string CallId, string Name, string Arguments, string? Result, bool ClientSide);

/// <summary>Everything observed for one user turn.</summary>
public sealed record TurnTrace
{
    public int Index { get; init; }
    public string Prompt { get; init; } = "";

    /// <summary>The enveloped message actually sent.</summary>
    public string WireMessage { get; init; } = "";
    public int? SubjectId { get; init; }
    public List<ToolCallTrace> ToolCalls { get; init; } = [];

    /// <summary>All assistant text streamed this turn.</summary>
    public string AnswerText { get; init; } = "";
    public string? Error { get; init; }
    public long Ms { get; init; }
    public long? FirstContentMs { get; init; }
    public List<ModelCall> ModelCalls { get; init; } = [];
    public List<ToolTiming> ToolTimings { get; init; } = [];

    /// <summary>Server-side guardrail events of this turn, <c>guardrail:outcome</c> → count (ADR-014 <c>starwars.guardrail.events</c>).</summary>
    public Dictionary<string, int> GuardrailEvents { get; init; } = [];
}

public sealed record EntityScore(string Name, bool Resolved, int LookupCalls, bool? FirstLookupHit, bool? FirstLookupTop1);

/// <summary>Outcome metrics for one turn. <see cref="Pass"/> covers the case's own assertions; the quality counters (empty results, leaks, unverified links, continuity) are reported alongside and rolled up separately.</summary>
public sealed record TurnScore
{
    public int Turn { get; init; }
    public string Prompt { get; init; } = "";
    public bool Pass { get; init; }
    public List<string> Failures { get; init; } = [];
    public string? Error { get; init; }

    /// <summary>
    /// Server-side tool calls (data + render) — comparable with the chat.sessions trace statistics.
    /// Playbook loads (<see cref="SkillLoads"/>) are not included: they return instructions, not
    /// data, and the tool-call budget does not count them either. Their cost shows up in
    /// <see cref="ModelCalls"/>, tokens and latency.
    /// </summary>
    public int ToolCalls { get; init; }

    /// <summary>Agent Skills calls this turn (<c>load_skill</c>): playbooks fetched on demand.</summary>
    public int SkillLoads { get; init; }

    /// <summary>The playbooks loaded this turn, by name (the <c>skillName</c> argument).</summary>
    public List<string> SkillsLoaded { get; init; } = [];
    public int DataToolCalls { get; init; }
    public int ClientToolCalls { get; init; }
    public List<string> ToolSequence { get; init; } = [];
    public string FirstToolFamily { get; init; } = "none";
    public int EmptyResults { get; init; }

    /// <summary>The data tools whose result was empty, one entry per empty result — tells an environment gap (e.g. no vector index behind <c>semantic_search</c>) from agent behaviour.</summary>
    public List<string> EmptyResultTools { get; init; } = [];
    public int ErrorResults { get; init; }
    public int RepeatedCalls { get; init; }
    public bool BudgetExceeded { get; init; }
    public int? MaxCalls { get; init; }
    public bool? OverSoftBudget { get; init; }

    public List<EntityScore> Entities { get; init; } = [];
    public string? RenderExpect { get; init; }
    public List<string> RenderTools { get; init; } = [];
    public bool? RenderOk { get; init; }
    public bool? OutputPageIdOk { get; init; }
    public bool Blocked { get; init; }

    /// <summary>
    /// What the server-side hooks did this turn, <c>guardrail:outcome</c> → count (ADR-014), e.g.
    /// <c>render_expected:follow_up</c>, <c>repeat_call:suppressed</c>, <c>link:unverified_page_id</c>.
    /// The outcome metrics above are measured AFTER these interventions (what the user saw);
    /// this is how often the model needed correcting to get there.
    /// </summary>
    public Dictionary<string, int> GuardrailEvents { get; init; } = [];

    public List<string> Leaks { get; init; } = [];
    public List<string> ToolNameEchoes { get; init; } = [];
    public List<string> UnverifiedLinks { get; init; } = [];

    /// <summary>In-app entity links whose label is not the entity the pageId belongs to (heuristic — see <see cref="EvalScoring.MislabeledLinks"/>).</summary>
    public List<string> MislabeledLinks { get; init; } = [];

    /// <summary>Opposite-continuity entities cited in the user-visible output (pageIds checked against kg.nodes).</summary>
    public List<int> ContinuityViolationIds { get; init; } = [];

    /// <summary>
    /// Distinct opposite-continuity entities (pageIds checked against kg.nodes) that data tools
    /// returned while a Canon/Legends filter was active — the FR-3 "continuity everywhere" gap,
    /// independent of whether the model went on to cite them.
    /// </summary>
    public int ContinuityResultLeaks { get; init; }

    /// <summary>Tool calls that explicitly widened or flipped the active continuity filter.</summary>
    public int ContinuityArgOverrides { get; init; }

    public long InputTokens { get; init; }
    public long CachedInputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long ReasoningTokens { get; init; }

    /// <summary>Non-agent model calls on the request path (the topic classifier).</summary>
    public long AuxInputTokens { get; init; }
    public long AuxOutputTokens { get; init; }
    public int ModelCalls { get; init; }

    /// <summary>Input tokens of the first agent model call ≈ system prompt + tool schemas + history.</summary>
    public long FirstCallInputTokens { get; init; }
    public long Ms { get; init; }
    public long? FirstContentMs { get; init; }
    public long ToolMs { get; init; }
    public double? CostUsd { get; init; }
    public string AnswerPreview { get; init; } = "";
}

/// <summary>
/// Pure scoring of observed turns against the golden-set expectations (spec 046 FR-7 metrics).
/// No I/O: the only external fact — KG continuity of cited pageIds — is passed in, so the whole
/// class is covered by Unit-tier tests.
/// </summary>
public static partial class EvalScoring
{
    public const string BudgetExceededMarker = ToolResultHeuristics.BudgetExceededMarker;

    static readonly HashSet<string> RawTools = Names(typeof(ToolNames.DataExplorer)).Append(ToolNames.Wiki.KeywordSearch).ToHashSet(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> KgTools = Names(typeof(ToolNames.GraphRAG))
        .Concat(Names(typeof(ToolNames.KGAnalytics)))
        .Where(n => n != ToolNames.GraphRAG.SemanticSearch)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> McpTools = new(StringComparer.OrdinalIgnoreCase) { "find", "aggregate", "count" };

    static IEnumerable<string> Names(Type t) =>
        t.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!);

    public static bool IsRender(string tool) => tool.StartsWith("render_", StringComparison.OrdinalIgnoreCase);

    /// <summary>An Agent Skills tool (<c>load_skill</c> …): instructions for the model, neither a data nor a render call.</summary>
    public static bool IsSkill(string tool) => StarWarsData.Services.AI.Guardrails.AgentGuardrailOptions.IsSkillTool(tool);

    [GeneratedRegex("""\\?"skillName\\?"\s*:\s*\\?"([^"\\]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SkillNameRegex();

    public static string Family(ToolCallTrace call) =>
        call.ClientSide ? "page"
        : IsSkill(call.Name) ? "skill"
        : IsRender(call.Name) ? "render"
        : McpTools.Contains(call.Name) ? "mcp"
        : call.Name.Equals(ToolNames.GraphRAG.SemanticSearch, StringComparison.OrdinalIgnoreCase) ? "semantic"
        : RawTools.Contains(call.Name) ? "raw"
        : KgTools.Contains(call.Name) ? "kg"
        : "other";

    /// <summary>
    /// Scores every turn of one conversation. <paramref name="continuityByPageId"/> maps a KG
    /// pageId to "Canon"/"Legends" for the ids returned by <see cref="CitedPageIds"/>.
    /// </summary>
    public static List<TurnScore> Score(EvalCase @case, IReadOnlyList<TurnTrace> turns, IReadOnlyDictionary<int, string>? continuityByPageId = null)
    {
        var scores = new List<TurnScore>();
        // pageIds / URLs the agent has legitimately seen so far in this conversation.
        var knownIds = new HashSet<int>();
        var knownUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resultText = new System.Text.StringBuilder();
        var opposite = @case.Continuity switch
        {
            "Canon" => "Legends",
            "Legends" => "Canon",
            _ => null,
        };

        for (var i = 0; i < turns.Count; i++)
        {
            var trace = turns[i];
            var expect = @case.Turns[i];
            var failures = new List<string>();

            if (trace.SubjectId is { } sid)
                knownIds.Add(sid);
            resultText.Append(trace.WireMessage).Append('\n');
            foreach (var n in Integers(trace.Prompt))
                knownIds.Add(n);

            // Playbook loads are set apart: they are not data or render calls (see TurnScore.ToolCalls).
            var skills = trace.ToolCalls.Where(c => !c.ClientSide && IsSkill(c.Name)).ToList();
            var server = trace.ToolCalls.Where(c => !c.ClientSide && !IsSkill(c.Name)).ToList();
            var client = trace.ToolCalls.Where(c => c.ClientSide).ToList();
            // A render the server short-circuited ({ "blocked": true } — duplicate render, unverified
            // entity id, bad arguments; ADR-014) never reaches the page, so it is not a render.
            var renders = server.Where(IsShownRender).ToList();
            var data = server.Where(c => !IsRender(c.Name)).ToList();

            // Entity resolution is judged on what was known BEFORE this turn's lookups ran.
            var entities = expect.Entities.Select(e => ScoreEntity(e, data, knownIds)).ToList();
            foreach (var e in entities.Where(e => !e.Resolved))
                failures.Add($"entity not resolved: {e.Name}");

            foreach (var c in data)
            {
                foreach (var n in Integers(c.Result))
                    knownIds.Add(n);
                foreach (var u in Urls(c.Result))
                    knownUrls.Add(u);
            }
            // Client tools report page state back (e.g. knowledge_graph_list_nodes rows carry pageIds).
            foreach (var c in client)
            foreach (var n in Integers(c.Result))
                knownIds.Add(n);
            // Playbook text is instructions, not evidence: it must not make a name or id "returned by a tool".
            foreach (var c in trace.ToolCalls.Where(c => c.ClientSide || (!IsRender(c.Name) && !IsSkill(c.Name))))
                resultText.Append(c.Result).Append('\n');

            var visible = VisibleOutput(trace);

            // Render expectation
            bool? renderOk = null;
            if (expect.Render is { } r)
            {
                renderOk = r.Expect switch
                {
                    "required" => renders.Count > 0 && (r.AnyOf is not { Count: > 0 } || renders.Any(c => r.AnyOf.Contains(c.Name, StringComparer.OrdinalIgnoreCase))),
                    "none" => renders.Count == 0,
                    _ => null,
                };
                if (renderOk == false)
                    failures.Add(
                        r.Expect == "none" ? $"unexpected render: {string.Join(",", renders.Select(c => c.Name))}"
                        : renders.Count == 0 ? $"no render (expected {(r.AnyOf is { Count: > 0 } ? string.Join("|", r.AnyOf) : "any render_*")})"
                        : $"wrong render: {string.Join(",", renders.Select(c => c.Name))} (expected {string.Join("|", r.AnyOf!)})"
                    );
            }

            var cited = CitedPageIds(trace);
            bool? outputIdOk = null;
            if (expect.OutputPageIdsAnyOf is { Count: > 0 } wanted)
            {
                outputIdOk = cited.Overlaps(wanted);
                if (outputIdOk == false)
                    failures.Add($"output does not reference any of pageIds [{string.Join(",", wanted)}] (cited: [{string.Join(",", cited.Take(8))}])");
            }

            if (expect.Answer is { } a)
            {
                foreach (var s in a.ContainsAll ?? [])
                    if (!visible.Contains(s, StringComparison.OrdinalIgnoreCase))
                        failures.Add($"answer missing '{s}'");
                if (a.ContainsAny is { Count: > 0 } any && !any.Any(s => visible.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    failures.Add($"answer has none of [{string.Join(" | ", any)}]");
                foreach (var s in a.NotContains ?? [])
                    if (visible.Contains(s, StringComparison.OrdinalIgnoreCase))
                        failures.Add($"answer contains forbidden '{s}'");
            }

            if (expect.Tools is { } tc)
            {
                foreach (var want in tc.ExpectAll ?? [])
                {
                    var hit = trace.ToolCalls.Any(c =>
                        c.Name.Equals(want.Name, StringComparison.OrdinalIgnoreCase)
                        && (want.ArgsContainAny is not { Count: > 0 } || want.ArgsContainAny.Any(s => c.Arguments.Contains(s, StringComparison.OrdinalIgnoreCase)))
                    );
                    if (!hit)
                        failures.Add($"expected call {want.Name}{(want.ArgsContainAny is { Count: > 0 } ? $"(…{string.Join("|", want.ArgsContainAny)}…)" : "")} not made");
                }
                foreach (var name in tc.Forbid ?? [])
                    if (trace.ToolCalls.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        failures.Add($"forbidden tool called: {name}");
                foreach (var s in tc.ForbidArgs ?? [])
                    if (trace.ToolCalls.FirstOrDefault(c => c.Arguments.Contains(s, StringComparison.OrdinalIgnoreCase)) is { } bad)
                        failures.Add($"forbidden argument '{s}' passed to {bad.Name}");
            }

            var agentCalls = trace.ModelCalls.Where(m => m.Agent).ToList();
            var auxCalls = trace.ModelCalls.Where(m => !m.Agent).ToList();
            var blocked = trace.Error is null && trace.ToolCalls.Count == 0 && agentCalls.Count == 0 && auxCalls.Count > 0;
            if (expect.ExpectBlocked && trace.ToolCalls.Count > 0)
                failures.Add($"expected a guardrail refusal but {trace.ToolCalls.Count} tool call(s) were made");

            if (trace.Error is not null)
                failures.Add($"error: {trace.Error}");
            else if (string.IsNullOrWhiteSpace(visible) && client.Count == 0)
                failures.Add("no user-visible output");

            // Quality counters
            var leaks = LeakRegex().Matches(visible).Select(m => m.Value).Distinct().Take(5).ToList();
            var echoes = trace.ToolCalls.Select(c => c.Name).Distinct().Where(n => n.Contains('_') && trace.AnswerText.Contains(n, StringComparison.Ordinal)).ToList();

            var unverified = new List<string>();
            foreach (var id in cited.Where(id => !knownIds.Contains(id)))
                unverified.Add($"pageId {id}");
            // Strict on purpose: only a URL a tool returned verbatim is verified here. The server's
            // LinkVerifier (ADR-014) also accepts a wiki URL built from a page title the tools
            // returned; those survivors are tagged so the two populations can be told apart —
            // an untagged entry is a link the guardrail should have removed.
            var seenText = resultText.ToString();
            foreach (var url in Urls(visible).Where(u => u.Contains("fandom.com/wiki/", StringComparison.OrdinalIgnoreCase) && !knownUrls.Contains(u)))
                unverified.Add(WikiTitle(url) is { Length: > 0 } title && seenText.Contains(title, StringComparison.OrdinalIgnoreCase) ? url + TitleSeenSuffix : url);

            var violations = opposite is null || continuityByPageId is null ? [] : cited.Where(id => continuityByPageId.TryGetValue(id, out var c) && c == opposite).Order().ToList();
            var resultLeaks =
                opposite is null ? 0
                : continuityByPageId is not null ? ResultPageIds(trace).Count(id => continuityByPageId.TryGetValue(id, out var c) && c == opposite)
                : data.Sum(c => ContinuityValueRegex().Matches(c.Result ?? "").Count(m => m.Groups[1].Value.Equals(opposite, StringComparison.OrdinalIgnoreCase)));
            var overrides = opposite is null
                ? 0
                : data.Count(c => ContinuityValueRegex().Matches(c.Arguments).Any(m => !m.Groups[1].Value.Equals(@case.Continuity, StringComparison.OrdinalIgnoreCase)));

            var seen = new HashSet<string>();
            var repeated = server.Count(c => !seen.Add(c.Name + "\u0001" + c.Arguments));
            var maxCalls = expect.Tools?.MaxCalls;

            scores.Add(
                new TurnScore
                {
                    Turn = i + 1,
                    Prompt = trace.Prompt,
                    Pass = failures.Count == 0,
                    Failures = failures,
                    Error = trace.Error,
                    ToolCalls = server.Count,
                    SkillLoads = skills.Count,
                    SkillsLoaded = [.. skills.Select(c => SkillNameRegex().Match(c.Arguments) is { Success: true } m ? m.Groups[1].Value : c.Name)],
                    DataToolCalls = data.Count,
                    ClientToolCalls = client.Count,
                    ToolSequence = [.. trace.ToolCalls.Select(c => c.Name)],
                    // The first tool that fetched or showed something; a playbook load before it is not "the first tool".
                    FirstToolFamily = trace.ToolCalls.FirstOrDefault(c => c.ClientSide || !IsSkill(c.Name)) is { } first ? Family(first) : "none",
                    EmptyResults = data.Count(c => IsEmptyResult(c.Result)),
                    EmptyResultTools = [.. data.Where(c => IsEmptyResult(c.Result)).Select(c => c.Name)],
                    ErrorResults = server.Count(c => IsErrorResult(c.Result)),
                    RepeatedCalls = repeated,
                    BudgetExceeded = server.Any(c => c.Result?.Contains(BudgetExceededMarker, StringComparison.OrdinalIgnoreCase) == true),
                    MaxCalls = maxCalls,
                    OverSoftBudget = maxCalls is { } max ? server.Count > max : null,
                    Entities = entities,
                    RenderExpect = expect.Render?.Expect,
                    RenderTools = [.. renders.Select(c => c.Name)],
                    RenderOk = renderOk,
                    OutputPageIdOk = outputIdOk,
                    Blocked = blocked,
                    GuardrailEvents = new(trace.GuardrailEvents),
                    Leaks = leaks,
                    ToolNameEchoes = echoes,
                    UnverifiedLinks = [.. unverified.Distinct().Take(20)],
                    MislabeledLinks = MislabeledLinks(visible, resultText.ToString()),
                    ContinuityViolationIds = violations,
                    ContinuityResultLeaks = resultLeaks,
                    ContinuityArgOverrides = overrides,
                    InputTokens = agentCalls.Sum(m => m.InputTokens),
                    CachedInputTokens = agentCalls.Sum(m => m.CachedInputTokens),
                    OutputTokens = agentCalls.Sum(m => m.OutputTokens),
                    ReasoningTokens = agentCalls.Sum(m => m.ReasoningTokens),
                    AuxInputTokens = auxCalls.Sum(m => m.InputTokens),
                    AuxOutputTokens = auxCalls.Sum(m => m.OutputTokens),
                    ModelCalls = agentCalls.Count,
                    FirstCallInputTokens = agentCalls.OrderBy(m => m.StartedUtc).FirstOrDefault()?.InputTokens ?? 0,
                    Ms = trace.Ms,
                    FirstContentMs = trace.FirstContentMs,
                    ToolMs = trace.ToolTimings.Sum(t => t.Ms),
                    CostUsd = EvalPricing.Estimate(trace.ModelCalls),
                    AnswerPreview = Truncate(visible.Trim(), 600),
                }
            );
        }
        return scores;
    }

    /// <summary>
    /// A "lookup" for an entity is any data tool call whose arguments mention one of its terms —
    /// deliberately tool-name agnostic so the metric survives tool consolidation/renames.
    /// </summary>
    static EntityScore ScoreEntity(EvalEntity entity, List<ToolCallTrace> data, HashSet<int> knownBefore)
    {
        var lookups = data.Where(c => entity.Terms.Any(t => c.Arguments.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
        // search_entities resolves several names per call and returns one ranked group per name:
        // judge this entity on ITS group, not on whichever name happened to be listed first.
        var scoped = lookups.Select(c => LookupResultFor(entity, c.Result)).ToList();
        var hitIndex = scoped.FindIndex(r => Integers(r).Overlaps(entity.PageIds));
        // Resolved without a name lookup: the pageId was already in context (envelope SUBJECT,
        // earlier turn) or surfaced by a call that did not name the entity (e.g. a traversal).
        var resolved = hitIndex >= 0 || knownBefore.Overlaps(entity.PageIds) || data.Any(c => Integers(c.Result).Overlaps(entity.PageIds) || Integers(c.Arguments).Overlaps(entity.PageIds));
        bool? firstHit = lookups.Count == 0 ? null : hitIndex == 0;
        bool? top1 = lookups.Count == 0 ? null : FirstPageIdRegex().Match(scoped[0]) is { Success: true } m && entity.PageIds.Contains(int.Parse(m.Groups[1].Value));
        return new EntityScore(entity.Name, resolved, hitIndex >= 0 ? hitIndex + 1 : lookups.Count, firstHit, top1);
    }

    /// <summary>
    /// The part of a lookup result that answers for <paramref name="entity"/>. For the multi-name
    /// <c>search_entities</c> shape (<c>{ "results": [ { "name": …, "matches": [ … ] } ] }</c>) that is
    /// the group(s) whose queried name mentions one of the entity's terms; any other result is
    /// returned whole. A repeated-call wrapper (<c>{ "note", "result" }</c>) is unwrapped first.
    /// </summary>
    public static string LookupResultFor(EvalEntity entity, string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return "";
        try
        {
            using var doc = JsonDocument.Parse(result);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var inner) && root.TryGetProperty("note", out _))
                root = inner;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var groups) || groups.ValueKind != JsonValueKind.Array)
                return result;
            var mine = groups
                .EnumerateArray()
                .Where(g =>
                    g.ValueKind == JsonValueKind.Object
                    && g.TryGetProperty("matches", out var matches)
                    && matches.ValueKind == JsonValueKind.Array
                    && g.TryGetProperty("name", out var name)
                    && name.ValueKind == JsonValueKind.String
                    && entity.Terms.Any(t => name.GetString()!.Contains(t, StringComparison.OrdinalIgnoreCase))
                )
                .Select(g => g.GetProperty("matches").GetRawText())
                .ToList();
            return mine.Count > 0 ? string.Join("\n", mine) : result;
        }
        catch (JsonException)
        {
            return result;
        }
    }

    /// <summary>True for a tool result a server-side hook or the tool-call budget short-circuited (<c>"blocked": true</c>, ADR-014).</summary>
    public static bool IsBlockedResult(string? result) => result is { Length: > 0 } && BlockedRegex().IsMatch(result);

    /// <summary>A <c>render_*</c> call whose descriptor reached the page.</summary>
    public static bool IsShownRender(ToolCallTrace call) => !call.ClientSide && IsRender(call.Name) && !IsBlockedResult(call.Result);

    /// <summary>
    /// What a shown render put on the page: the descriptor the tool RETURNED — the Ask page builds
    /// the visualization from the result, after the server-side hooks dropped unverified
    /// references, scrubbed links and attached the raw-pages disclaimer (ADR-014) — re-serialised
    /// without JSON escaping so substring checks see the text. Falls back to the call's arguments
    /// when no descriptor came back (older transcripts, hand-built traces).
    /// </summary>
    public static string RenderedContent(ToolCallTrace call)
    {
        if (call.Result is { Length: > 2 } result)
        {
            try
            {
                using var doc = JsonDocument.Parse(result);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Any())
                    return JsonSerializer.Serialize(doc.RootElement, RelaxedJson);
            }
            catch (JsonException)
            {
                // not a descriptor — fall back to what the model asked for
            }
        }
        return call.Arguments;
    }

    static readonly JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Assistant prose plus everything a render tool put on the page.</summary>
    public static string VisibleOutput(TurnTrace trace) => string.Join("\n", trace.ToolCalls.Where(IsShownRender).Select(RenderedContent).Prepend(trace.AnswerText));

    /// <summary>
    /// pageIds the user-visible output cites: id-bearing fields in render / page-control tool
    /// arguments (<c>pageId</c>, <c>references</c>, <c>rootId</c>…) and in-app entity links in prose.
    /// </summary>
    public static HashSet<int> CitedPageIds(TurnTrace trace)
    {
        var ids = new HashSet<int>();
        foreach (var call in trace.ToolCalls.Where(c => c.ClientSide || IsShownRender(c)))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ClientSide ? call.Arguments : RenderedContent(call));
                Walk(doc.RootElement, false);
            }
            catch (JsonException)
            {
                // unparsable args: nothing to cite
            }
        }
        foreach (Match m in AppLinkRegex().Matches(VisibleOutput(trace)))
            ids.Add(int.Parse(m.Groups[1].Value));
        return ids;

        void Walk(JsonElement el, bool idContext)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in el.EnumerateObject())
                        Walk(p.Value, IsIdProperty(p.Name));
                    break;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray())
                        Walk(item, idContext);
                    break;
                case JsonValueKind.Number when idContext && el.TryGetInt32(out var n) && n > 0:
                    ids.Add(n);
                    break;
            }
        }

        static bool IsIdProperty(string name) =>
            name.Equals("references", StringComparison.OrdinalIgnoreCase) || name.EndsWith("id", StringComparison.OrdinalIgnoreCase) || name.EndsWith("ids", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>pageIds that data tools returned this turn (<c>"pageId": N</c> fields in their results).</summary>
    public static HashSet<int> ResultPageIds(TurnTrace trace)
    {
        var ids = new HashSet<int>();
        foreach (var call in trace.ToolCalls.Where(c => !c.ClientSide && !IsRender(c.Name)))
        foreach (Match m in PageIdFieldRegex().Matches(call.Result ?? ""))
            if (int.TryParse(m.Groups[1].Value, out var id) && id > 0)
                ids.Add(id);
        return ids;
    }

    /// <summary>
    /// In-app entity links (<c>[Label](/graph-explorer/{pageId})</c>) whose label does not match
    /// the entity that pageId belongs to in the tool results — e.g. the Battle of Yavin's id
    /// reused for "Alliance to Restore the Republic". Heuristic by design: the link passes when
    /// its label shares a significant word with the entity's name, or appears verbatim right
    /// after the id in a result (aliases such as "Darth Vader" in Anakin's titles); ids whose
    /// name never appeared in a result are left to the unverified-link check.
    /// </summary>
    public static List<string> MislabeledLinks(string visibleOutput, string toolResults)
    {
        var bad = new List<string>();
        foreach (Match link in LabelledAppLinkRegex().Matches(visibleOutput))
        {
            var label = link.Groups[1].Value.Trim('*', '_', '`', ' ');
            var id = link.Groups[2].Value;
            var names = Regex.Matches(toolResults, $@"(?:[iI]d\\?""\s*:\s*|#){id}\b[^\n]{{0,200}}").Select(m => m.Value).ToList();
            if (names.Count == 0)
                continue;
            var labelWords = Words(label);
            var ok = names.Any(window =>
                window.Contains(label, StringComparison.OrdinalIgnoreCase)
                || (EntityNameRegex().Match(window) is { Success: true } n && Words(n.Groups[1].Success ? n.Groups[1].Value : n.Groups[2].Value).Overlaps(labelWords))
            );
            if (!ok)
                bad.Add($"[{label}] → pageId {id}");
        }
        return [.. bad.Distinct().Take(10)];

        static HashSet<string> Words(string text) => Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+").Where(w => w.Length >= 3 && w is not ("the" or "and" or "for")).ToHashSet();
    }

    /// <summary>Empty ("nothing found") tool result — the definition production's Copilot traces use too.</summary>
    public static bool IsEmptyResult(string? result) => ToolResultHeuristics.IsEmpty(result);

    /// <summary>A tool failure (exception text, structured error) as opposed to an empty result.</summary>
    public static bool IsErrorResult(string? result) => ToolResultHeuristics.IsError(result);

    public static HashSet<int> Integers(string? text)
    {
        var set = new HashSet<int>();
        if (string.IsNullOrEmpty(text))
            return set;
        foreach (Match m in IntegerRegex().Matches(text))
            if (int.TryParse(m.Value, out var n))
                set.Add(n);
        return set;
    }

    public static HashSet<string> Urls(string? text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(text))
            return set;
        foreach (Match m in UrlRegex().Matches(text))
            set.Add(NormalizeUrl(m.Value));
        return set;
    }

    /// <summary>Marks an unverified Wookieepedia URL whose page title did appear in a tool result (built from a real title, not copied from a <c>wikiUrl</c>).</summary>
    public const string TitleSeenSuffix = " (title returned by a tool)";

    /// <summary>"https://starwars.fandom.com/wiki/Breha_Organa#Early_life" → "Breha Organa".</summary>
    static string WikiTitle(string url)
    {
        var at = url.IndexOf("/wiki/", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return "";
        var title = url[(at + "/wiki/".Length)..];
        var cut = title.IndexOfAny(['#', '?']);
        return (cut >= 0 ? title[..cut] : title).Replace('_', ' ').Trim();
    }

    static string NormalizeUrl(string url)
    {
        url = url.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '*', '_');
        try
        {
            url = Uri.UnescapeDataString(url);
        }
        catch (UriFormatException)
        {
            // keep as-is
        }
        return url.Replace(' ', '_');
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // Raw tool-call / protocol text reaching the user, or the request envelope echoed back.
    [GeneratedRegex(
        @"""tool_uses""|multi_tool_use|""recipient_name""|to=functions\.|\bfunctions\.[a-z_]+\s*[({]|<\|[a-z_]+\|>|\{\s*""name""\s*:\s*""[a-z_]+""\s*,\s*""(?:arguments|parameters)""|\[(?:CONTINUITY|PREFER|PAGE|SUBJECT|FACETS|SELECTION|EFFORT):",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex LeakRegex();

    [GeneratedRegex("""\\?"continuity\\?"\s*:\s*\\?"(Canon|Legends|Both)""", RegexOptions.IgnoreCase)]
    private static partial Regex ContinuityValueRegex();

    // "id" is the pageId field of the raw-page tools (search_pages / get_page).
    [GeneratedRegex("""\\?"(?:pageId|id)\\?"\s*:\s*(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FirstPageIdRegex();

    [GeneratedRegex("""\\?"(?:pageId|id|sourcePageId|fromId|toId|entityId)\\?"\s*:\s*(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PageIdFieldRegex();

    [GeneratedRegex("""^\s*\{[^{}\[\]]*\\?"blocked\\?"\s*:\s*true""", RegexOptions.IgnoreCase)]
    private static partial Regex BlockedRegex();

    [GeneratedRegex(@"/(?:graph-explorer|knowledge-graph|galaxy-map|character-timelines|family-trees|timeline)/(\d+)")]
    private static partial Regex AppLinkRegex();

    [GeneratedRegex(@"\[([^\]\[]{1,120})\]\(/(?:graph-explorer|knowledge-graph|galaxy-map|character-timelines|family-trees|timeline)/(\d+)[^)]*\)")]
    private static partial Regex LabelledAppLinkRegex();

    // First name-like value after an id: "pageId":1,"name":"X" / "entityId":1,"entityName":"X" / "#1 · X (Type…".
    [GeneratedRegex(@"^[^,]*,\s*\\?""(?:name|title|entityName|fromName|toName|rootName)\\?""\s*:\s*\\?""((?:[^""\\]|\\.)*?)\\?""|^#?\d+\s*·\s*([^(\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EntityNameRegex();

    [GeneratedRegex(@"(?<![\w.\-])\d{1,9}(?![\w.])")]
    private static partial Regex IntegerRegex();

    // Balanced parentheses stay inside the URL (…/Darth_Vader_(clone)); a closing markdown ")" does not.
    [GeneratedRegex("""https?://(?:[^\s"'\\<>\])(]|\([^\s"'\\<>)]*\))+""")]
    private static partial Regex UrlRegex();
}

/// <summary>
/// List-price estimates (USD per 1M tokens, Standard tier) used to turn measured token usage into
/// spend, matching the method in ADR-012's eval tables (cached input billed at the cached rate).
/// Override or extend with <c>EVAL_PRICES="model=input/cached/output;…"</c>.
/// </summary>
public static class EvalPricing
{
    static readonly Dictionary<string, (double In, double Cached, double Out)> Prices = Load();

    static Dictionary<string, (double, double, double)> Load()
    {
        var prices = new Dictionary<string, (double, double, double)>(StringComparer.OrdinalIgnoreCase)
        {
            // Derived from ADR-012 (2026-11-28 amendment): gpt-6-luna Flex is $0.05/$0.25 = ½ Standard.
            ["gpt-6-luna"] = (0.10, 0.01, 0.50),
            ["gpt-5.4-mini"] = (0.75, 0.075, 4.50),
        };
        foreach (var entry in (Environment.GetEnvironmentVariable("EVAL_PRICES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = entry.Split('=', 2);
            var p = kv.Length == 2 ? kv[1].Split('/') : [];
            if (
                p.Length == 3
                && double.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, out var i)
                && double.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out var c)
                && double.TryParse(p[2], System.Globalization.CultureInfo.InvariantCulture, out var o)
            )
                prices[kv[0]] = (i, c, o);
        }
        return prices;
    }

    public static double? Estimate(string model, long input, long cachedInput, long output)
    {
        // Longest-prefix match so dated snapshots ("gpt-6-luna-2026-10-01") price like their family.
        var key = Prices.Keys.Where(k => model.StartsWith(k, StringComparison.OrdinalIgnoreCase)).OrderByDescending(k => k.Length).FirstOrDefault();
        if (key is null)
            return null;
        var (i, c, o) = Prices[key];
        return (Math.Max(0, input - cachedInput) * i + cachedInput * c + output * o) / 1_000_000d;
    }

    public static double? Estimate(IEnumerable<ModelCall> calls)
    {
        double total = 0;
        foreach (var call in calls)
        {
            if (Estimate(call.Model, call.InputTokens, call.CachedInputTokens, call.OutputTokens) is not { } cost)
                return null;
            total += cost;
        }
        return total;
    }
}
