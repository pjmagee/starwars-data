using Microsoft.AspNetCore.Mvc;
using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;
using StarWarsData.Services;

namespace StarWarsData.ApiService.Controllers;

[ApiController]
[Route("[controller]")]
public class CategoriesController(RecordService recordService) : ControllerBase
{
    [HttpGet]
    public async Task<IEnumerable<string>> Get(CancellationToken ct) => await recordService.GetCollectionNames(ct);

    // Allow categories that may contain slashes (e.g., template URLs)
    [HttpGet("{*category}")]
    public async Task<PagedResult<Infobox>> Get(
        string category,
        [FromQuery] QueryParams queryParams,
        [FromQuery] Continuity? continuity = null,
        [FromQuery] Realm? realm = null,
        CancellationToken ct = default
    ) => await recordService.GetCollectionResult(category, searchText: queryParams.Search, page: queryParams.Page, pageSize: queryParams.PageSize, continuity: continuity, realm: realm, token: ct);
}
