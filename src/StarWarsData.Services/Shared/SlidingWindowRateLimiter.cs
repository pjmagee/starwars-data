using System.Collections.Concurrent;

namespace StarWarsData.Services;

/// <summary>
/// In-memory per-client sliding-window rate limiter. A limit of 0 (or less) means unlimited.
/// Derived classes (<see cref="AskRateLimiter"/>, <see cref="SearchRateLimiter"/>) only supply the limits.
/// </summary>
public class SlidingWindowRateLimiter(int anonymousLimit, int authenticatedLimit, TimeSpan window, TimeProvider? timeProvider = null)
{
    readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    readonly ConcurrentDictionary<string, List<DateTime>> _requests = new();

    /// <summary>
    /// Tries to consume <paramref name="weight"/> units (default 1) from the client's window.
    /// A weighted request is admitted only if ALL its units fit — e.g. a "Think harder" request
    /// (weight 2, ADR-012) with one unit left is rejected and consumes nothing.
    /// </summary>
    public RateLimitResult TryAcquire(string clientId, bool isAuthenticated, int weight = 1)
    {
        var limit = isAuthenticated ? authenticatedLimit : anonymousLimit;
        weight = Math.Max(1, weight);

        // 0 = unlimited
        if (limit <= 0)
            return new RateLimitResult(true, 0, 0, null);

        var now = _time.GetUtcNow().UtcDateTime;
        var cutoff = now - window;

        var timestamps = _requests.GetOrAdd(clientId, _ => []);

        lock (timestamps)
        {
            timestamps.RemoveAll(t => t < cutoff);

            if (timestamps.Count + weight > limit)
            {
                // Wait until enough units expire for this request to fit (a weight larger
                // than the limit can never fit — report the full window).
                var sorted = timestamps.Order().ToList();
                var mustExpire = timestamps.Count + weight - limit;
                var retryAfter = mustExpire <= sorted.Count ? sorted[mustExpire - 1] + window - now : window;
                return new RateLimitResult(false, limit, Math.Max(0, limit - timestamps.Count), retryAfter);
            }

            for (var i = 0; i < weight; i++)
                timestamps.Add(now);
            return new RateLimitResult(true, limit, limit - timestamps.Count, null);
        }
    }

    /// <summary>
    /// Periodic cleanup of stale entries to prevent unbounded growth.
    /// </summary>
    public void Cleanup()
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - window;
        foreach (var kvp in _requests)
        {
            lock (kvp.Value)
            {
                kvp.Value.RemoveAll(t => t < cutoff);
                if (kvp.Value.Count == 0)
                    _requests.TryRemove(kvp.Key, out _);
            }
        }
    }
}

public record RateLimitResult(bool Allowed, int Limit, int Remaining, TimeSpan? RetryAfter);
