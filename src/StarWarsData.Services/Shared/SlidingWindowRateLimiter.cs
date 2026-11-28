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

    public RateLimitResult TryAcquire(string clientId, bool isAuthenticated)
    {
        var limit = isAuthenticated ? authenticatedLimit : anonymousLimit;

        // 0 = unlimited
        if (limit <= 0)
            return new RateLimitResult(true, 0, 0, null);

        var now = _time.GetUtcNow().UtcDateTime;
        var cutoff = now - window;

        var timestamps = _requests.GetOrAdd(clientId, _ => []);

        lock (timestamps)
        {
            timestamps.RemoveAll(t => t < cutoff);

            if (timestamps.Count >= limit)
            {
                var oldestInWindow = timestamps.Min();
                var retryAfter = oldestInWindow + window - now;
                return new RateLimitResult(false, limit, 0, retryAfter);
            }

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
