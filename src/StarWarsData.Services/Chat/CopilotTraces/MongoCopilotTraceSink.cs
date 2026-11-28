using Microsoft.Extensions.Options;
using MongoDB.Driver;
using StarWarsData.Models;
using StarWarsData.Models.Entities;

namespace StarWarsData.Services.Chat.CopilotTraces;

/// <summary>
/// Appends Copilot traces to <c>chat.copilot_traces</c> in the app database
/// (<see cref="SettingsOptions.DatabaseName"/>). Insert-only; rows are removed by the TTL index
/// on <c>expiresAt</c> (migration 0020). Read access is for analysis tooling — nothing in the
/// product reads this collection, and it is not exposed to the agents.
/// </summary>
public sealed class MongoCopilotTraceSink(IMongoClient mongoClient, IOptions<SettingsOptions> settings) : ICopilotTraceSink
{
    readonly IMongoCollection<CopilotTrace> _traces = mongoClient.GetDatabase(settings.Value.DatabaseName).GetCollection<CopilotTrace>(Collections.CopilotTraces);

    public Task WriteAsync(CopilotTrace trace, CancellationToken ct) => _traces.InsertOneAsync(trace, cancellationToken: ct);
}
