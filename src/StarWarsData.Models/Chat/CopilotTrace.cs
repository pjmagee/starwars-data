using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace StarWarsData.Models.Entities;

/// <summary>
/// One request to the Copilot agent (<c>POST /copilot/stream</c>), reduced to <b>behavioural
/// metadata</b> for answer-quality analysis (spec 046 FR-7): which tools ran, how many, how long,
/// on which page. Stored in <c>chat.copilot_traces</c>.
/// <para>
/// <b>Privacy contract — this document holds no personal data.</b> It never contains the user's
/// message, the assistant's answer, tool arguments or results, highlighted page text, the user
/// id, or an IP address. <see cref="Authenticated"/> is a boolean, not an identity, and
/// <see cref="ConversationKey"/> is a one-way hash of the browser's random AG-UI thread id — it
/// groups the turns of one conversation and cannot be linked to an account or a
/// <c>chat.sessions</c> row. Adding any user-authored text here needs a Privacy-page change and
/// export/erasure wiring first (see specs/046-agent-answer-quality/evals.md).
/// </para>
/// <para>Retention: rows expire at <see cref="ExpiresAt"/> via a TTL index (<c>Settings.CopilotTraceRetentionDays</c>, default 90).</para>
/// </summary>
[BsonIgnoreExtraElements]
public class CopilotTrace
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = ObjectId.GenerateNewId().ToString();

    [BsonElement("createdAt")]
    public DateTime CreatedAt { get; set; }

    /// <summary>TTL anchor: MongoDB deletes the row once this time has passed.</summary>
    [BsonElement("expiresAt")]
    public DateTime ExpiresAt { get; set; }

    /// <summary>Always <c>copilot</c> today; present so other surfaces can share the collection later.</summary>
    [BsonElement("surface")]
    public string Surface { get; set; } = "copilot";

    /// <summary>Hash of the AG-UI thread id (16 hex chars). Groups turns of one conversation; not linked to a user.</summary>
    [BsonElement("conversationKey")]
    [BsonIgnoreIfNull]
    public string? ConversationKey { get; set; }

    /// <summary>1-based ordinal of the user message this request answers.</summary>
    [BsonElement("turnIndex")]
    public int TurnIndex { get; set; }

    /// <summary>
    /// True when this request only carried page-control tool results back to the agent. One user
    /// turn that drives the page produces one initial request plus one continuation per
    /// round-trip; group by (<see cref="ConversationKey"/>, <see cref="TurnIndex"/>) to see the whole turn.
    /// </summary>
    [BsonElement("continuation")]
    public bool Continuation { get; set; }

    [BsonElement("authenticated")]
    public bool Authenticated { get; set; }

    [BsonElement("byok")]
    public bool Byok { get; set; }

    /// <summary>Page slug from the envelope, e.g. <c>galaxy-map</c>.</summary>
    [BsonElement("page")]
    [BsonIgnoreIfNull]
    public string? Page { get; set; }

    /// <summary>Kind of the page's subject (a KG node type such as <c>CelestialBody</c>) — never its name.</summary>
    [BsonElement("subjectKind")]
    [BsonIgnoreIfNull]
    public string? SubjectKind { get; set; }

    /// <summary>KG pageId of the page's subject (a wiki entity, not user data).</summary>
    [BsonElement("subjectId")]
    [BsonIgnoreIfNull]
    public int? SubjectId { get; set; }

    /// <summary>Active continuity filter: Canon, Legends or Both.</summary>
    [BsonElement("continuity")]
    public string Continuity { get; set; } = "Both";

    /// <summary>Whether the user had page text highlighted (the text itself is not stored).</summary>
    [BsonElement("hasSelection")]
    public bool HasSelection { get; set; }

    /// <summary>Requested "Think harder" effort (<c>low|medium|high</c>), when the envelope carried one.</summary>
    [BsonElement("requestedEffort")]
    [BsonIgnoreIfNull]
    public string? RequestedEffort { get; set; }

    /// <summary>Length of the user's message in characters (envelope stripped) — the text is not stored.</summary>
    [BsonElement("promptChars")]
    public int PromptChars { get; set; }

    [BsonElement("historyMessages")]
    public int HistoryMessages { get; set; }

    /// <summary>How many frontend (page-control / sp4) tools the page declared this turn.</summary>
    [BsonElement("clientToolsDeclared")]
    public int ClientToolsDeclared { get; set; }

    /// <summary>Names of the page-control tools the browser has executed so far in this user turn, in order.</summary>
    [BsonElement("clientToolCalls")]
    public List<string> ClientToolCalls { get; set; } = [];

    /// <summary>Server-side tools executed while serving this request, in start order.</summary>
    [BsonElement("serverToolCalls")]
    public List<CopilotTraceToolCall> ServerToolCalls { get; set; } = [];

    [BsonElement("emptyResults")]
    public int EmptyResults { get; set; }

    [BsonElement("toolErrors")]
    public int ToolErrors { get; set; }

    /// <summary>Model calls made by the agent's tool loop.</summary>
    [BsonElement("modelCalls")]
    public int ModelCalls { get; set; }

    /// <summary>Other model calls on the request path (the topic-guardrail classifier).</summary>
    [BsonElement("auxModelCalls")]
    public int AuxModelCalls { get; set; }

    [BsonElement("model")]
    [BsonIgnoreIfNull]
    public string? Model { get; set; }

    [BsonElement("inputTokens")]
    public long InputTokens { get; set; }

    [BsonElement("cachedInputTokens")]
    public long CachedInputTokens { get; set; }

    [BsonElement("outputTokens")]
    public long OutputTokens { get; set; }

    [BsonElement("reasoningTokens")]
    public long ReasoningTokens { get; set; }

    /// <summary>The topic guardrail answered instead of the agent (classifier ran, the agent's model did not).</summary>
    [BsonElement("blocked")]
    public bool Blocked { get; set; }

    [BsonElement("durationMs")]
    public long DurationMs { get; set; }

    [BsonElement("statusCode")]
    public int StatusCode { get; set; }

    /// <summary><c>completed</c>, <c>cancelled</c> (client went away) or <c>error</c>.</summary>
    [BsonElement("outcome")]
    public string Outcome { get; set; } = CopilotTraceOutcomes.Completed;
}

/// <param name="Name">Tool name.</param>
/// <param name="Ms">Execution time in milliseconds.</param>
/// <param name="Outcome"><c>ok</c>, <c>empty</c> (nothing found) or <c>error</c> — derived in memory; the result itself is not stored.</param>
public sealed record CopilotTraceToolCall([property: BsonElement("name")] string Name, [property: BsonElement("ms")] long Ms, [property: BsonElement("outcome")] string Outcome);

public static class CopilotTraceOutcomes
{
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Error = "error";

    public const string ToolOk = "ok";
    public const string ToolEmpty = "empty";
    public const string ToolError = "error";
}
