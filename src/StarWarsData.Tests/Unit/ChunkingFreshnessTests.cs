using StarWarsData.Models;
using StarWarsData.Models.Queries;
using StarWarsData.Tests.Infrastructure;

namespace StarWarsData.Tests.Unit;

/// <summary>
/// Issue #71 follow-up: the Admin dashboard warns when chunking has gone stale. The rule is
/// "work is pending and the newest chunk is older than Settings.ChunkingStaleWarningDays".
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class ChunkingFreshnessTests
{
    static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void OldNewestChunk_WithPendingPages_IsStale() => Assert.IsTrue(ChunkingFreshness.Evaluate(Now.AddDays(-32), pendingPages: 12_000, Now, thresholdDays: 3));

    [TestMethod]
    public void RecentNewestChunk_WithPendingPages_IsNotStale() => Assert.IsFalse(ChunkingFreshness.Evaluate(Now.AddHours(-7), pendingPages: 500, Now, thresholdDays: 3));

    [TestMethod]
    public void OldNewestChunk_NothingPending_IsNotStale() => Assert.IsFalse(ChunkingFreshness.Evaluate(Now.AddDays(-30), pendingPages: 0, Now, thresholdDays: 3));

    [TestMethod]
    public void NoChunksAtAll_WithPendingPages_IsStale() => Assert.IsTrue(ChunkingFreshness.Evaluate(null, pendingPages: 1, Now, thresholdDays: 3));

    [TestMethod]
    public void NoChunksAtAll_NothingPending_IsNotStale() => Assert.IsFalse(ChunkingFreshness.Evaluate(null, pendingPages: 0, Now, thresholdDays: 3));

    [TestMethod]
    public void ExactlyAtThreshold_IsNotStale_JustPast_IsStale()
    {
        Assert.IsFalse(ChunkingFreshness.Evaluate(Now.AddDays(-3), pendingPages: 10, Now, thresholdDays: 3));
        Assert.IsTrue(ChunkingFreshness.Evaluate(Now.AddDays(-3).AddSeconds(-1), pendingPages: 10, Now, thresholdDays: 3));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void ThresholdZeroOrLess_TurnsTheWarningOff(int threshold) => Assert.IsFalse(ChunkingFreshness.Evaluate(Now.AddDays(-365), pendingPages: 10_000, Now, threshold));

    [TestMethod]
    public void SettingsDefault_IsThreeDays() => Assert.AreEqual(3, new SettingsOptions().ChunkingStaleWarningDays);
}
