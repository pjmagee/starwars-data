using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services.AI;

/// <summary>
/// Applies the reasoning-effort policy (ADR-012) to every model call that flows through it.
///
/// <para><b>Fixed surfaces</b> (classifier, Holocron, character timelines) construct it with only a
/// <c>surfaceDefault</c> — every call gets that effort (empty = nothing sent, model default, request
/// unchanged).</para>
///
/// <para><b>Interactive surfaces</b> (AskAI, Copilot) also pass an <see cref="IHttpContextAccessor"/>
/// and a ceiling. Per request the client reads the user-requested level that
/// <see cref="AguiEnvelopeParserMiddleware"/> pinned on <see cref="CurrentRequestContext"/> from the
/// <c>[EFFORT: x]</c> envelope tag, and raises the effort only when the requester may elevate
/// (<see cref="IsElevationAllowed"/>: authenticated, which includes BYOK), clamped to the ceiling.
/// The client value is never trusted beyond that. It also strips the <c>[EFFORT: x]</c> tag from
/// user messages so the model never sees the control signal.</para>
///
/// <para>Sits inside <c>UseFunctionInvocation</c> so every tool-loop iteration gets the same effort,
/// and tags the effective level on <see cref="Activity.Current"/> as <see cref="ActivityTagName"/>.</para>
/// </summary>
public sealed partial class ReasoningEffortChatClient : DelegatingChatClient
{
    /// <summary>OTel tag carrying the effective effort ("default" when nothing is sent).</summary>
    public const string ActivityTagName = "starwars.reasoning_effort";

    readonly string? _surfaceDefault;
    readonly IHttpContextAccessor? _httpContextAccessor;
    readonly string? _maxRequestEffort;

    /// <param name="innerClient">The wrapped client.</param>
    /// <param name="surfaceDefault">This surface's configured effort (e.g. <c>Settings.AskReasoningEffort</c>).</param>
    /// <param name="httpContextAccessor">When set, per-request <c>[EFFORT:]</c> elevation is enabled.</param>
    /// <param name="maxRequestEffort">Ceiling for per-request elevation (<c>Settings.MaxRequestReasoningEffort</c>).</param>
    public ReasoningEffortChatClient(IChatClient innerClient, string? surfaceDefault, IHttpContextAccessor? httpContextAccessor = null, string? maxRequestEffort = null)
        : base(innerClient)
    {
        _surfaceDefault = surfaceDefault;
        _httpContextAccessor = httpContextAccessor;
        _maxRequestEffort = maxRequestEffort;
    }

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (msgs, opts) = Prepare(messages, options);
        return base.GetResponseAsync(msgs, opts, cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var (msgs, opts) = Prepare(messages, options);
        await foreach (var update in base.GetStreamingResponseAsync(msgs, opts, cancellationToken))
            yield return update;
    }

    (IEnumerable<ChatMessage> Messages, ChatOptions? Options) Prepare(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var effort = ResolveEffort();
        Activity.Current?.SetTag(ActivityTagName, effort ?? "default");

        if (_httpContextAccessor is not null)
            messages = StripEffortTags(messages);

        var applied = ReasoningEffortOptions.Apply(options, effort);

        // Elevated ("Think harder") requests also ask for a reasoning summary so the UI can show it
        // (issue #42). Surface-default requests stay byte-identical to before.
        if (effort is not null && ReasoningEffortOptions.Rank(effort) > Math.Max(ReasoningEffortOptions.Rank(_surfaceDefault), 0))
            applied = ReasoningEffortOptions.WithReasoningSummary(applied);

        return (messages, applied);
    }

    string? ResolveEffort()
    {
        if (_httpContextAccessor?.HttpContext is not { } http)
            return ReasoningEffortOptions.Resolve(_surfaceDefault, null, elevationAllowed: false, null);

        var requested = http.RequestServices?.GetService<CurrentRequestContext>()?.ReasoningEffort;
        return ReasoningEffortOptions.Resolve(_surfaceDefault, requested, IsElevationAllowed(http), _maxRequestEffort);
    }

    /// <summary>
    /// Whether the current request may raise reasoning effort above the surface default:
    /// authenticated users (the Frontend's <c>X-User-Id</c> header, ADR-001) — which covers BYOK,
    /// since BYOK requires sign-in — or a request the rate-limit middleware flagged as BYOK.
    /// Anonymous requests never elevate.
    /// </summary>
    public static bool IsElevationAllowed(HttpContext? http)
    {
        if (http is null)
            return false;
        if (http.Items.TryGetValue("HasByok", out var b) && b is true)
            return true;
        return !string.IsNullOrEmpty(http.Request.Headers["X-User-Id"].FirstOrDefault());
    }

    [GeneratedRegex(@"\[EFFORT:[^\]]*\]\s*", RegexOptions.IgnoreCase)]
    internal static partial Regex EffortTagRx();

    /// <summary>
    /// Returns the messages with any <c>[EFFORT: x]</c> tag removed from user text. Messages
    /// without the tag are passed through as the same instances (no copy).
    /// </summary>
    internal static IEnumerable<ChatMessage> StripEffortTags(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        List<ChatMessage>? result = null;
        for (var i = 0; i < list.Count; i++)
        {
            var m = list[i];
            if (m.Role == ChatRole.User && m.Contents.Any(c => c is TextContent t && t.Text?.Contains("[EFFORT:", StringComparison.OrdinalIgnoreCase) == true))
            {
                result ??= [.. list.Take(i)];
                var clone = m.Clone();
                // Drop provider raw representations: the adapter may prefer them over Contents.
                clone.RawRepresentation = null;
                clone.Contents = [.. m.Contents.Select(c => c is TextContent t && t.Text is not null ? CloneText(t, EffortTagRx().Replace(t.Text, "")) : c)];
                result.Add(clone);
            }
            else
            {
                result?.Add(m);
            }
        }
        return result ?? list;
    }

    static TextContent CloneText(TextContent original, string text) => new(text) { AdditionalProperties = original.AdditionalProperties, Annotations = original.Annotations };
}
