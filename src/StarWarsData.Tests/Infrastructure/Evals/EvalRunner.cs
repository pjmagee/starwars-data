using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Frontend.Services;
using StarWarsData.Models;

namespace StarWarsData.Tests.Infrastructure.Evals;

/// <summary>
/// Drives golden-set conversations through the production-parity <see cref="EvalHost"/> exactly
/// the way the browser does (spec 046 FR-7):
/// <list type="bullet">
/// <item>the user message is wrapped in the same envelope <c>Ask.razor</c> / <c>CopilotSidebar.razor</c>
/// build (<see cref="ChatEnvelope"/> + <see cref="PageContext.ToEnvelope"/>, both linked from the Frontend);</item>
/// <item>the whole <see cref="ChatMessage"/> history — including tool calls and results from
/// <c>ToChatResponse()</c> — is re-sent on every follow-up turn;</item>
/// <item>Copilot turns declare the page's frontend tools and execute them client-side.</item>
/// </list>
/// </summary>
public sealed class EvalRunner(EvalHost host)
{
    static readonly JsonSerializerOptions ArgsJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(5); // Ask.razor's own limit

    public async Task<List<TurnTrace>> RunCaseAsync(EvalCase @case, string runKey, CancellationToken ct)
    {
        var history = new List<ChatMessage>();
        var traces = new List<TurnTrace>();

        for (var i = 0; i < @case.Turns.Count; i++)
        {
            var turn = @case.Turns[i];
            var page = turn.Page ?? @case.Page;
            var wire = Envelope(@case, turn, page);
            history.Add(new ChatMessage(ChatRole.User, wire));

            var turnId = $"{runKey}/{@case.Id}/t{i + 1}";
            var script = new PageToolScript(page?.ToolResults);
            var clientTools = @case.Surface == EvalSurface.Copilot ? ClientTools(page, script) : [];
            var clientToolNames = clientTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            // Wrapped exactly as CopilotSidebar does: a call with bad arguments returns a corrective result.
            ChatOptions? options = clientTools.Count > 0 ? new ChatOptions { Tools = StarWarsData.Frontend.Services.PageToolGuard.Wrap(clientTools) } : null;

            var updates = new List<ChatResponseUpdate>();
            string? error = null;
            long? firstContentMs = null;
            var sw = Stopwatch.StartNew();
            using var client = host.CreateClient(@case.Surface, turnId);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TurnTimeout);
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(history, options, cts.Token))
                {
                    if (firstContentMs is null && update.Contents.Any(c => c is TextContent { Text.Length: > 0 } or FunctionCallContent))
                        firstContentMs = sw.ElapsedMilliseconds;
                    updates.Add(update);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                error = $"timeout after {TurnTimeout.TotalSeconds:0}s";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
            }
            sw.Stop();

            var response = updates.ToChatResponse();
            foreach (var m in response.Messages)
                history.Add(m);

            var contents = response.Messages.SelectMany(m => m.Contents).ToList();
            if (error is null && contents.OfType<ErrorContent>().FirstOrDefault() is { } err)
                error = $"ErrorContent: {err.Message}";

            var results = contents.OfType<FunctionResultContent>().GroupBy(r => r.CallId).ToDictionary(g => g.Key, g => g.Last());
            var calls = contents
                .OfType<FunctionCallContent>()
                .GroupBy(c => c.CallId)
                .Select(g => g.Last())
                .Select(c => new ToolCallTrace(
                    c.CallId,
                    c.Name,
                    JsonSerializer.Serialize(c.Arguments ?? new Dictionary<string, object?>(), ArgsJson),
                    results.TryGetValue(c.CallId, out var r) ? ResultText(r.Result) : null,
                    clientToolNames.Contains(c.Name)
                ))
                .ToList();

            // Server activities stop before the SSE stream completes; the yield is belt and braces.
            await Task.Delay(50, ct);
            var usage = host.Usage.Take(turnId);

            traces.Add(
                new TurnTrace
                {
                    Index = i,
                    Prompt = turn.Prompt,
                    WireMessage = wire,
                    SubjectId = page?.SubjectId,
                    ToolCalls = calls,
                    AnswerText = string.Concat(response.Messages.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Text)),
                    Error = error,
                    Ms = sw.ElapsedMilliseconds,
                    FirstContentMs = firstContentMs,
                    ModelCalls = [.. usage.ModelCalls.OrderBy(m => m.StartedUtc)],
                    ToolTimings = [.. usage.ToolTimings],
                    GuardrailEvents = new(usage.GuardrailEvents),
                }
            );

            if (error is not null)
                break; // a broken turn leaves the history unusable; later turns are scored as not run
        }
        return traces;
    }

    /// <summary>The message exactly as the Frontend would put it on the wire.</summary>
    public static string Envelope(EvalCase @case, EvalTurn turn, EvalPageContext? page)
    {
        if (@case.Surface == EvalSurface.Ask)
            return ChatEnvelope.Compose($"[CONTINUITY: {@case.Continuity}] [PREFER: {@case.Prefer}]", turn.Prompt, thinkHarder: false);

        // CopilotSidebar.SubmitAsync
        var pageEnv = page is null ? "" : new PageContext(page.Page, page.Subject, page.SubjectKind, page.SubjectId, page.Facets).ToEnvelope();
        var selPart = string.IsNullOrWhiteSpace(turn.Selection) ? "" : $" [SELECTION: \"{EscapeForEnvelope(turn.Selection.Trim())}\"]";
        var prefix = string.IsNullOrEmpty(pageEnv) ? $"[CONTINUITY: {@case.Continuity}]{selPart}" : $"[CONTINUITY: {@case.Continuity}] {pageEnv}{selPart}";
        return ChatEnvelope.Compose(prefix, turn.Prompt, thinkHarder: false);
    }

    // CopilotSidebar.EscapeForEnvelope
    static string EscapeForEnvelope(string text) => text.Replace("\r", " ").Replace("\n", " ").Replace("\"", "\\\"").Replace("]", "\\]");

    /// <summary>Global (sp4_*) tools first, then the focused page's tools — the order CopilotSidebar sends.</summary>
    static List<AIFunction> ClientTools(EvalPageContext? page, PageToolScript script)
    {
        var tools = new List<AIFunction>(CopilotPageToolCatalog.Global(script));
        if (page?.Tools is { } key)
            tools.AddRange(CopilotPageToolCatalog.Create(key, script));
        return tools;
    }

    /// <summary>Tool results cross the AG-UI wire as JSON text; a plain string arrives JSON-quoted.</summary>
    public static string ResultText(object? result)
    {
        var raw = result switch
        {
            null => "",
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? "",
            JsonElement je => je.GetRawText(),
            _ => result.ToString() ?? "",
        };
        if (raw.Length > 1 && raw[0] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(raw) ?? raw;
            }
            catch (JsonException)
            {
                // not a JSON string literal
            }
        }
        return raw;
    }

    /// <summary>
    /// Read-only lookup of KG continuity for pageIds the output cites or tools returned — the
    /// ground truth for the "continuity respected" metrics (a Canon answer must not cite Legends
    /// nodes, and Canon-filtered tools should not return them).
    /// </summary>
    public async Task<Dictionary<int, string>> ContinuityOfAsync(IEnumerable<int> pageIds, CancellationToken ct)
    {
        // Capped: a pathological turn can return thousands of ids; a sample is enough to show a leak.
        var ids = pageIds.Distinct().Take(5000).ToList();
        var map = new Dictionary<int, string>();
        if (ids.Count == 0)
            return map;
        var nodes = host.Database.GetCollection<BsonDocument>(Collections.KgNodes);
        var docs = await nodes.Find(Builders<BsonDocument>.Filter.In("_id", ids)).Project(Builders<BsonDocument>.Projection.Include("continuity")).ToListAsync(ct);
        foreach (var d in docs)
            if (d.TryGetValue("continuity", out var c) && c.IsString)
                map[d["_id"].ToInt32()] = c.AsString;
        return map;
    }
}
