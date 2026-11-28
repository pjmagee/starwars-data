namespace StarWarsData.Services;

/// <summary>
/// In-memory rate limiter for the semantic search endpoint.
/// Same limits as Ask AI but a separate sliding window.
/// Anonymous: 3 requests per 30 minutes.
/// Authenticated (no BYOK): 10 requests per 30 minutes.
/// Authenticated with BYOK or admin: unlimited (not checked).
/// </summary>
public class SearchRateLimiter() : SlidingWindowRateLimiter(anonymousLimit: 3, authenticatedLimit: 10, window: TimeSpan.FromMinutes(30));
