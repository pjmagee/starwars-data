using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// Output guardrail for the assistant's own text (ADR-014). Sits directly BELOW
/// <see cref="FunctionInvokingChatClient"/>, so it sees every model iteration of a turn
/// separately and can correct one without the tool loop noticing:
///
/// <list type="number">
///   <item><b>Protocol leak.</b> Each iteration's text runs through
///     <see cref="AssistantTextGuard"/>: tool-call syntax is never forwarded. When an
///     iteration leaked and issued no real tool call, the model is called ONCE more for this
///     turn with a corrective note (it usually meant to call tools); any later leak is only
///     scrubbed.</item>
///   <item><b>Links.</b> Markdown links in the text are verified against the turn's
///     <see cref="ToolEvidence"/> and stripped or repointed in the stream.</item>
///   <item><b>Render expected</b> (<see cref="AgentGuardrailOptions.ExpectRender"/>). When the
///     final iteration is plain text but the turn must end with a <c>render_*</c> call, ONE
///     follow-up model call is made with only the render tools on offer; the plain text is
///     withheld and only shown if that follow-up yields nothing.</item>
/// </list>
///
/// <para><b>Why this works with AG-UI streaming.</b> AG-UI text is append-only — a delta
/// that has been sent cannot be replaced. So nothing is ever sent before it is judged:
/// in <see cref="AssistantTextMode.Streamed"/> mode only the undecidable tail is held back
/// (a marker prefix, a link in progress); in <see cref="AssistantTextMode.Buffered"/> mode
/// the whole iteration's text is held, which is free for an agent whose answer travels in
/// tool calls. Corrective calls are bounded per turn through <see cref="AgentTurnState"/>.</para>
/// </summary>
public sealed class OutputGuardrailChatClient(IChatClient innerClient, AgentGuardrailOptions options, ILogger? logger = null) : DelegatingChatClient(innerClient)
{
    internal const string LeakRetryNote =
        "GUARDRAIL NOTE (not from the user): your previous reply contained raw tool-call syntax written as plain text, so it was discarded and the user did not see it. "
        + "If you need a tool, call it through the function-calling interface. Otherwise answer the user directly in prose. Never write tool names, JSON arguments or protocol tokens in your answer, and do not mention this note.";

    internal const string LeakFallbackMessage = "I ran into a formatting problem while preparing that answer. Please ask again.";

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? chatOptions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var turn = AgentTurnState.Current;
        var original = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        IEnumerable<ChatMessage> request = original;
        var requestOptions = chatOptions;

        var leaks = new ProtocolLeakDetector(chatOptions?.Tools);
        var links = turn is null ? null : new LinkVerifier(turn.Evidence);
        var buffered = options.TextMode == AssistantTextMode.Buffered;
        var localLeakRetryUsed = false;

        // Text of an attempt that a corrective call replaced; shown only if the correction produced nothing.
        string? replacedText = null;
        ChatResponseUpdate? replacedTemplate = null;
        var anyTextShown = false;
        var leakSeen = false;

        while (true)
        {
            var guard = new AssistantTextGuard(leaks, links);
            var held = new StringBuilder(); // buffered-mode text awaiting the end-of-iteration decision
            var shown = new StringBuilder(); // text forwarded to the caller during this attempt
            ChatResponseUpdate? textTemplate = null;
            var sawToolCall = false;

            await foreach (var update in base.GetStreamingResponseAsync(request, requestOptions, cancellationToken))
            {
                string? delta = null;
                List<AIContent>? others = null;
                var toolCallHere = false;
                foreach (var content in update.Contents)
                {
                    if (content is TextContent text)
                    {
                        delta += text.Text;
                        continue;
                    }
                    toolCallHere |= content is FunctionCallContent;
                    (others ??= []).Add(content);
                }

                if (delta is null && !toolCallHere)
                {
                    yield return update; // reasoning, usage, metadata — untouched
                    continue;
                }

                var release = "";
                if (delta is not null)
                {
                    textTemplate ??= update;
                    var safe = guard.Push(delta);
                    if (buffered && !sawToolCall)
                        held.Append(safe);
                    else
                        release = safe;
                }

                if (toolCallHere && !sawToolCall)
                {
                    // A real tool call ends the "is this the final answer?" question: whatever text
                    // preceded it is narration, so release it (scrubbed) ahead of the call.
                    sawToolCall = true;
                    release = held.Append(release).Append(guard.Flush()).ToString();
                    held.Clear();
                }

                if (release.Length > 0)
                    shown.Append(release);
                if (release.Length == 0 && others is null && update.FinishReason is null)
                    continue; // text-only update whose text is entirely held back

                yield return WithContents(update, release, others);
            }

            var tail = guard.Flush();
            ReportLinkChanges(guard, turn);

            if (guard.LeakDetected)
            {
                leakSeen = true;
                var canRetry = !sawToolCall && (turn?.TryUseLeakRetry() ?? !localLeakRetryUsed);
                GuardrailTelemetry.Record(
                    logger,
                    GuardrailTelemetry.Names.ProtocolLeak,
                    canRetry ? "retried" : "scrubbed",
                    $"kind={guard.LeakKind}; toolCallInSameIteration={sawToolCall}",
                    turn: turn
                );
                if (canRetry)
                {
                    localLeakRetryUsed = true;
                    // Keep what the user has already seen in the model's context so it continues
                    // rather than repeats; buffered text was never shown, so it is simply dropped.
                    var seen = shown.ToString();
                    anyTextShown |= seen.Length > 0;
                    request =
                        seen.Trim().Length > 0
                            ? [.. original, new ChatMessage(ChatRole.Assistant, seen), new ChatMessage(ChatRole.System, LeakRetryNote)]
                            : [.. original, new ChatMessage(ChatRole.System, LeakRetryNote)];
                    requestOptions = chatOptions;
                    continue;
                }
            }

            if (buffered && !sawToolCall)
            {
                held.Append(tail);
                tail = "";
            }

            if (!sawToolCall && replacedText is null && TryPlanRenderFollowUp(turn, chatOptions, out var renderTools, out var note))
            {
                var plainAnswer = held.ToString();
                replacedText = plainAnswer;
                replacedTemplate = textTemplate;
                GuardrailTelemetry.Record(
                    logger,
                    GuardrailTelemetry.Names.RenderExpected,
                    "follow_up",
                    $"prefer={turn!.PreferMode ?? "auto"}; toolCalls={turn.ToolCallCount}; plainTextChars={plainAnswer.Length}",
                    LogLevel.Information,
                    turn
                );
                turn.EndAfterNextRender = true;
                request =
                    plainAnswer.Trim().Length > 0
                        ? [.. original, new ChatMessage(ChatRole.Assistant, plainAnswer), new ChatMessage(ChatRole.System, note)]
                        : [.. original, new ChatMessage(ChatRole.System, note)];
                requestOptions = chatOptions!.Clone();
                requestOptions.Tools = renderTools;
                requestOptions.ToolMode = ChatToolMode.RequireAny;
                continue;
            }

            // ── Final attempt: release whatever is still held ──
            var finalText = held.Append(tail).ToString();
            if (!sawToolCall && finalText.Trim().Length == 0 && replacedText is { Length: > 0 })
            {
                // The corrective call produced neither a tool call nor text — fall back to the
                // (already scrubbed) plain answer it was meant to replace.
                finalText = replacedText;
                textTemplate ??= replacedTemplate;
                GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.RenderExpected, "fallback_text", turn: turn);
            }
            anyTextShown |= shown.ToString().Trim().Length > 0 || finalText.Trim().Length > 0;

            if (!sawToolCall && !anyTextShown && leakSeen)
            {
                // Everything the model said was protocol text, even after the retry. Say something honest.
                finalText = LeakFallbackMessage;
                GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.ProtocolLeak, "fallback_message", turn: turn);
            }

            if (finalText.Length > 0)
                yield return NewTextUpdate(textTemplate, finalText);
            yield break;
        }
    }

    /// <summary>
    /// Decides whether this turn must still end with a render and, if so, which tools to offer.
    /// Bounded: at most once per turn, never past the tool-call budget, never without a render tool.
    /// </summary>
    bool TryPlanRenderFollowUp(AgentTurnState? turn, ChatOptions? chatOptions, out IList<AITool> renderTools, out string note)
    {
        renderTools = [];
        note = "";
        if (!options.ExpectRender || turn is null || chatOptions?.Tools is not { Count: > 0 } tools)
            return false;
        if (turn.HasRendered || !turn.HasToolBudget)
            return false;

        var preferred = AgentGuardrailOptions.RenderToolForMode(turn.PreferMode);
        var expected = preferred is not null || turn.VisualIntent || turn.ToolCallCount > 0;
        if (!expected)
            return false; // conversational turn (greeting, refusal) — plain text is the right answer

        renderTools = [.. tools.Where(t => AgentGuardrailOptions.IsRenderTool(t.Name))];
        if (renderTools.Count == 0)
            return false;
        if (preferred is not null && renderTools.All(t => t.Name != preferred))
            preferred = null;

        if (!turn.TryUseRenderFollowUp())
            return false;

        note = RenderFollowUpNote(preferred);
        return true;
    }

    internal static string RenderFollowUpNote(string? preferredTool)
    {
        var which = preferredTool is null
            ? $"Call the render tool that fits the answer ({ToolNames.Component.RenderMarkdown} for prose)."
            : $"The user selected a display mode, so call {preferredTool} if the data you already have supports it; if it does not, call {ToolNames.Component.RenderMarkdown} and say what is missing.";
        return "GUARDRAIL NOTE (not from the user): answers on this page are delivered through a render tool, but you replied in plain text, so the user has not seen it. "
            + which
            + " Use only data already returned by tools in this conversation — do not invent values. Make exactly one render call and write nothing else. Do not mention this note.";
    }

    void ReportLinkChanges(AssistantTextGuard guard, AgentTurnState? turn)
    {
        foreach (var (reason, url, text) in guard.LinkChanges)
            GuardrailTelemetry.Record(logger, GuardrailTelemetry.Names.Link, reason, $"text=\"{text}\" target={url}", turn: turn);
    }

    /// <summary>Copy of <paramref name="update"/> carrying the released text (if any) followed by its non-text contents.</summary>
    static ChatResponseUpdate WithContents(ChatResponseUpdate update, string text, List<AIContent>? others)
    {
        var clone = update.Clone();
        var contents = new List<AIContent>((others?.Count ?? 0) + 1);
        if (text.Length > 0)
            contents.Add(new TextContent(text));
        if (others is not null)
            contents.AddRange(others);
        clone.Contents = contents;
        return clone;
    }

    /// <summary>A text update that continues the message <paramref name="template"/> belongs to (same ids), or a fresh one.</summary>
    static ChatResponseUpdate NewTextUpdate(ChatResponseUpdate? template, string text)
    {
        if (template is null)
            return new ChatResponseUpdate(ChatRole.Assistant, text) { MessageId = "msg_guard_" + Guid.NewGuid().ToString("N")[..12] };
        var clone = template.Clone();
        clone.Contents = [new TextContent(text)];
        clone.Role ??= ChatRole.Assistant;
        clone.FinishReason = null;
        return clone;
    }
}

public static class OutputGuardrailChatClientExtensions
{
    /// <summary>
    /// Adds <see cref="OutputGuardrailChatClient"/>. Call it immediately AFTER
    /// <c>UseFunctionInvocation(...)</c> so it wraps each model iteration, not the whole tool loop.
    /// </summary>
    public static ChatClientBuilder UseOutputGuardrails(this ChatClientBuilder builder, AgentGuardrailOptions options, ILogger? logger = null) =>
        builder.Use(inner => new OutputGuardrailChatClient(inner, options, logger));
}
