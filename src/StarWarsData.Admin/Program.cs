using Hangfire;
using Hangfire.Mongo;
using Hangfire.Mongo.Migration.Strategies;
using Hangfire.Mongo.Migration.Strategies.Backup;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using MudBlazor.Services;
using OpenAI;
using StarWarsData.Admin.Components;
using StarWarsData.Models;
using StarWarsData.ServiceDefaults;
using StarWarsData.Services;
using StarWarsData.Services.AI;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddControllers();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();

builder.AddMongoDBClient(connectionName: "mongodb");
builder.AddStarWarsDataCore();

builder
    .Services.AddScoped<KgTimelineBuilderService>()
    .AddScoped<GalaxyMapETLService>()
    .AddScoped<InfoboxGraphService>()
    .AddScoped<ArticleChunkingService>()
    .AddScoped<ChunkEmbeddingConversionService>()
    .AddScoped<VectorIndexRecallCheckService>()
    .AddSingleton<IChatClient>(sp =>
    {
        var settings = sp.GetRequiredService<IOptions<SettingsOptions>>().Value;
        var openAiClient = sp.GetRequiredService<OpenAIClient>();
        // Weekly Ask-suggestions job (SuggestionAgent): offline, so SuggestionServiceTier (flex) — ADR-012.
        return new ChatClientBuilder(openAiClient.GetResponsesClient().AsIChatClient(settings.OpenAiModel))
            .UseFunctionInvocation()
            .Use(c => new ServiceTierChatClient(c, settings.SuggestionServiceTier))
            .UseOpenTelemetry(configure: t => t.EnableSensitiveData = true)
            .Build();
    })
    .AddScoped<StarWarsData.Services.AI.Agents.SuggestionAgent>()
    .AddScoped<StarWarsData.Services.AI.Agents.Holocron.HolocronStalenessService>()
    .AddScoped<StarWarsData.Services.AI.Agents.HolocronAgent>()
    .AddSingleton<StarWarsData.Admin.Features.Search.ChunkingFreshnessService>()
    .AddSingleton<JobToggleService>()
    .AddSingleton<ProdToDevSyncService>()
    .AddSingleton<PageDownloader>();

builder.Services.AddHttpClient<PageDownloader>(
    (serviceProvider, client) =>
    {
        var settingsOptions = serviceProvider.GetRequiredService<IOptions<SettingsOptions>>();
        client.BaseAddress = new Uri(settingsOptions.Value.StarWarsBaseUrl);
        client.DefaultRequestHeaders.Add("User-Agent", "StarWarsData/1.0");
    }
);

// OpenAI's /v1/organization/costs endpoint is slow (multi-second responses, especially
// with bucket_width=1d + group_by=line_item over 90 days). The Aspire ServiceDefaults
// standard resilience handler has a 10s per-attempt cap that kills the call, so we
// opt this client out and rely on our own 60s HttpClient timeout. Daily idempotent
// background job — losing a single retry to upstream slowness is fine.
#pragma warning disable EXTEXP0001
builder
    .Services.AddHttpClient<OpenAiSpendSyncService>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(60);
        client.DefaultRequestHeaders.Add("User-Agent", "StarWarsData/1.0");
    })
    .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

var hangfireEnabled = builder.Configuration.GetSection("Settings").GetValue<bool>("HangfireEnabled", true);

builder.Services.AddHangfire(
    (provider, config) =>
    {
        var settings = provider.GetRequiredService<IOptions<SettingsOptions>>().Value;
        var mongoClient = provider.GetRequiredService<IMongoClient>();
        config.UseMongoStorage(
            mongoClient,
            settings.DatabaseName,
            new MongoStorageOptions
            {
                MigrationOptions = new MongoMigrationOptions { MigrationStrategy = new DropMongoMigrationStrategy(), BackupStrategy = new NoneMongoBackupStrategy() },
                CheckConnection = true,
                CheckQueuedJobsStrategy = CheckQueuedJobsStrategy.TailNotificationsCollection,
            }
        );

        // Toggle filter: disabled jobs are skipped silently
        var toggleSvc = provider.GetRequiredService<JobToggleService>();
        var filterLogger = provider.GetRequiredService<ILogger<StarWarsData.Admin.JobToggleFilter>>();
        config.UseFilter(new StarWarsData.Admin.JobToggleFilter(toggleSvc, filterLogger));
    }
);

if (hangfireEnabled)
{
    builder.Services.AddHangfireServer(options =>
    {
        // Hangfire's default is min(ProcessorCount * 5, 20), and every worker polls
        // hangfire.jobGraph on its own timer whether or not there is work. On the
        // deployed host (24 CPUs visible, no cgroup limit) that landed on the cap of
        // 20 workers and produced a measured 800 findAndModify calls per 10 minutes
        // against an empty queue — 40% of ALL trace spans the service emitted.
        //
        // 4 is sized for the on-demand ETL phases in AdminController (which enqueue
        // ~20 distinct jobs), not for the six recurring jobs, which are daily and
        // run one at a time. Dropping to 2 would save a further ~80 polls per 10
        // minutes, which is noise next to the notifications tail that remains.
        options.WorkerCount = 4;

        // Only affects DELAYED and RECURRING jobs. Jobs enqueued from the admin UI
        // are picked up through the tailed notifications collection, so they still
        // start immediately — this does not make manual ETL triggers feel slower.
        // Every poll costs a distributed lock acquire + release, and 15-second
        // precision is meaningless for jobs that run once a day.
        options.SchedulePollingInterval = TimeSpan.FromMinutes(1);
    });
}

var app = builder.Build();

app.MapDefaultEndpoints();

app.UseStaticFiles();
app.UseAntiforgery();

app.UseHangfireDashboard("/hangfire", new DashboardOptions { Authorization = [new StarWarsData.Admin.AllowAllAuthorizationFilter()], IsReadOnlyFunc = _ => !hangfireEnabled });

if (hangfireEnabled)
{
    // Single source of truth for recurring jobs: each entry seeds its dashboard toggle
    // (only when missing — never overwrites an operator's choice) and registers the
    // Hangfire recurring job. JobToggleFilter checks the toggle before each execution.
    var toggleService = app.Services.GetRequiredService<JobToggleService>();
    RecurringJobDefinition[] recurringJobs =
    [
        new("daily-incremental-sync", "0 3 * * *", "Daily incremental sync of changed wiki pages at 03:00 UTC", true, (id, cron) =>
            RecurringJob.AddOrUpdate<PageDownloader>(id, s => s.IncrementalSyncAsync(CancellationToken.None), cron)
        ),
        new("daily-infobox-graph", "0 4 * * *", "Daily infobox knowledge graph rebuild at 04:00 UTC", false, (id, cron) =>
            RecurringJob.AddOrUpdate<InfoboxGraphService>(id, s => s.BuildGraphAsync(CancellationToken.None), cron)
        ),
        // OpenAI organisation spend sync (powers the public /costs page). Skips silently
        // when Settings.OpenAiAdminKey is unset, so dev environments don't error nightly.
        new("daily-openai-spend-sync", "30 4 * * *", "Daily OpenAI billing/spend sync at 04:30 UTC", true, (id, cron) =>
            RecurringJob.AddOrUpdate<OpenAiSpendSyncService>(id, s => s.SyncAsync(CancellationToken.None), cron)
        ),
        new(StarWarsData.Admin.Features.Search.ChunkingFreshnessService.RecurringJobId, "0 5 * * *", "Daily article chunking at 05:00 UTC", true, (id, cron) =>
            RecurringJob.AddOrUpdate<ArticleChunkingService>(id, s => s.ProcessAllAsync(CancellationToken.None), cron)
        ),
        // Phase 2 Holocron daily pass — runs after Phase 1 (4am infobox-graph) and ArticleChunking (5am)
        // so it sees the freshest hashes for staleness detection and the freshest chunks for context.
        // The agent itself short-circuits when SettingsOptions.HolocronEnabled is false.
        new("daily-holocron-pass", "0 6 * * *", "Daily Holocron KG enrichment pass at 06:00 UTC (no-op unless HolocronEnabled)", true, (id, cron) =>
            RecurringJob.AddOrUpdate<StarWarsData.Services.AI.Agents.HolocronAgent>(id, a => a.RunDailyPassAsync(CancellationToken.None), cron)
        ),
        new("refresh-ask-suggestions", "0 3 * * 0", "Weekly AI-generated Ask page example questions (Sundays 03:00 UTC)", true, (id, cron) =>
            RecurringJob.AddOrUpdate<StarWarsData.Services.AI.Agents.SuggestionAgent>(id, s => s.GenerateAsync(CancellationToken.None), cron)
        ),
    ];

    var existingToggleIds = (await toggleService.GetAllAsync()).Select(t => t.JobId).ToHashSet();
    foreach (var job in recurringJobs)
    {
        if (!existingToggleIds.Contains(job.Id))
        {
            await toggleService.UpsertAsync(
                new StarWarsData.Models.Entities.JobToggle
                {
                    JobId = job.Id,
                    Enabled = job.Enabled,
                    Schedule = job.Cron,
                    Description = job.Desc,
                }
            );
        }
        job.Register(job.Id, job.Cron);
    }

    // Retired: the OpenAI Batch relationship-extraction path was removed (deterministic
    // InfoboxGraphService + Holocron supersede it). Hangfire persists recurring jobs in
    // Mongo, so without this they'd keep firing against a deleted type. Also drop their
    // stale JobToggle docs so they vanish from the admin dashboard.
    foreach (var retired in new[] { "submit-graph-batch", "check-graph-batches" })
    {
        RecurringJob.RemoveIfExists(retired);
        await toggleService.RemoveAsync(retired);
    }
}

app.MapControllers();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

/// <summary>One recurring Hangfire job: its toggle seed defaults plus how to register it.</summary>
record RecurringJobDefinition(string Id, string Cron, string Desc, bool Enabled, Action<string, string> Register);
