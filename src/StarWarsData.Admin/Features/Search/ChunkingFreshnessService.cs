using Hangfire;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.Options;
using StarWarsData.Models;
using StarWarsData.Models.Queries;
using StarWarsData.Services;

namespace StarWarsData.Admin.Features.Search;

/// <summary>
/// Chunking staleness check for the Admin dashboard (issue #71). Combines the newest chunk time,
/// the pending page count and the last <see cref="RecurringJobId"/> run, and keeps the result for
/// <c>Settings.ChunkingFreshnessCacheMinutes</c> because counting pending pages scans
/// <c>raw.pages</c>.
/// </summary>
public sealed class ChunkingFreshnessService(IServiceScopeFactory scopeFactory, IOptions<SettingsOptions> settings, ILogger<ChunkingFreshnessService> logger)
{
    /// <summary>Hangfire recurring job id of the nightly chunking run (registered in Program.cs).</summary>
    public const string RecurringJobId = "daily-article-chunking";

    readonly SemaphoreSlim _gate = new(1, 1);
    ChunkingFreshness? _cached;

    public async Task<ChunkingFreshness> GetAsync(bool refresh, CancellationToken ct)
    {
        var ttl = TimeSpan.FromMinutes(Math.Max(0, settings.Value.ChunkingFreshnessCacheMinutes));
        if (!refresh && _cached is { } hit && DateTime.UtcNow - hit.CheckedAt < ttl)
            return hit;

        await _gate.WaitAsync(ct);
        try
        {
            // Another caller may have refreshed it while this one waited.
            if (!refresh && _cached is { } fresh && DateTime.UtcNow - fresh.CheckedAt < ttl)
                return fresh;

            await using var scope = scopeFactory.CreateAsyncScope();
            var chunking = scope.ServiceProvider.GetRequiredService<ArticleChunkingService>();
            var (newest, pending, stale) = await chunking.GetFreshnessInputsAsync(ct);
            var now = DateTime.UtcNow;
            var threshold = settings.Value.ChunkingStaleWarningDays;

            _cached = new ChunkingFreshness
            {
                NewestChunkAt = newest,
                PendingPages = pending,
                StalePages = stale,
                ThresholdDays = threshold,
                LastJob = ReadLastJob(),
                CheckedAt = now,
                IsStale = ChunkingFreshness.Evaluate(newest, pending, now, threshold),
            };
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Last run of the recurring chunking job from Hangfire storage; null if unknown.</summary>
    ChunkingJobStatus? ReadLastJob()
    {
        try
        {
            using var connection = JobStorage.Current.GetConnection();
            var job = connection.GetRecurringJobs([RecurringJobId]).FirstOrDefault(j => !j.Removed);
            if (job is null)
                return null;

            var error = job.Error;
            if (error is null && job.LastJobState == FailedState.StateName && job.LastJobId is not null)
            {
                var failed = JobStorage.Current.GetMonitoringApi().JobDetails(job.LastJobId)?.History?.FirstOrDefault(h => h.StateName == FailedState.StateName);
                error = failed?.Data is { } data && data.TryGetValue("ExceptionMessage", out var message) ? message : failed?.Reason;
            }

            return new ChunkingJobStatus(job.LastJobId, job.LastJobState, job.LastExecution, error);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the {JobId} recurring job from Hangfire", RecurringJobId);
            return null;
        }
    }
}
