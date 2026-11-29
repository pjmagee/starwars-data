using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// The agent-level pre/post hooks (ADR-014), installed with
/// <see cref="AgentGuardrailsExtensions.UseAgentGuardrails"/>:
///
/// <para><b>Run middleware</b> (once per turn) — opens the <see cref="AgentTurnState"/>,
/// runs the input pre-hooks (strip invisible/control characters, cap the user message,
/// read the <c>[PREFER:]</c> mode and visual intent, seed the evidence from the replayed
/// history) and, after the stream ends, appends the raw-pages disclaimer to a text answer
/// that lacks it and tags the turn summary.</para>
///
/// <para><b>Function middleware</b> (once per tool call, runs INSIDE the tool-call budget) —
/// suppresses a repeated identical call by returning the cached result, records every result
/// as evidence, flags raw-pages contributions, and post-processes <c>render_*</c> results:
/// unverified entity ids are rejected before the tool runs, unverified references and links
/// are stripped, and the disclaimer is attached to the descriptor.</para>
/// </summary>
public sealed partial class AgentGuardrailsMiddleware(AgentGuardrailOptions options, ILogger logger)
{
    const string RepeatNote =
        "This exact call (same tool, same arguments) was already made earlier in this turn; its result is repeated below. "
        + "Do not call it again — use this result, or change the arguments if you need something different.";

    [GeneratedRegex(@"\[PREFER:\s*([A-Za-z_]+)\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex PreferRx();

    [GeneratedRegex(@"\[[A-Z]+:[^\]]*\]")]
    private static partial Regex EnvelopeTagRx();

    // Unambiguous requests for a visual. "show me" / "display" are deliberately absent: they
    // would turn a conversational question into a forced render.
    [GeneratedRegex(@"\b(chart|graph|plot|diagram|family tree|hierarchy|network|table|timeline|visuali[sz]e|visuali[sz]ation)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VisualIntentRx();

    // ── Run middleware ──────────────────────────────────────────────────

    public async Task<AgentResponse> RunAsync(IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? runOptions, AIAgent innerAgent, CancellationToken cancellationToken)
    {
        var turn = AgentTurnState.GetOrCreate(out _);
        var prepared = PrepareTurn(turn, messages);
        try
        {
            var response = await innerAgent.RunAsync(prepared, session, runOptions, cancellationToken);
            if (TextDisclaimerNeeded(turn, response.Text))
                response.Messages.Add(new ChatMessage(ChatRole.Assistant, TextDisclaimer()));
            return response;
        }
        finally
        {
            FinishTurn(turn);
        }
    }

    public async IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? runOptions,
        AIAgent innerAgent,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var turn = AgentTurnState.Current ?? new AgentTurnState();
        var prepared = PrepareTurn(turn, messages);
        var answerText = new StringBuilder();
        AgentResponseUpdate? lastTextUpdate = null;
        try
        {
            await foreach (var update in AgentTurnState.PinAsync(turn, innerAgent.RunStreamingAsync(prepared, session, runOptions, cancellationToken), cancellationToken))
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextContent { Text.Length: > 0 } text)
                    {
                        answerText.Append(text.Text);
                        lastTextUpdate = update;
                    }
                }
                yield return update;
            }

            if (TextDisclaimerNeeded(turn, answerText.ToString()))
            {
                // Same message id as the answer's last text delta, so AG-UI clients append it to that bubble.
                yield return new AgentResponseUpdate(
                    new ChatResponseUpdate(ChatRole.Assistant, TextDisclaimer())
                    {
                        MessageId = lastTextUpdate?.MessageId,
                        ResponseId = lastTextUpdate?.ResponseId,
                        AuthorName = lastTextUpdate?.AuthorName,
                    }
                );
            }
        }
        finally
        {
            FinishTurn(turn);
        }
    }

    static string TextDisclaimer() => $"\n\n*{AgentGuardrailOptions.RawPagesDisclaimer}*";

    bool TextDisclaimerNeeded(AgentTurnState turn, string answerText)
    {
        if (!turn.RawPagesContributed || turn.DisclaimerEmitted || string.IsNullOrWhiteSpace(answerText))
            return false;
        turn.DisclaimerEmitted = true;
        if (MentionsRawPagesDisclaimer(answerText))
            return false; // the model already disclosed it (in either legacy wording)
        GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Disclaimer, "appended_text", level: LogLevel.Information, turn: turn);
        return true;
    }

    /// <summary>True when the text already carries a raw-pages disclosure — the canonical sentence or either pre-046 prompt wording.</summary>
    internal static bool MentionsRawPagesDisclaimer(string text) =>
        text.Contains("less canonical", StringComparison.OrdinalIgnoreCase) && text.Contains("raw article", StringComparison.OrdinalIgnoreCase);

    void FinishTurn(AgentTurnState turn)
    {
        GuardrailTelemetry.TagTurnSummary(turn);
        if (!turn.Events.IsEmpty && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Guardrails: turn summary for {Agent} — {Events}", turn.AgentName, string.Join(", ", turn.Events.OrderBy(e => e.Key).Select(e => $"{e.Key}×{e.Value}")));
    }

    // ── Pre-hooks ───────────────────────────────────────────────────────

    /// <summary>
    /// Input side of the turn: returns the messages the agent should actually see and fills
    /// <paramref name="turn"/> with the intent hints and the evidence already in the history.
    /// </summary>
    internal List<ChatMessage> PrepareTurn(AgentTurnState turn, IEnumerable<ChatMessage> messages)
    {
        turn.AgentName = options.AgentName;
        var list = messages.ToList();

        var lastUser = list.FindLastIndex(m => m.Role == ChatRole.User);
        var removed = 0;
        var truncated = false;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Role != ChatRole.User)
                continue;
            var cleaned = CleanUserMessage(list[i], i == lastUser ? options.MaxUserMessageChars : int.MaxValue, ref removed, ref truncated);
            if (cleaned is not null)
                list[i] = cleaned;
        }
        if (removed > 0)
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Input, "control_chars_stripped", $"{removed} character(s)", LogLevel.Information, turn);
        if (truncated)
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Input, "truncated", $"limit={options.MaxUserMessageChars}", turn: turn);

        if (lastUser >= 0)
        {
            var text = list[lastUser].Text;
            if (PreferRx().Match(text) is { Success: true } prefer)
            {
                var mode = prefer.Groups[1].Value.ToLowerInvariant();
                turn.PreferMode = mode == "auto" ? null : mode;
            }
            turn.VisualIntent = VisualIntentRx().IsMatch(EnvelopeTagRx().Replace(text, " "));
        }

        // Playbook text loaded in an earlier turn is instructions, not evidence.
        turn.Evidence.AddMessages(list, AgentGuardrailOptions.IsSkillTool);

        // Follow-up turns: say, right after the new question, what the conversation already
        // resolved, so the model reuses those pageIds instead of searching again.
        if (options.CarryConversationContext && ConversationHints.Build(list) is { } hint)
        {
            list.Add(new ChatMessage(ChatRole.System, hint));
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Input, "context_note", $"{hint.Length} chars", LogLevel.Information, turn);
        }
        return list;
    }

    /// <summary>Returns a cleaned copy of a user message, or null when nothing had to change.</summary>
    static ChatMessage? CleanUserMessage(ChatMessage message, int maxChars, ref int removed, ref bool truncated)
    {
        List<AIContent>? contents = null;
        var budget = maxChars;
        for (var i = 0; i < message.Contents.Count; i++)
        {
            if (message.Contents[i] is not TextContent text)
                continue;
            var cleaned = InputSanitizer.StripInvisible(text.Text, out var strippedHere);
            removed += strippedHere;
            if (cleaned.Length > budget)
            {
                cleaned = cleaned[..Math.Max(budget, 0)];
                truncated = true;
            }
            budget -= cleaned.Length;
            if (!ReferenceEquals(cleaned, text.Text) && cleaned != text.Text)
            {
                contents ??= [.. message.Contents];
                contents[i] = new TextContent(cleaned) { AdditionalProperties = text.AdditionalProperties };
            }
        }
        if (contents is null)
            return null;
        var copy = message.Clone();
        copy.Contents = contents;
        return copy;
    }

    // ── Function middleware ─────────────────────────────────────────────

    public async ValueTask<object?> InvokeToolAsync(
        AIAgent agent,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken
    )
    {
        var turn = AgentTurnState.Current;
        if (turn is null)
            return await next(context, cancellationToken);

        var name = context.Function.Name;
        if (AgentGuardrailOptions.IsRenderTool(name))
            return await InvokeRenderAsync(turn, name, context, next, cancellationToken);
        if (AgentGuardrailOptions.IsSkillTool(name))
            return await InvokeSkillAsync(turn, name, context, next, cancellationToken);
        if (options.NeverDeduplicate.Contains(name))
            return await InvokeAndRecordAsync(turn, name, context, next, cancellationToken);

        // Per-tool limit: past it the call is not executed. Checked before the repeat cache so a
        // reworded re-query (different arguments, same information) is what gets stopped.
        if (options.PerTurnCallLimits.TryGetValue(name, out var limit) && turn.CountCallOf(name) > limit)
        {
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.ToolBudget, "per_tool_limit", $"{name} limit={limit}", turn: turn);
            return GuardrailResult(
                $"{name} was not run: it has already been called {limit} times this turn, and another query returns the same material. "
                    + "Answer from the results you already have; if they do not cover the question, say what is missing."
            );
        }

        // Empty-result streak: the tool has already come back empty several times this turn, each
        // time listing what does exist. Another guess is refused so the turn answers instead.
        if (options.MaxEmptyResultsPerTool > 0 && turn.EmptyResultsOf(name) >= options.MaxEmptyResultsPerTool)
        {
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.ToolBudget, "empty_streak", $"{name} empty×{turn.EmptyResultsOf(name)}", turn: turn);
            return GuardrailResult(
                $"{name} was not run: it has returned nothing {turn.EmptyResultsOf(name)} times this turn, so the data does not hold what is being asked for. "
                    + "Stop retrying it. Answer with what you have, and say plainly what the data does not record."
            );
        }

        // Repeated identical call → serve the first call's result. A Lazy per key also covers two
        // identical calls issued in the SAME parallel batch: the second awaits the first.
        var key = name + "\u001f" + CanonicalArguments(context.Arguments);
        var mine = new Lazy<Task<object?>>(() => InvokeAndRecordAsync(turn, name, context, next, cancellationToken), LazyThreadSafetyMode.ExecutionAndPublication);
        var entry = turn.CallCache.GetOrAdd(key, mine);
        if (!ReferenceEquals(entry, mine))
        {
            object? cached = null;
            var succeeded = false;
            try
            {
                cached = await entry.Value;
                succeeded = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The earlier call failed, so this one is a legitimate retry.
                turn.CallCache[key] = mine;
            }
            if (succeeded)
            {
                GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.RepeatCall, "suppressed", $"{name}({Truncate(key[(name.Length + 1)..], 200)})", turn: turn);
                return RepeatedResult(cached);
            }
        }

        try
        {
            return await mine.Value;
        }
        catch
        {
            turn.CallCache.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(key, mine));
            throw;
        }
    }

    async Task<object?> InvokeAndRecordAsync(
        AgentTurnState turn,
        string name,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken
    )
    {
        var result = await next(context, cancellationToken);
        turn.Evidence.AddToolResult(result);
        if (options.RawPagesTools.Contains(name) && HasData(result))
            turn.RawPagesContributed = true;
        if (options.MaxEmptyResultsPerTool > 0 && ToolResultHeuristics.IsEmpty(ResultText(result)))
            turn.CountEmptyResultOf(name);
        return result;
    }

    /// <summary>
    /// A skill tool returns INSTRUCTIONS, not data. Its text must never become link evidence (a
    /// playbook that mentions an example id or name would make that id "verified"), and a second
    /// load of the same skill in one turn is answered with a pointer instead of the text again.
    /// </summary>
    async ValueTask<object?> InvokeSkillAsync(
        AgentTurnState turn,
        string name,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken
    )
    {
        var key = name + "\u001f" + CanonicalArguments(context.Arguments);
        var mine = new Lazy<Task<object?>>(() => next(context, cancellationToken).AsTask(), LazyThreadSafetyMode.ExecutionAndPublication);
        var entry = turn.CallCache.GetOrAdd(key, mine);
        if (!ReferenceEquals(entry, mine))
        {
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.RepeatCall, "skill_already_loaded", name, LogLevel.Information, turn);
            return JsonSerializer.SerializeToElement(new JsonObject { ["note"] = "This skill is already loaded in this turn — its instructions are above. Follow them; do not load it again." });
        }

        try
        {
            var result = await mine.Value;
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Skill, "loaded", $"{name}({Truncate(key[(name.Length + 1)..], 120)})", LogLevel.Information, turn);
            return result;
        }
        catch
        {
            turn.CallCache.TryRemove(new KeyValuePair<string, Lazy<Task<object?>>>(key, mine));
            throw;
        }
    }

    async ValueTask<object?> InvokeRenderAsync(
        AgentTurnState turn,
        string name,
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken cancellationToken
    )
    {
        // Pre: a graph / family tree / path rooted on an entity id the tools never returned would
        // render the wrong thing (or nothing). Reject it before it runs so the model can resolve
        // the entity and try again — there is no "strip" for a root id.
        var unverified = UnverifiedEntityIds(turn, context.Arguments);
        if (unverified.Count > 0)
        {
            turn.ReleaseRender(name); // the budget already marked it used; allow the corrected call
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.RenderEntity, "blocked", $"{name}: {string.Join(", ", unverified)}", turn: turn);
            return GuardrailResult(
                $"{name} was not rendered: {string.Join(", ", unverified)} did not come from any tool result in this conversation. "
                    + $"Resolve the entity first (e.g. {ToolNames.GraphRAG.SearchEntities}) and call {name} again with the pageId it returns. Never guess a pageId."
            );
        }

        var result = await next(context, cancellationToken);
        if (result is not JsonElement { ValueKind: JsonValueKind.Object } element || IsBlocked(element))
            return result;

        var descriptor = JsonNode.Parse(element.GetRawText())!.AsObject();
        var verifier = new LinkVerifier(turn.Evidence);
        var changed = VerifyReferences(descriptor, verifier, name, turn);
        changed |= ScrubLinks(descriptor, verifier, name, turn);

        if (turn.RawPagesContributed && !turn.DisclaimerEmitted)
        {
            turn.DisclaimerEmitted = true;
            if (!MentionsRawPagesDisclaimer(element.GetRawText()))
            {
                descriptor["disclaimer"] = AgentGuardrailOptions.RawPagesDisclaimer;
                changed = true;
                GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Disclaimer, "appended_render", name, LogLevel.Information, turn);
            }
        }

        turn.MarkRenderSucceeded(name);
        // The render IS the end of the turn: always for an agent that answers through renders
        // (EndTurnAfterRender), and for the corrective render follow-up of any agent.
        if (options.EndTurnAfterRender || turn.EndAfterNextRender)
            context.Terminate = true;

        return changed ? JsonSerializer.SerializeToElement(descriptor) : result;
    }

    /// <summary>Arguments named <c>…EntityId</c> (rootEntityId, fromEntityId, toEntityId) whose value the tools never returned.</summary>
    static List<string> UnverifiedEntityIds(AgentTurnState turn, AIFunctionArguments arguments)
    {
        var unverified = new List<string>();
        foreach (var (key, value) in arguments)
        {
            if (!key.EndsWith("EntityId", StringComparison.OrdinalIgnoreCase))
                continue;
            long? id = value switch
            {
                JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt64(out var n) => n,
                JsonElement { ValueKind: JsonValueKind.String } e when long.TryParse(e.GetString(), out var n) => n,
                int n => n,
                long n => n,
                string s when long.TryParse(s, out var n) => n,
                _ => null,
            };
            if (id is { } entityId && !turn.Evidence.HasId(entityId))
                unverified.Add($"{key}={entityId}");
        }
        return unverified;
    }

    /// <summary>Drops <c>references</c> entries whose pageId (or URL) is not backed by the evidence.</summary>
    bool VerifyReferences(JsonObject descriptor, LinkVerifier verifier, string toolName, AgentTurnState turn)
    {
        if (descriptor.FirstOrDefault(p => string.Equals(p.Key, "references", StringComparison.OrdinalIgnoreCase)).Value is not JsonArray references)
            return false;

        var changed = false;
        for (var i = references.Count - 1; i >= 0; i--)
        {
            long? pageId = null;
            string? url = null;
            string? title = null;
            switch (references[i])
            {
                case JsonValue value when value.TryGetValue<long>(out var n):
                    pageId = n;
                    break;
                case JsonValue value when value.TryGetValue<string>(out var s):
                    url = s;
                    break;
                case JsonObject obj:
                    foreach (var (key, node) in obj)
                    {
                        if (key.Equals("pageId", StringComparison.OrdinalIgnoreCase) && node is JsonValue idValue)
                        {
                            if (idValue.TryGetValue<long>(out var n))
                                pageId = n;
                            else if (idValue.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed))
                                pageId = parsed;
                        }
                        else if (key.Equals("url", StringComparison.OrdinalIgnoreCase) && node is JsonValue urlValue && urlValue.TryGetValue<string>(out var u))
                            url = u;
                        else if (key.Equals("title", StringComparison.OrdinalIgnoreCase) && node is JsonValue titleValue && titleValue.TryGetValue<string>(out var t))
                            title = t;
                    }
                    break;
            }

            string? reason = null;
            if (pageId is { } id)
            {
                if (!turn.Evidence.HasId(id))
                    reason = LinkVerifier.Reasons.UnverifiedPageId;
            }
            else if (!string.IsNullOrWhiteSpace(url) && verifier.Verify(title ?? "", url) is { Action: LinkAction.Strip } verdict)
            {
                reason = verdict.Reason;
            }

            if (reason is null)
                continue;
            references.RemoveAt(i);
            changed = true;
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Reference, reason, $"{toolName}: pageId={pageId?.ToString() ?? "-"} url={url ?? "-"}", turn: turn);
        }
        return changed;
    }

    /// <summary>Runs every markdown-bearing string of a render descriptor through the link verifier.</summary>
    bool ScrubLinks(JsonNode node, LinkVerifier verifier, string toolName, AgentTurnState turn)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (child is JsonValue value && value.TryGetValue<string>(out var s))
                    {
                        if (TryScrub(s, verifier, toolName, turn, out var scrubbed))
                        {
                            obj[key] = scrubbed;
                            changed = true;
                        }
                    }
                    else if (child is not null && !key.Equals("references", StringComparison.OrdinalIgnoreCase))
                    {
                        changed |= ScrubLinks(child, verifier, toolName, turn);
                    }
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && value.TryGetValue<string>(out var s))
                    {
                        if (TryScrub(s, verifier, toolName, turn, out var scrubbed))
                        {
                            array[i] = scrubbed;
                            changed = true;
                        }
                    }
                    else if (array[i] is { } child)
                    {
                        changed |= ScrubLinks(child, verifier, toolName, turn);
                    }
                }
                break;
        }
        return changed;
    }

    bool TryScrub(string text, LinkVerifier verifier, string toolName, AgentTurnState turn, out string scrubbed)
    {
        scrubbed = text;
        if (!text.Contains("](", StringComparison.Ordinal))
            return false;
        scrubbed = AssistantTextGuard.Scrub(text, leaks: null, verifier, out var guard);
        foreach (var (reason, url, linkText) in guard.LinkChanges)
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Link, reason, $"{toolName}: text=\"{linkText}\" target={url}", turn: turn);
        return guard.LinkChanges.Count > 0;
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>The result as the JSON text <see cref="ToolResultHeuristics"/> reads (the same text a trace stores).</summary>
    static string? ResultText(object? result)
    {
        switch (result)
        {
            case null:
                return null;
            case string s:
                return s;
            case JsonElement element:
                return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
            default:
                try
                {
                    return JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions);
                }
                catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
                {
                    return result.ToString();
                }
        }
    }

    /// <summary>True when a tool result carries data (as opposed to an empty list / "nothing found").</summary>
    internal static bool HasData(object? result) =>
        result switch
        {
            null => false,
            string s => s.Trim().Length > 0,
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => false,
            JsonElement { ValueKind: JsonValueKind.Array } e => e.GetArrayLength() > 0,
            JsonElement { ValueKind: JsonValueKind.String } e => !string.IsNullOrWhiteSpace(e.GetString()),
            JsonElement { ValueKind: JsonValueKind.Object } e => ObjectHasData(e),
            _ => true,
        };

    /// <summary>The property that carries a list tool's rows; when it is an empty array the result is empty whatever else is attached.</summary>
    static readonly HashSet<string> s_resultListNames = new(StringComparer.OrdinalIgnoreCase) { "results", "pages" };

    static bool ObjectHasData(JsonElement obj)
    {
        var any = false;
        foreach (var property in obj.EnumerateObject())
        {
            any = true;
            // { results: [], note: "…" } / search_pages' { pages: [], source: "…", availableLabels: […] } —
            // an empty result set with advice attached is still empty.
            if (s_resultListNames.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.Array)
                return property.Value.GetArrayLength() > 0;
        }
        return any;
    }

    /// <summary>Stable key for a call's arguments: keys sorted, values as compact JSON, nulls dropped.</summary>
    internal static string CanonicalArguments(IEnumerable<KeyValuePair<string, object?>> arguments)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in arguments.OrderBy(a => a.Key, StringComparer.Ordinal))
            {
                JsonElement element;
                try
                {
                    element = value is JsonElement e ? e : JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions);
                }
                catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
                {
                    element = JsonSerializer.SerializeToElement(value?.ToString());
                }
                if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    continue;
                writer.WritePropertyName(key);
                WriteCanonical(writer, element);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                // "Yoda" and " yoda " are the same lookup.
                writer.WriteStringValue(element.GetString()!.Trim().ToLowerInvariant());
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary><c>{ "note": …, "result": &lt;cached&gt; }</c> as a JsonElement — the shape every tool result has on the AG-UI wire.</summary>
    static JsonElement RepeatedResult(object? cached)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("note", RepeatNote);
            writer.WritePropertyName("result");
            switch (cached)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case JsonElement element when element.ValueKind != JsonValueKind.Undefined:
                    element.WriteTo(writer);
                    break;
                default:
                    try
                    {
                        JsonSerializer.SerializeToElement(cached, AIJsonUtilities.DefaultOptions).WriteTo(writer);
                    }
                    catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
                    {
                        writer.WriteStringValue(cached.ToString());
                    }
                    break;
            }
            writer.WriteEndObject();
        }
        return JsonDocument.Parse(buffer.WrittenMemory).RootElement.Clone();
    }

    /// <summary>A short-circuit tool result: <c>{ "blocked": true, "message": … }</c>. The Ask page skips building a visualization from it.</summary>
    internal static JsonElement GuardrailResult(string message) => JsonSerializer.SerializeToElement(new JsonObject { ["blocked"] = true, ["message"] = message });

    /// <summary>True for a short-circuit result produced by a hook or by the tool-call budget.</summary>
    internal static bool IsBlocked(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Any(p => p.Name.Equals("blocked", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.True);

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>Input normalisation shared by the pre-hooks.</summary>
public static class InputSanitizer
{
    /// <summary>
    /// Removes characters that carry no visible meaning but can hide or smuggle instructions:
    /// C0/C1 controls (tab, CR and LF are kept), zero-width and bidi-override characters, the
    /// BOM, and the Unicode tag block (U+E0000–E007F, "ASCII smuggling"). Returns the same
    /// instance when nothing was removed.
    /// </summary>
    public static string StripInvisible(string text, out int removed)
    {
        removed = 0;
        StringBuilder? sb = null;
        var index = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsInvisible(rune.Value))
            {
                sb ??= new StringBuilder(text.Length).Append(text, 0, index);
                removed++;
            }
            else
            {
                sb?.Append(rune.ToString());
            }
            index += rune.Utf16SequenceLength;
        }
        return sb?.ToString() ?? text;
    }

    static bool IsInvisible(int c) =>
        c switch
        {
            '\t' or '\n' or '\r' => false,
            < 0x20 or 0x7F => true,
            >= 0x80 and <= 0x9F => true,
            0x00AD => true, // soft hyphen
            >= 0x200B and <= 0x200F => true, // zero-width space/joiners, LRM/RLM
            >= 0x202A and <= 0x202E => true, // bidi embeddings/overrides
            >= 0x2060 and <= 0x2064 => true, // word joiner, invisible operators
            >= 0x2066 and <= 0x2069 => true, // bidi isolates
            0xFEFF => true, // BOM / zero-width no-break space
            >= 0xE0000 and <= 0xE007F => true, // tag characters
            _ => false,
        };
}

public static class AgentGuardrailsExtensions
{
    /// <summary>
    /// Adds the agent pre/post hooks (ADR-014). Register it BEFORE <c>UseToolCallBudget</c>:
    /// run middleware registered first is outermost (so this opens the turn), while function
    /// middleware registered first is innermost (so the budget counts a call before these hooks
    /// decide whether to serve it from the repeated-call cache).
    /// </summary>
    public static AIAgentBuilder UseAgentGuardrails(this AIAgentBuilder builder, AgentGuardrailOptions options, ILogger logger)
    {
        var middleware = new AgentGuardrailsMiddleware(options, logger);
        return builder.Use(runFunc: middleware.RunAsync, runStreamingFunc: middleware.RunStreamingAsync).Use(middleware.InvokeToolAsync);
    }
}
