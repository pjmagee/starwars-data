using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// Pre-hook for follow-up turns (ADR-014, spec 046 Track D): reads the conversation the client
/// re-posted and tells the model, next to the new question, which entities it has ALREADY
/// resolved and which playbooks it has already loaded.
///
/// <para>Why code and not prose: the history a follow-up carries already contains every earlier
/// tool result, and the prompt already says to reuse it — yet in 33 of 36 measured follow-up
/// turns the model searched again for an entity whose pageId was a few messages up. A short
/// note placed after the new question, built from those same results, is what makes "he" and
/// "that battle" resolve without another lookup. The note states only what earlier tool
/// results returned; it adds no knowledge and is never stored in the conversation.</para>
/// </summary>
public static partial class ConversationHints
{
    /// <summary>An entity an earlier turn resolved: what was asked for and what it turned out to be.</summary>
    public sealed record KnownEntity(long PageId, string Name, string? Type, string? Continuity);

    const int MaxEntities = 12;

    /// <summary>
    /// The note for this turn, or null when there is nothing to carry over (first turn, or no
    /// earlier turn resolved anything).
    /// </summary>
    public static string? Build(IReadOnlyList<ChatMessage> messages)
    {
        var (entities, skills) = Read(messages);

        // The user may have switched the site's continuity filter since an entity was resolved.
        // Offering a Canon pageId under a Legends filter would walk the answer out of the filter
        // by id, so entities of the other continuity are left for a fresh lookup.
        if (ActiveContinuity(messages) is { } active)
            entities = [.. entities.Where(e => e.Continuity is null || e.Continuity.Equals(active, StringComparison.OrdinalIgnoreCase) || !IsCanonOrLegends(e.Continuity))];

        if (entities.Count == 0 && skills.Count == 0)
            return null;

        var sb = new StringBuilder("CONTEXT NOTE (from this conversation's earlier tool results, not from the user).");
        if (entities.Count > 0)
        {
            sb.Append(" Already resolved: ");
            sb.AppendJoin("; ", entities.Select(e => $"{e.Name} = pageId {e.PageId}{Describe(e)}"));
            sb.Append(
                ". When the new message is about one of these — by name or as \"he\", \"she\", \"it\", \"they\", \"that …\", \"the first one\" — use its pageId directly. "
                    + $"Do not call {ToolNames.GraphRAG.SearchEntities} for it again; search only for names that are not listed."
            );
        }
        if (skills.Count > 0)
            sb.Append(" Playbooks already loaded earlier (still in force, do not load again): ").AppendJoin(", ", skills).Append('.');
        return sb.ToString();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[CONTINUITY:\s*(Canon|Legends)\s*\]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ContinuityTagRx();

    /// <summary>"Canon" or "Legends" when the latest user message carries that site filter; null for Both or no tag.</summary>
    static string? ActiveContinuity(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User)
                return ContinuityTagRx().Match(messages[i].Text) is { Success: true } m ? m.Groups[1].Value : null;
        }
        return null;
    }

    static bool IsCanonOrLegends(string continuity) => continuity.Equals("Canon", StringComparison.OrdinalIgnoreCase) || continuity.Equals("Legends", StringComparison.OrdinalIgnoreCase);

    static string Describe(KnownEntity e) =>
        (e.Type, e.Continuity) switch
        {
            ({ Length: > 0 } type, { Length: > 0 } continuity) => $" ({type}, {continuity})",
            ({ Length: > 0 } type, _) => $" ({type})",
            _ => "",
        };

    /// <summary>
    /// Entities and playbooks carried by the turns BEFORE the latest user message: the top match
    /// of every <c>search_entities</c> lookup, every entity <c>get_entity_details</c> returned,
    /// and the root entities of earlier renders. Most recent last, capped at 12.
    /// </summary>
    public static (List<KnownEntity> Entities, List<string> Skills) Read(IReadOnlyList<ChatMessage> messages)
    {
        var entities = new List<KnownEntity>();
        var skills = new List<string>();

        var lastUser = -1;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == ChatRole.User)
            {
                lastUser = i;
                break;
            }
        }
        if (lastUser <= 0)
            return (entities, skills);

        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < lastUser; i++)
        {
            foreach (var content in messages[i].Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        callNames[call.CallId] = call.Name;
                        if (AgentGuardrailOptions.IsRenderTool(call.Name))
                            AddRenderRoots(call, entities);
                        else if (call.Name == Microsoft.Agents.AI.AgentSkillsProvider.LoadSkillToolName && call.Arguments?.Values.Select(AsString).FirstOrDefault(v => v is not null) is { } skill)
                            skills.Add(skill);
                        break;
                    case FunctionResultContent result when callNames.TryGetValue(result.CallId, out var name) && AsJson(result.Result) is { } json:
                        if (name == ToolNames.GraphRAG.SearchEntities)
                            AddSearchMatches(json, entities);
                        else if (name == ToolNames.GraphRAG.GetEntityDetails)
                            AddDetails(json, entities);
                        break;
                }
            }
        }

        // Keep the most recent mention of each pageId, most recent last.
        var distinct = new List<KnownEntity>();
        var seen = new HashSet<long>();
        for (var i = entities.Count - 1; i >= 0 && distinct.Count < MaxEntities; i--)
        {
            if (seen.Add(entities[i].PageId))
                distinct.Add(entities[i]);
        }
        distinct.Reverse();
        return (distinct, skills.Distinct(StringComparer.Ordinal).ToList());
    }

    // search_entities: { results: [ { name, matches: [ { pageId, name, type, continuity, … } ] } ] } — the top match is what the name resolved to.
    static void AddSearchMatches(JsonElement json, List<KnownEntity> entities)
    {
        json = Unwrap(json);
        if (!TryGet(json, "results", out var results) || results.ValueKind != JsonValueKind.Array)
            return;
        foreach (var lookup in results.EnumerateArray())
        {
            if (TryGet(lookup, "matches", out var matches) && matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0 && ToEntity(matches[0]) is { } entity)
                entities.Add(entity);
        }
    }

    // get_entity_details: { entities: [ { pageId, name, type, continuity, … } ] } — the entities the model chose to read.
    static void AddDetails(JsonElement json, List<KnownEntity> entities)
    {
        json = Unwrap(json);
        if (!TryGet(json, "entities", out var list) || list.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in list.EnumerateArray())
        {
            if (ToEntity(item) is { } entity)
                entities.Add(entity);
        }
    }

    // render_graph / render_family_tree / render_path arguments: rootEntityId + rootEntityName, fromEntityId + fromEntityName, …
    static void AddRenderRoots(FunctionCallContent call, List<KnownEntity> entities)
    {
        if (call.Arguments is not { } args)
            return;
        foreach (var (key, value) in args)
        {
            if (!key.EndsWith("EntityId", StringComparison.Ordinal) || AsLong(value) is not { } id)
                continue;
            var nameKey = key[..^2] + "Name";
            if (args.TryGetValue(nameKey, out var name) && AsString(name) is { Length: > 0 } text)
                entities.Add(new KnownEntity(id, text, null, null));
        }
    }

    /// <summary>A repeated-call wrapper (<c>{ note, result }</c>) is read through to the result it repeats.</summary>
    static JsonElement Unwrap(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object
        && TryGet(json, "result", out var inner)
        && inner.ValueKind == JsonValueKind.Object
        && !TryGet(json, "results", out _)
        && !TryGet(json, "entities", out _)
            ? inner
            : json;

    static KnownEntity? ToEntity(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !TryGet(item, "pageId", out var id) || !id.TryGetInt64(out var pageId))
            return null;
        if (!TryGet(item, "name", out var name) || name.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(name.GetString()))
            return null;
        return new KnownEntity(pageId, name.GetString()!, Text(item, "type"), Text(item, "continuity"));
    }

    static string? Text(JsonElement item, string property) => TryGet(item, property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static bool TryGet(JsonElement obj, string property, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals(property, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>Tool results arrive as a <see cref="JsonElement"/> in-process and as JSON text once they have crossed the AG-UI wire.</summary>
    static JsonElement? AsJson(object? result)
    {
        switch (result)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                return element;
            case JsonElement { ValueKind: JsonValueKind.String } element:
                return AsJson(element.GetString());
            case string s when s.AsSpan().TrimStart().StartsWith("{"):
                try
                {
                    using var doc = JsonDocument.Parse(s);
                    return doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    static string? AsString(object? value) =>
        value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => null,
        };

    static long? AsLong(object? value) =>
        value switch
        {
            int n => n,
            long n => n,
            JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt64(out var n) => n,
            JsonElement { ValueKind: JsonValueKind.String } e when long.TryParse(e.GetString(), out var n) => n,
            string s when long.TryParse(s, out var n) => n,
            _ => null,
        };
}
