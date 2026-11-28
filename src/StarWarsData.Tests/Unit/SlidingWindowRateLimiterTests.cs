using StarWarsData.Services;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

[TestClass]
[TestCategory(TestTiers.Unit)]
public class SlidingWindowRateLimiterTests
{
    sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan by) => Now += by;
    }

    static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void AllowsUpToLimit_ThenRejectsWithRetryAfter()
    {
        var clock = new ManualTimeProvider(Start);
        var limiter = new SlidingWindowRateLimiter(2, 5, TimeSpan.FromMinutes(30), clock);

        Assert.AreEqual(new RateLimitResult(true, 2, 1, null), limiter.TryAcquire("a", false));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual(new RateLimitResult(true, 2, 0, null), limiter.TryAcquire("a", false));
        clock.Advance(TimeSpan.FromMinutes(5));

        // Oldest request (t=0) leaves the window at t=30; now is t=15.
        Assert.AreEqual(new RateLimitResult(false, 2, 0, TimeSpan.FromMinutes(15)), limiter.TryAcquire("a", false));
    }

    [TestMethod]
    public void WindowSlides_OldRequestsExpire()
    {
        var clock = new ManualTimeProvider(Start);
        var limiter = new SlidingWindowRateLimiter(1, 1, TimeSpan.FromMinutes(30), clock);

        Assert.IsTrue(limiter.TryAcquire("a", false).Allowed);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.IsFalse(limiter.TryAcquire("a", false).Allowed);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.IsTrue(limiter.TryAcquire("a", false).Allowed);
    }

    [TestMethod]
    public void AuthenticatedLimit_AndClientsAreIndependent()
    {
        var limiter = new SlidingWindowRateLimiter(1, 3, TimeSpan.FromMinutes(30), new ManualTimeProvider(Start));

        Assert.AreEqual(new RateLimitResult(true, 3, 2, null), limiter.TryAcquire("u", true));
        Assert.IsTrue(limiter.TryAcquire("anon", false).Allowed);
        Assert.IsFalse(limiter.TryAcquire("anon", false).Allowed);
        Assert.IsTrue(limiter.TryAcquire("other", false).Allowed);
    }

    [TestMethod]
    public void ZeroLimit_IsUnlimited()
    {
        var limiter = new SlidingWindowRateLimiter(0, 0, TimeSpan.FromMinutes(1));
        for (var i = 0; i < 100; i++)
            Assert.AreEqual(new RateLimitResult(true, 0, 0, null), limiter.TryAcquire("a", i % 2 == 0));
    }

    [TestMethod]
    public void Cleanup_DropsExpiredEntries()
    {
        var clock = new ManualTimeProvider(Start);
        var limiter = new SlidingWindowRateLimiter(1, 1, TimeSpan.FromMinutes(30), clock);

        limiter.TryAcquire("a", false);
        clock.Advance(TimeSpan.FromMinutes(31));
        limiter.Cleanup();
        Assert.AreEqual(new RateLimitResult(true, 1, 0, null), limiter.TryAcquire("a", false));
    }

    [TestMethod]
    public void SearchRateLimiter_KeepsFixedLimits()
    {
        var limiter = new SearchRateLimiter();
        Assert.AreEqual(3, limiter.TryAcquire("anon", false).Limit);
        Assert.AreEqual(10, limiter.TryAcquire("user", true).Limit);
    }
}
