using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StarWarsData.Models;
using StarWarsData.Services.AI.RequestContext;

namespace StarWarsData.Services.AI;

/// <summary>
/// HTTP-level helpers for the "Think harder" feature on the AGUI endpoints (ADR-012): the
/// rate-limit weight of a request and its OTel tags. The per-model-call effort itself is
/// applied by <see cref="ReasoningEffortChatClient"/>, which shares
/// <see cref="ReasoningEffortOptions.Resolve"/> so both always agree.
/// </summary>
public static class ThinkHarderPolicy
{
    /// <summary>OTel tag for the raw, untrusted level the client asked for.</summary>
    public const string RequestedTagName = "starwars.reasoning_effort.requested";

    /// <summary>The configured default effort for the AGUI surface this request targets.</summary>
    public static string? SurfaceDefault(HttpContext context, SettingsOptions settings) =>
        context.Request.Path.StartsWithSegments("/copilot/stream") ? settings.CopilotReasoningEffort : settings.AskReasoningEffort;

    /// <summary>Effective effort for this request after the allow/clamp policy (null = not sent).</summary>
    public static string? EffectiveEffort(HttpContext context, SettingsOptions settings) =>
        ReasoningEffortOptions.Resolve(
            SurfaceDefault(context, settings),
            context.RequestServices?.GetService<CurrentRequestContext>()?.ReasoningEffort,
            ReasoningEffortChatClient.IsElevationAllowed(context),
            settings.MaxRequestReasoningEffort
        );

    /// <summary>
    /// Units this request consumes against the rate limiter: <see cref="SettingsOptions.ThinkHarderRateLimitWeight"/>
    /// when it actually elevates effort above the surface default, otherwise 1. Anonymous
    /// requests can't elevate, so a tag from them always costs 1. (BYOK/admin skip the limiter
    /// entirely upstream.)
    /// </summary>
    public static int RateLimitWeight(HttpContext context, SettingsOptions settings)
    {
        var elevated = ReasoningEffortOptions.IsElevated(
            SurfaceDefault(context, settings),
            context.RequestServices?.GetService<CurrentRequestContext>()?.ReasoningEffort,
            ReasoningEffortChatClient.IsElevationAllowed(context),
            settings.MaxRequestReasoningEffort
        );
        return elevated ? Math.Max(1, settings.ThinkHarderRateLimitWeight) : 1;
    }

    /// <summary>Tags requested + effective effort on the current (request) activity.</summary>
    public static void TagActivity(HttpContext context, SettingsOptions settings)
    {
        var activity = Activity.Current;
        if (activity is null)
            return;
        var requested = context.RequestServices?.GetService<CurrentRequestContext>()?.ReasoningEffort;
        if (requested is not null)
            activity.SetTag(RequestedTagName, requested);
        activity.SetTag(ReasoningEffortChatClient.ActivityTagName, EffectiveEffort(context, settings) ?? "default");
    }
}
