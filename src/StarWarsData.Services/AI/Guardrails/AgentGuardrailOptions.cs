namespace StarWarsData.Services.AI.Guardrails;

/// <summary>How the assistant's own text reaches the user for one agent.</summary>
public enum AssistantTextMode
{
    /// <summary>
    /// Text is the answer (Copilot): forward deltas as they arrive, holding back only the
    /// span <see cref="AssistantTextGuard"/> cannot judge yet.
    /// </summary>
    Streamed,

    /// <summary>
    /// Text is NOT the answer channel (Ask answers through <c>render_*</c> tools): hold each
    /// model iteration's text until the iteration ends or issues a tool call. Costs nothing on
    /// the normal render path and lets a plain-text reply be replaced by the corrective render
    /// follow-up without the user seeing both.
    /// </summary>
    Buffered,
}

/// <summary>
/// Per-agent policy for the pre/post hooks and output guardrails (ADR-014). One instance is
/// shared by the chat-client guardrail (<c>UseOutputGuardrails</c>) and the agent middleware
/// (<c>UseAgentGuardrails</c>) of the same agent.
/// </summary>
public sealed record AgentGuardrailOptions
{
    /// <summary>
    /// The one canonical raw-pages disclosure. Shown by the frontend under a visualization
    /// (<c>RenderDescriptor.Disclaimer</c>) and appended in italics to text answers. Truthful
    /// whichever order the model called its tools in — the server cannot know that the knowledge
    /// graph "had no match", only that raw infobox text was read.
    /// </summary>
    public const string RawPagesDisclaimer = "Note: part of this answer comes from raw article infobox text rather than the knowledge graph, so it may be less canonical.";

    /// <summary>Agent name for logs and metric tags.</summary>
    public required string AgentName { get; init; }

    public AssistantTextMode TextMode { get; init; } = AssistantTextMode.Streamed;

    /// <summary>
    /// When true, a turn that used data tools (or whose <c>[PREFER:]</c> mode / wording asks for a
    /// visual) must end with a <c>render_*</c> call; otherwise one corrective follow-up model
    /// call is made. Only meaningful for an agent that has render tools.
    /// </summary>
    public bool ExpectRender { get; init; }

    /// <summary>
    /// Tools whose non-empty result means raw infobox text contributed to the answer
    /// (triggers <see cref="RawPagesDisclaimer"/>). Schema-listing tools are deliberately absent.
    /// </summary>
    public IReadOnlySet<string> RawPagesTools { get; init; } = DefaultRawPagesTools;

    /// <summary>
    /// When true, a render that reached the page ends the turn: the tool loop is terminated after
    /// the iteration that rendered, so there is no further model call. On the Ask page the render
    /// IS the answer — the extra call only produced an empty reply, or a second, redundant render
    /// (a markdown recap of a graph, a "refined" chart the duplicate guard then blocked). Renders
    /// issued together in one step all run. Only meaningful for an agent that has render tools.
    /// </summary>
    public bool EndTurnAfterRender { get; init; }

    /// <summary>
    /// When true, a follow-up turn gets a short note listing the entities (and playbooks) earlier
    /// turns already resolved, built from the replayed tool results (<see cref="ConversationHints"/>),
    /// so pronouns and "that battle" are answered from known pageIds instead of a new lookup.
    /// </summary>
    public bool CarryConversationContext { get; init; } = true;

    /// <summary>Longest user message forwarded to the model; the rest is cut (and logged).</summary>
    public int MaxUserMessageChars { get; init; } = 8000;

    /// <summary>
    /// Most calls one tool may make per turn; a call past the limit is not executed and returns a
    /// corrective result. For a tool where more calls cannot add information:
    /// <c>semantic_search</c> ranks the same passages for a reworded question, yet real turns
    /// showed five or six re-queries (and the old prompts' "at most twice" was prose).
    /// </summary>
    public IReadOnlyDictionary<string, int> PerTurnCallLimits { get; init; } = DefaultPerTurnCallLimits;

    public static readonly IReadOnlyDictionary<string, int> DefaultPerTurnCallLimits = new Dictionary<string, int>(StringComparer.Ordinal) { [ToolNames.GraphRAG.SemanticSearch] = 2 };

    /// <summary>
    /// How many EMPTY results one tool may return in a turn before further calls to it are
    /// refused. An empty result already lists what exists (ADR-013 section 4), so a third empty
    /// answer means the data does not hold what is being asked for; real turns showed six or
    /// seven guesses at the same aggregation, ending at the step cap with no answer. 0 disables.
    /// </summary>
    public int MaxEmptyResultsPerTool { get; init; } = 3;

    /// <summary>Tools never served from the repeated-call cache.</summary>
    public IReadOnlySet<string> NeverDeduplicate { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> DefaultRawPagesTools = new HashSet<string>(StringComparer.Ordinal) { ToolNames.DataExplorer.SearchPages, ToolNames.DataExplorer.GetPage };

    /// <summary>Ask: answers through render tools, so text is buffered and a render is expected.</summary>
    public static AgentGuardrailOptions Ask { get; } =
        new()
        {
            AgentName = "ask",
            TextMode = AssistantTextMode.Buffered,
            ExpectRender = true,
            EndTurnAfterRender = true,
        };

    /// <summary>Copilot: streamed prose with in-site links; no render tools.</summary>
    public static AgentGuardrailOptions Copilot { get; } = new() { AgentName = "copilot", TextMode = AssistantTextMode.Streamed };

    /// <summary><c>[PREFER: x]</c> mode → the render tool that satisfies it.</summary>
    public static string? RenderToolForMode(string? mode) =>
        mode switch
        {
            "chart" => ToolNames.Component.RenderChart,
            "graph" => ToolNames.Component.RenderGraph,
            "family_tree" => ToolNames.Component.RenderFamilyTree,
            "table" => ToolNames.Component.RenderTable,
            "data_table" => ToolNames.Component.RenderDataTable,
            "timeline" => ToolNames.Component.RenderTimeline,
            "infobox" => ToolNames.Component.RenderInfobox,
            "markdown" => ToolNames.Component.RenderMarkdown,
            "aurebesh" => ToolNames.Component.RenderAurebesh,
            _ => null,
        };

    /// <summary>True for the render tools (the answer channel of the Ask page).</summary>
    public static bool IsRenderTool(string name) => name.StartsWith("render_", StringComparison.Ordinal);

    /// <summary>
    /// True for the Agent Skills tools (<c>load_skill</c> and friends, added by
    /// <c>AgentSkillsProvider</c>). They return instructions, not data: they are not counted
    /// against the tool-call budget, never make a render "expected", and their text is never
    /// evidence for link verification.
    /// </summary>
    public static bool IsSkillTool(string name) =>
        name
            is Microsoft.Agents.AI.AgentSkillsProvider.LoadSkillToolName
                or Microsoft.Agents.AI.AgentSkillsProvider.ReadSkillResourceToolName
                or Microsoft.Agents.AI.AgentSkillsProvider.RunSkillScriptToolName;
}
