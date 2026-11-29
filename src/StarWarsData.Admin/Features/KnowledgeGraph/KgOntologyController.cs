using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Admin.Controllers;

/// <summary>
/// Read-only view of the newest <c>kg.ontology</c> build (spec 048 phase 1, issue #62): the
/// data-quality issues Phase 5 found, for the Admin ontology page.
/// </summary>
[ApiController]
[Route("api/admin/kg/ontology")]
public class KgOntologyController(IMongoClient mongoClient, IOptions<SettingsOptions> settings) : ControllerBase
{
    [HttpGet("issues")]
    public async Task<ActionResult<KgOntologyIssueReport>> GetIssues(CancellationToken ct)
    {
        var report = await KgOntologyProvider.LoadIssueReportAsync(mongoClient.GetDatabase(settings.Value.DatabaseName), ct);
        return report is null ? NotFound(new { error = "kg.ontology is empty: run Phase 5 (Build Infobox Graph) to generate it." }) : Ok(report);
    }
}
