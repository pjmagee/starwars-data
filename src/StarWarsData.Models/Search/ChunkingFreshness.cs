namespace StarWarsData.Models.Queries;

/// <summary>
/// Is the nightly article-chunking job keeping up? Shown as a warning on the Admin dashboard so a
/// silently failing job (issue #71: a month of OOMs that nobody noticed) cannot go unseen again.
/// </summary>
public record ChunkingFreshness
{
    /// <summary>Newest <c>search.chunks.createdAt</c> (index-backed by <c>ix_createdAt</c>), or null when there are no chunks.</summary>
    public DateTime? NewestChunkAt { get; init; }

    /// <summary>Eligible pages that need chunking (never chunked, or chunked from older content).</summary>
    public int PendingPages { get; init; }

    /// <summary>Of <see cref="PendingPages"/>, pages whose chunks were written from older content.</summary>
    public int StalePages { get; init; }

    /// <summary><c>Settings.ChunkingStaleWarningDays</c> at the time of the check; 0 or less turns the warning off.</summary>
    public int ThresholdDays { get; init; }

    /// <summary>The <c>daily-article-chunking</c> recurring job's last run, or null when Hangfire has no record of it.</summary>
    public ChunkingJobStatus? LastJob { get; init; }

    /// <summary>When the numbers were computed (they are cached for a few minutes).</summary>
    public DateTime CheckedAt { get; init; }

    public bool IsStale { get; init; }

    /// <summary>
    /// The staleness rule: work is pending and nothing has been chunked for longer than
    /// <paramref name="thresholdDays"/> (or nothing has ever been chunked). No pending pages means
    /// an old newest chunk is fine: there was simply nothing to do.
    /// </summary>
    public static bool Evaluate(DateTime? newestChunkAt, int pendingPages, DateTime nowUtc, int thresholdDays)
    {
        if (thresholdDays <= 0 || pendingPages <= 0)
            return false;
        return newestChunkAt is not { } newest || nowUtc - newest > TimeSpan.FromDays(thresholdDays);
    }
}

/// <summary>Last execution of a Hangfire recurring job, as Hangfire stores it.</summary>
/// <param name="State">Hangfire state name of the last job (Succeeded, Failed, Processing, …).</param>
/// <param name="Error">The recurring job's own error, or the exception message of a Failed last job.</param>
public record ChunkingJobStatus(string? JobId, string? State, DateTime? LastExecution, string? Error);
