using System.ClientModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace StarWarsData.Services.AI;

/// <summary>
/// Sends an explicit OpenAI <c>service_tier</c> on every Responses API call that flows through it
/// (ADR-012 amendment, issue #42).
///
/// <para>Microsoft.Extensions.AI 11 has no provider-neutral service-tier property on
/// <see cref="ChatOptions"/>, so the tier is set through
/// <see cref="ChatOptions.RawRepresentationFactory"/>: the factory returns an OpenAI
/// <see cref="CreateResponseOptions"/> with <see cref="CreateResponseOptions.ServiceTier"/> set,
/// and the M.E.AI OpenAI Responses adapter fills every other field on top of it. An existing
/// factory is preserved and its result is amended.</para>
///
/// <para>Without an explicit value OpenAI uses <c>auto</c> = the project's configured default tier.
/// The project's 2026 spend was billed entirely at Priority ("Fast") rates, so every surface now
/// sends a tier.</para>
///
/// <para><b>Flex fallback.</b> When the tier is <c>flex</c> and OpenAI answers
/// <c>429 Resource Unavailable</c> (not billed), <c>408</c>, or a <c>400</c> that names the service
/// tier (Flex is being retired and is not offered on newer models), the call is retried once with
/// <c>default</c>. Streaming calls only fall back before the first update arrives.</para>
/// </summary>
public sealed class ServiceTierChatClient : DelegatingChatClient
{
    /// <summary>OTel tag carrying the requested tier.</summary>
    public const string ActivityTagName = "starwars.service_tier";

    readonly string? _tier;

    /// <param name="innerClient">The wrapped client (an OpenAI Responses <see cref="IChatClient"/>).</param>
    /// <param name="serviceTier">
    /// <c>default | flex | priority | auto | scale</c> (case-insensitive). Null/empty = send nothing
    /// (the request is byte-identical to an unwrapped client and the project default applies).
    /// </param>
    public ServiceTierChatClient(IChatClient innerClient, string? serviceTier)
        : base(innerClient) => _tier = Normalize(serviceTier);

    /// <summary>Lower-cased, trimmed tier, or null when empty.</summary>
    public static string? Normalize(string? tier) => string.IsNullOrWhiteSpace(tier) ? null : tier.Trim().ToLowerInvariant();

    /// <summary>
    /// Returns <paramref name="options"/> with <paramref name="tier"/> applied through
    /// <see cref="ChatOptions.RawRepresentationFactory"/>. When the tier is null/empty the SAME instance is
    /// returned untouched. Otherwise the options are cloned (never mutates a shared agent-level
    /// <see cref="ChatOptions"/>).
    /// </summary>
    public static ChatOptions? Apply(ChatOptions? options, string? tier)
    {
        if (Normalize(tier) is not { } t)
            return options;

        var clone = options?.Clone() ?? new ChatOptions();
        var previous = clone.RawRepresentationFactory;
        clone.RawRepresentationFactory = client =>
        {
            var raw = previous?.Invoke(client);
            if (raw is not null and not CreateResponseOptions)
                return raw; // not the Responses adapter — leave it alone
            var responseOptions = (CreateResponseOptions?)raw ?? new CreateResponseOptions();
            responseOptions.ServiceTier = new ResponseServiceTier(t);
            return responseOptions;
        };
        return clone;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Activity.Current?.SetTag(ActivityTagName, _tier ?? "auto");
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        try
        {
            return await base.GetResponseAsync(list, Apply(options, _tier), cancellationToken);
        }
        catch (ClientResultException ex) when (_tier == "flex" && IsFlexUnavailable(ex))
        {
            Activity.Current?.SetTag(ActivityTagName, "default (flex fallback)");
            return await base.GetResponseAsync(list, Apply(options, "default"), cancellationToken);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Activity.Current?.SetTag(ActivityTagName, _tier ?? "auto");
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        var fallback = false;

        await using (var e = base.GetStreamingResponseAsync(list, Apply(options, _tier), cancellationToken).GetAsyncEnumerator(cancellationToken))
        {
            bool hasFirst;
            try
            {
                hasFirst = await e.MoveNextAsync();
            }
            catch (ClientResultException ex) when (_tier == "flex" && IsFlexUnavailable(ex))
            {
                hasFirst = false;
                fallback = true;
            }

            if (!fallback)
            {
                if (!hasFirst)
                    yield break;
                yield return e.Current;
                while (await e.MoveNextAsync())
                    yield return e.Current;
                yield break;
            }
        }

        Activity.Current?.SetTag(ActivityTagName, "default (flex fallback)");
        await foreach (var update in base.GetStreamingResponseAsync(list, Apply(options, "default"), cancellationToken))
            yield return update;
    }

    /// <summary>
    /// True for the Flex failures that should fall back to the standard tier: 429 (resource
    /// unavailable, not billed), 408 (timeout) and a 400 that mentions the service tier (Flex not
    /// offered for this model / retired).
    /// </summary>
    internal static bool IsFlexUnavailable(ClientResultException ex) =>
        ex.Status is 429 or 408 || (ex.Status == 400 && (ex.Message.Contains("service_tier", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("flex", StringComparison.OrdinalIgnoreCase)));
}
