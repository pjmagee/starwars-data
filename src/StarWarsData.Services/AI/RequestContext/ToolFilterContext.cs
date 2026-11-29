using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.AI.RequestContext;

/// <summary>
/// The ambient global-filter state an agent tool should default to when the model did not
/// pass an explicit argument. One abstraction for every toolkit (GraphRAG, KGAnalytics,
/// DataExplorer) so "continuity is applied automatically" is true everywhere — spec 046 FR-3,
/// ADR-008, ADR-013.
/// </summary>
public interface IToolFilterContext
{
    /// <summary>Active continuity filter. Null = no filter ("Both").</summary>
    Continuity? Continuity { get; }

    /// <summary>Active realm filter. Null = no filter.</summary>
    Realm? Realm { get; }
}

/// <summary>
/// Reads the request-scoped <see cref="ICurrentRequestContext"/> pinned by
/// <see cref="AguiEnvelopeParserMiddleware"/>. Outside an HTTP request (background jobs,
/// tests that construct toolkits directly) both filters are null — today's no-filter behaviour.
/// </summary>
public sealed class HttpToolFilterContext(IHttpContextAccessor? httpContextAccessor) : IToolFilterContext
{
    ICurrentRequestContext? Current => httpContextAccessor?.HttpContext?.RequestServices.GetService<ICurrentRequestContext>();

    public Continuity? Continuity => Current?.Continuity;

    public Realm? Realm => Current?.Realm;
}

/// <summary>Fixed filter values — for tests and background jobs that scope a run to one continuity.</summary>
public sealed class FixedToolFilterContext(Continuity? continuity = null, Realm? realm = null) : IToolFilterContext
{
    public static readonly FixedToolFilterContext None = new();

    public Continuity? Continuity { get; } = continuity is Models.Entities.Continuity.Canon or Models.Entities.Continuity.Legends ? continuity : null;

    public Realm? Realm { get; } = realm is Models.Entities.Realm.Unknown ? null : realm;
}

/// <summary>
/// The continuity a tool call actually runs with, plus where it came from so the tool can
/// say so in its result ("Canon filter from the site applied").
/// </summary>
/// <param name="Filter">Canon or Legends to filter; null for no filter.</param>
/// <param name="Source">Who decided: the model's explicit argument, the ambient site filter, or nobody.</param>
/// <param name="IgnoredArgument">
/// The model's explicit argument when it asked for something other than the site filter and
/// the tool is not allowed to leave it (<see cref="ContinuityUse.Scoped"/>). Null otherwise.
/// </param>
/// <param name="WidenedPast">
/// The site filter the model explicitly stepped outside of on an entity lookup
/// (<see cref="ContinuityUse.Lookup"/>). Null otherwise.
/// </param>
/// <param name="SiteFiltered">True when the site itself is filtered to Canon or Legends for this request.</param>
public readonly record struct ContinuityScope(Continuity? Filter, ContinuitySource Source, string? IgnoredArgument = null, Continuity? WidenedPast = null, bool SiteFiltered = false)
{
    public static readonly ContinuityScope All = new(null, ContinuitySource.None);

    /// <summary>The value the string-typed query-service APIs expect: "Canon", "Legends" or null.</summary>
    public string? Arg => Filter?.ToString();

    /// <summary>True when a filter is active and it came from the site rather than the model.</summary>
    public bool IsAmbient => Filter is not null && Source == ContinuitySource.Ambient;

    /// <summary>The same scope with the filter removed (used by self-recovery broadening).</summary>
    public ContinuityScope Broadened() => new(null, Source);

    /// <summary>
    /// Sentence for an empty or filtered result: which filter applied and — truthfully — whether
    /// passing <c>continuity</c> could change it. Under a site filter it cannot, so the model is
    /// told to say so instead of retrying. Empty when no filter applied.
    /// </summary>
    public string FilterHint =>
        Filter is not { } c ? ""
        : SiteFiltered ? $" The site is filtered to {c}, so only {c} was searched; other continuities are out of scope for this request — say so rather than retrying."
        : $" Only {c} was searched (your continuity argument); omit it to include every continuity.";

    /// <summary>
    /// What the tool result must say when the model's continuity argument did not simply apply:
    /// it was ignored (scoped tools) or it widened a lookup past the site filter. Null when there
    /// is nothing to report.
    /// </summary>
    public string? PolicyNote =>
        IgnoredArgument is { } ignored && Filter is { } kept
            ? $"continuity=\"{ignored}\" was ignored: the site is filtered to {kept}, and this tool never leaves the site filter. The result is {kept} only — present it as {kept}."
        : WidenedPast is { } site
            ? $"The site is filtered to {site}, but this lookup was widened at your request. Say which continuity each result you use comes from; counts, charts and graphs stay {site}."
        : null;

    /// <summary><paramref name="note"/> with <see cref="PolicyNote"/> appended (either may be null).</summary>
    public string? WithPolicyNote(string? note) =>
        PolicyNote is not { } policy ? note
        : string.IsNullOrWhiteSpace(note) ? policy
        : note + " " + policy;
}

public enum ContinuitySource
{
    None,
    Ambient,
    Explicit,
}

/// <summary>What a tool does with the answer, which decides whether the model may leave the site's continuity filter.</summary>
public enum ContinuityUse
{
    /// <summary>
    /// Aggregations, lists, searches and render descriptors (the default): the site filter is a
    /// hard bound. An explicit argument can only narrow when the site shows both continuities.
    /// </summary>
    Scoped,

    /// <summary>
    /// Entity lookups (<c>search_entities</c>, <c>get_entity_details</c>): an explicit argument
    /// may widen past the site filter, and the result says so.
    /// </summary>
    Lookup,
}

public static class ToolFilterContextExtensions
{
    /// <summary>
    /// THE shared continuity rule for every agent tool (spec 046 FR-3, ADR-013 as amended 2026-11-28):
    /// <list type="bullet">
    ///   <item>no site filter: an explicit <c>Canon</c> / <c>Legends</c> narrows, anything else means no filter;</item>
    ///   <item>site filter active, no (or an unrecognised, or the same) argument: the site filter;</item>
    ///   <item>site filter active, the argument asks for something else (<c>Both</c>, or the other
    ///   continuity): <see cref="ContinuityUse.Lookup"/> tools honour it and report
    ///   <see cref="ContinuityScope.WidenedPast"/>; every other tool keeps the site filter and
    ///   reports <see cref="ContinuityScope.IgnoredArgument"/>. A chart titled "Canon" can
    ///   therefore never count Legends, whatever the model passes.</item>
    /// </list>
    /// </summary>
    public static ContinuityScope ResolveContinuity(this IToolFilterContext? context, string? explicitArg, ContinuityUse use = ContinuityUse.Scoped)
    {
        Continuity? ambient = context?.Continuity is { } site and (Continuity.Canon or Continuity.Legends) ? site : null;

        var hasExplicit = false;
        Continuity? requested = null;
        string? spelling = null;
        if (!string.IsNullOrWhiteSpace(explicitArg))
        {
            var arg = explicitArg.Trim();
            if (arg.Equals("Both", StringComparison.OrdinalIgnoreCase) || arg.Equals("All", StringComparison.OrdinalIgnoreCase) || arg.Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                hasExplicit = true;
                spelling = "Both";
            }
            else if (Enum.TryParse<Continuity>(arg, ignoreCase: true, out var parsed) && parsed is Continuity.Canon or Continuity.Legends)
            {
                hasExplicit = true;
                requested = parsed;
                spelling = parsed.ToString();
            }
            // Unrecognised value: do not let a typo silently widen past the user's filter.
        }

        if (ambient is null)
            return hasExplicit ? new ContinuityScope(requested, ContinuitySource.Explicit) : ContinuityScope.All;
        if (!hasExplicit)
            return new ContinuityScope(ambient, ContinuitySource.Ambient, SiteFiltered: true);
        if (requested == ambient)
            return new ContinuityScope(ambient, ContinuitySource.Explicit, SiteFiltered: true);

        // The model asked to leave the site filter.
        Guardrails.GuardrailTelemetry.Record(
            null,
            Guardrails.GuardrailTelemetry.Names.Continuity,
            use == ContinuityUse.Lookup ? "lookup_widened" : "clamped",
            $"site={ambient}; argument={spelling}",
            Microsoft.Extensions.Logging.LogLevel.Information
        );
        return use == ContinuityUse.Lookup
            ? new ContinuityScope(requested, ContinuitySource.Explicit, WidenedPast: ambient, SiteFiltered: true)
            : new ContinuityScope(ambient, ContinuitySource.Ambient, IgnoredArgument: spelling, SiteFiltered: true);
    }

    /// <summary>Ambient realm (no per-tool override exists today).</summary>
    public static Realm? ResolveRealm(this IToolFilterContext? context) => context?.Realm is { } realm and not Realm.Unknown ? realm : null;
}
