using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// One place every agent hook reports to (ADR-014): a counter, a span event + tag on the
/// current activity, a per-turn tally and a structured log line. Names are stable —
/// dashboards and the eval suite key off them.
/// </summary>
public static class GuardrailTelemetry
{
    /// <summary>Meter name; registered in <c>ServiceDefaults</c> so the counter is exported.</summary>
    public const string MeterName = "StarWarsData.Agents";

    /// <summary>Prefix of every span tag / event attribute emitted by the hooks.</summary>
    public const string TagPrefix = "starwars.guardrail.";

    static readonly Meter s_meter = new(MeterName);

    static readonly Counter<long> s_events = s_meter.CreateCounter<long>(
        "starwars.guardrail.events",
        unit: "{event}",
        description: "Agent pre/post hook and output-guardrail events, tagged by guardrail, outcome and agent."
    );

    /// <summary>Guardrail names (the <c>guardrail</c> metric tag and the span-tag suffix).</summary>
    public static class Names
    {
        public const string Input = "input";
        public const string Topic = "topic";
        public const string ProtocolLeak = "protocol_leak";
        public const string Link = "link";
        public const string Reference = "reference";
        public const string RenderEntity = "render_entity";
        public const string Disclaimer = "raw_pages_disclaimer";
        public const string RenderExpected = "render_expected";
        public const string RepeatCall = "repeat_call";
        public const string ToolBudget = "tool_budget";
        public const string MongoRead = "mongo_read";

        /// <summary>A playbook (Agent Skill) was loaded — informational, not an intervention.</summary>
        public const string Skill = "skill";

        /// <summary>The model's continuity argument asked to leave the site filter: <c>clamped</c> (ignored) or <c>lookup_widened</c>.</summary>
        public const string Continuity = "continuity";
    }

    /// <summary>
    /// Records one guardrail event. <paramref name="detail"/> goes to the log and the span event
    /// only (never a metric tag — it is unbounded).
    /// </summary>
    public static void Record(ILogger? logger, string guardrail, string outcome, string? detail = null, LogLevel level = LogLevel.Warning, AgentTurnState? turn = null)
    {
        turn ??= AgentTurnState.Current;
        var agent = turn?.AgentName ?? "unknown";

        s_events.Add(1, new KeyValuePair<string, object?>("guardrail", guardrail), new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("agent", agent));
        turn?.CountEvent(guardrail, outcome);

        if (Activity.Current is { } activity)
        {
            activity.SetTag(TagPrefix + guardrail, outcome);
            var tags = new ActivityTagsCollection
            {
                { TagPrefix + "name", guardrail },
                { TagPrefix + "outcome", outcome },
                { TagPrefix + "agent", agent },
            };
            if (detail is not null)
                tags.Add(TagPrefix + "detail", Truncate(detail, 300));
            activity.AddEvent(new ActivityEvent("starwars.guardrail", tags: tags));
        }

        if (logger is not null && logger.IsEnabled(level))
            logger.Log(level, "Guardrail {Guardrail} → {Outcome} (agent {Agent}): {Detail}", guardrail, outcome, agent, Truncate(detail ?? "", 600));
    }

    /// <summary>Tags the current activity with the per-turn tallies (one tag per "guardrail:outcome").</summary>
    public static void TagTurnSummary(AgentTurnState turn)
    {
        if (Activity.Current is not { } activity)
            return;
        foreach (var (key, count) in turn.Events)
            activity.SetTag(TagPrefix + "count." + key.Replace(':', '.'), count);
        activity.SetTag(TagPrefix + "tool_calls", turn.ToolCallCount);
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
