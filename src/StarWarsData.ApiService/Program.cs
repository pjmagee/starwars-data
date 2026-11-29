using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using MongoDB.Driver;
using OpenAI;
using StarWarsData.Models;
using StarWarsData.ServiceDefaults;
using StarWarsData.Services;
using StarWarsData.Services.AI;
using StarWarsData.Services.AI.Agents;
using StarWarsData.Services.AI.Citations;
using StarWarsData.Services.AI.RequestContext;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddAGUIServer();
builder.Services.AddResponseCaching();
builder.Services.AddMemoryCache();

builder.AddMongoDBClient(connectionName: "mongodb");
builder.AddStarWarsDataCore();

#pragma warning disable CS8634 // McpClient registration is intentionally nullable
builder
    .Services.AddHttpContextAccessor()
    .AddDataProtection()
    .Services.AddSingleton<AskRateLimiter>()
    .AddSingleton<SearchRateLimiter>()
    .AddSingleton<UserSettingsService>()
    .AddSingleton<CorpusStatsService>()
    .AddHttpClient<KeycloakAdminService>()
    .Services.AddSingleton<ByokChatClient>(sp =>
    {
        var settings = sp.GetRequiredService<IOptions<SettingsOptions>>().Value;
        var openAiClient = sp.GetRequiredService<OpenAIClient>();
        var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();
        var userSettingsService = sp.GetRequiredService<UserSettingsService>();
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("ByokChatClient");

        return new ByokChatClient(
            openAiClient.GetResponsesClient().AsIChatClient(settings.OpenAiModel),
            httpContextAccessor,
            userSettingsService,
            apiKey => new OpenAIClient(apiKey).GetResponsesClient().AsIChatClient(settings.OpenAiModel),
            logger
        );
    })
    .AddScoped<MapService>()
    .AddScoped<EventsAtLocationService>()
    .AddScoped<GalaxyMapReadService>()
    .AddScoped<ICitationResolver, CitationResolver>()
    .AddScoped<CurrentRequestContext>()
    .AddScoped<ICurrentRequestContext>(sp => sp.GetRequiredService<CurrentRequestContext>())
    .AddSingleton<KeywordSearchService>()
    .AddSingleton<OpenAiSpendQueryService>()
    .AddSingleton<StarWarsData.Services.Suggestions.SuggestionService>()
    .AddSingleton<StarWarsData.Services.AI.Agents.Holocron.HolocronStalenessService>()
    .AddSingleton<HolocronAgent>()
    .AddSingleton<HolocronJobService>()
    .AddSingleton<StarWarsData.Services.AI.Agents.Holocron.HolocronEnhancementTracker>()
    .AddSingleton<StarWarsData.Services.AI.Agents.Holocron.HolocronAuditService>()
    .AddScoped<StarWarsData.Services.AI.Agents.Holocron.HolocronVerifierService>()
    .AddScoped<StarWarsData.Services.AI.Agents.Holocron.HolocronEnhancementService>()
    .AddScoped<ChatSessionService>()
    .AddSingleton<StarWarsData.Services.Chat.CopilotTraces.ICopilotTraceSink, StarWarsData.Services.Chat.CopilotTraces.MongoCopilotTraceSink>()
    .AddSingleton<StarWarsData.Services.KnowledgeGraph.Ontology.KgOntologyProvider>()
    .AddSingleton<GraphRAGToolkit>(sp =>
    {
        var settings = sp.GetRequiredService<IOptions<SettingsOptions>>().Value;
        var mongoClient = sp.GetRequiredService<IMongoClient>();
        var kgService = sp.GetRequiredService<KnowledgeGraphQueryService>();
        var search = sp.GetRequiredService<SemanticSearchService>();
        var httpAccessor = sp.GetRequiredService<IHttpContextAccessor>();
        return new GraphRAGToolkit(kgService, search, mongoClient, settings.DatabaseName, httpAccessor);
    })
    // Default IChatClient (chat-title summarisation). Model, effort and tier from Settings (ADR-012):
    // same effort as AskAI so a model whose default effort is medium (gpt-6-luna) doesn't reason here.
    .AddSingleton<IChatClient>(sp =>
    {
        var settings = sp.GetRequiredService<IOptions<SettingsOptions>>().Value;
        return new ChatClientBuilder(sp.GetRequiredService<OpenAIClient>().GetResponsesClient().AsIChatClient(settings.OpenAiModel))
            .Use(c => new ReasoningEffortChatClient(c, settings.AskReasoningEffort))
            .Use(c => new ServiceTierChatClient(c, settings.OpenAiServiceTier))
            .UseOpenTelemetry(configure: t => t.EnableSensitiveData = true)
            .Build();
    })
    .AddKeyedSingleton<McpClient?>("mongodb-mcp", (sp, _) =>
    {
        var logger = sp.GetRequiredService<ILogger<Program>>();
        var mcpUrl = sp.GetRequiredService<IConfiguration>()["MCP_MONGODB_URL"];

        if (string.IsNullOrEmpty(mcpUrl))
        {
            logger.LogWarning("MCP_MONGODB_URL not configured — MCP client disabled.");
            return null;
        }

        var endpoint = new Uri(new Uri(mcpUrl.TrimEnd('/')), "/mcp");

        // The compose file only orders startup (`depends_on: condition: service_started`), so on a
        // fresh `docker compose up` the sidecar is often still binding its port when we get here and
        // the first connect is refused. A single attempt then disabled MCP tools for the lifetime of
        // the process (seen on the 0.123.0-1 Unraid deploy). Retry connection-level failures briefly.
        const int maxAttempts = 15;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = endpoint });
                logger.LogInformation("Initializing MongoDB MCP client at {Endpoint} (attempt {Attempt}/{Max})...", endpoint, attempt, maxAttempts);
                var client = McpClient.CreateAsync(transport, new McpClientOptions { InitializationTimeout = TimeSpan.FromMinutes(2) }).GetAwaiter().GetResult();
                logger.LogInformation("MongoDB MCP client initialized.");
                return client;
            }
            catch (HttpRequestException ex) when (attempt < maxAttempts)
            {
                logger.LogInformation("MongoDB MCP sidecar not reachable yet ({Message}); retrying in 2s.", ex.Message);
                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to initialize MongoDB MCP client — MCP tools disabled.");
                return null;
            }
        }
    })
    .AddSingleton<AskAIAgent>()
    .AddSingleton<CopilotAgent>()
    .AddKeyedSingleton<AIAgent>("ask-ai", (sp, _) => sp.GetRequiredService<AskAIAgent>().Build())
    .AddKeyedSingleton<AIAgent>("copilot", (sp, _) => sp.GetRequiredService<CopilotAgent>().Build());

var app = builder.Build();

app.MapDefaultEndpoints();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// Response caching must be wired before the endpoint executes so the controller's
// [ResponseCache(VaryByQueryKeys = ...)] attribute can work. Without it, the
// attribute throws InvalidOperationException at request time.
app.UseResponseCaching();

app.MapControllers();

// AI health + "Think harder" availability for the Frontend (Ask.razor CheckAiStatusAsync,
// CopilotSidebar). thinkHarderAvailable: the caller may raise reasoning effort via the
// [EFFORT: x] envelope tag — authenticated users (incl. BYOK) only, and only while the
// server ceiling (Settings.MaxRequestReasoningEffort) allows elevation. ADR-012.
app.MapGet("/api/ai/status", (OpenAiStatusService status, HttpContext http, IOptions<SettingsOptions> options) =>
{
    var report = status.GetHealthReport();
    var settings = options.Value;
    var thinkHarderEffort = ReasoningEffortOptions.Resolve(null, settings.ThinkHarderReasoningEffort, elevationAllowed: true, settings.MaxRequestReasoningEffort);
    return Results.Ok(
        new
        {
            status = report.Status.ToString(),
            report.ErrorsLastHour,
            thinkHarderAvailable = ReasoningEffortChatClient.IsElevationAllowed(http) && thinkHarderEffort is not null,
            thinkHarderEffort,
            thinkHarderRateLimitWeight = Math.Max(1, settings.ThinkHarderRateLimitWeight),
        }
    );
});

// Parse the [CONTINUITY:][PAGE:][SUBJECT:] envelope from the most recent
// user message and pin onto the scoped CurrentRequestContext so tools can
// default their filters from request state instead of relying on the agent
// to pass parameters. See ADR-008 + Design-029. Runs before rate-limit
// middleware so the body is buffered once for both passes.
app.Use(AguiEnvelopeParserMiddleware.InvokeAsync);

// Rate limiting + BYOK detection middleware for /kernel/stream and /copilot/stream.
// Phase 1 shares the budget across both surfaces — see Design-022 Open questions.
app.Use(
    async (context, next) =>
    {
        var isAgentEndpoint = (context.Request.Path.StartsWithSegments("/kernel/stream") || context.Request.Path.StartsWithSegments("/copilot/stream")) && context.Request.Method == "POST";

        if (isAgentEndpoint)
        {
            var rateLimiter = context.RequestServices.GetRequiredService<AskRateLimiter>();
            var settingsOptions = context.RequestServices.GetRequiredService<IOptions<SettingsOptions>>();
            var userSettings = context.RequestServices.GetRequiredService<UserSettingsService>();
            var userId = context.Request.Headers["X-User-Id"].FirstOrDefault();
            var isAuthenticated = !string.IsNullOrEmpty(userId);
            var hasByok = false;

            if (isAuthenticated)
            {
                hasByok = await userSettings.HasOpenAiKeyAsync(userId!);
                context.Items["HasByok"] = hasByok;
            }

            // BYOK users and admins skip rate limiting entirely
            var isAdmin = context.Request.Headers["X-User-Roles"].FirstOrDefault()?.Split(',', StringSplitOptions.TrimEntries).Contains("admin", StringComparer.OrdinalIgnoreCase) ?? false;

            if (!hasByok && !isAdmin)
            {
                var clientIp = context.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim() ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var clientId = userId ?? $"anon:{clientIp}";
                var result = rateLimiter.TryAcquire(clientId, isAuthenticated, ThinkHarderPolicy.RateLimitWeight(context, settingsOptions.Value));

                if (!result.Allowed)
                {
                    context.Response.StatusCode = 429;
                    context.Response.Headers["Retry-After"] = ((int)(result.RetryAfter?.TotalSeconds ?? 1800)).ToString();
                    await context.Response.WriteAsJsonAsync(
                        new
                        {
                            error = "Rate limit exceeded",
                            limit = result.Limit,
                            isAuthenticated,
                            retryAfterSeconds = (int)(result.RetryAfter?.TotalSeconds ?? 1800),
                        }
                    );
                    return;
                }
            }

            // OTel: requested vs effective-at-the-policy-level effort on the request activity
            // (the per-model-call value is tagged by ReasoningEffortChatClient). ADR-012.
            ThinkHarderPolicy.TagActivity(context, settingsOptions.Value);
        }

        await next();
    }
);

// Metadata-only trace of each Copilot request (tool sequence, counts, page, timings) for
// answer-quality analysis — no message text, no user id. Observes via the buffered body and the
// GenAI telemetry spans; it never touches the agent pipeline. Spec 046 FR-7.
app.Use(StarWarsData.Services.Chat.CopilotTraces.CopilotTraceMiddleware.InvokeAsync);

app.MapAGUIServer("/kernel/stream", app.Services.GetRequiredKeyedService<AIAgent>("ask-ai"));
app.MapAGUIServer("/copilot/stream", app.Services.GetRequiredKeyedService<AIAgent>("copilot"));
app.Run();
