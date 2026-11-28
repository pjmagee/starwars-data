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
public readonly record struct ContinuityScope(Continuity? Filter, ContinuitySource Source)
{
    public static readonly ContinuityScope All = new(null, ContinuitySource.None);

    /// <summary>The value the string-typed query-service APIs expect: "Canon", "Legends" or null.</summary>
    public string? Arg => Filter?.ToString();

    /// <summary>True when a filter is active and it came from the site rather than the model.</summary>
    public bool IsAmbient => Filter is not null && Source == ContinuitySource.Ambient;

    /// <summary>The same scope with the filter removed (used by self-recovery broadening).</summary>
    public ContinuityScope Broadened() => new(null, Source);
}

public enum ContinuitySource
{
    None,
    Ambient,
    Explicit,
}

public static class ToolFilterContextExtensions
{
    /// <summary>
    /// THE shared continuity rule for every agent tool (spec 046 FR-3):
    /// <list type="bullet">
    ///   <item>explicit <c>Canon</c> / <c>Legends</c> wins;</item>
    ///   <item>explicit <c>Both</c> / <c>All</c> / <c>Any</c> means "no filter" and also wins over the ambient filter;</item>
    ///   <item>no (or an unrecognised) argument falls back to the ambient site filter;</item>
    ///   <item>no ambient filter either means no filter.</item>
    /// </list>
    /// </summary>
    public static ContinuityScope ResolveContinuity(this IToolFilterContext? context, string? explicitArg)
    {
        if (!string.IsNullOrWhiteSpace(explicitArg))
        {
            var arg = explicitArg.Trim();
            if (arg.Equals("Both", StringComparison.OrdinalIgnoreCase) || arg.Equals("All", StringComparison.OrdinalIgnoreCase) || arg.Equals("Any", StringComparison.OrdinalIgnoreCase))
                return new ContinuityScope(null, ContinuitySource.Explicit);
            if (Enum.TryParse<Continuity>(arg, ignoreCase: true, out var parsed) && parsed is Continuity.Canon or Continuity.Legends)
                return new ContinuityScope(parsed, ContinuitySource.Explicit);
            // Unrecognised value: do not let a typo silently widen past the user's filter.
        }

        return context?.Continuity is { } ambient and (Continuity.Canon or Continuity.Legends) ? new ContinuityScope(ambient, ContinuitySource.Ambient) : ContinuityScope.All;
    }

    /// <summary>Ambient realm (no per-tool override exists today).</summary>
    public static Realm? ResolveRealm(this IToolFilterContext? context) => context?.Realm is { } realm and not Realm.Unknown ? realm : null;
}
