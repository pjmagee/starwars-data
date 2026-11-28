using Microsoft.Extensions.Options;
using StarWarsData.Models;

namespace StarWarsData.Services;

/// <summary>
/// In-memory rate limiter for the Ask AI endpoint.
/// Limits are configured via Settings:RateLimitAnonymous, Settings:RateLimitAuthenticated,
/// and Settings:RateLimitWindowMinutes in appsettings.json. Set to 0 for unlimited.
/// </summary>
public class AskRateLimiter(IOptions<SettingsOptions> options)
    : SlidingWindowRateLimiter(options.Value.RateLimitAnonymous, options.Value.RateLimitAuthenticated, TimeSpan.FromMinutes(options.Value.RateLimitWindowMinutes));
