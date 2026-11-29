using Microsoft.AspNetCore.Mvc;
using StarWarsData.Services.AI.Agents.Holocron;

namespace StarWarsData.Admin.Controllers;

/// <summary>
/// Holocron staleness tools (issue #69). Both endpoints default to a dry run that reports
/// counts and writes nothing; pass <c>?dryRun=false</c> to apply.
/// </summary>
[ApiController]
[Route("api/admin/holocron/staleness")]
public class HolocronStalenessController(HolocronStalenessService staleness) : ControllerBase
{
    /// <summary>
    /// Re-check every Stale enrichment against its evidence and set the ones that still hold back
    /// to Active (with an <c>EnrichmentReactivated</c> event). Never touches orphans or enrichments
    /// a newer one replaced. Idempotent.
    /// </summary>
    [HttpPost("reevaluate")]
    public async Task<ActionResult<StaleReevaluationSummary>> Reevaluate([FromQuery] bool dryRun = true, CancellationToken ct = default) => Ok(await staleness.ReevaluateStaleAsync(dryRun, ct));

    /// <summary>Run the daily staleness sweep over Active enrichments now.</summary>
    [HttpPost("sweep")]
    public async Task<ActionResult<StalenessSweepSummary>> Sweep([FromQuery] bool dryRun = true, CancellationToken ct = default) => Ok(await staleness.RunSweepAsync(dryRun, ct));
}
