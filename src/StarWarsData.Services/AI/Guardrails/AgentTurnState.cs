using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// State shared by every hook for ONE agent turn (one AG-UI POST / one <c>RunAsync</c>):
/// the tool-call budget counters, the evidence gathered from tool results, the
/// repeated-call cache and the guardrail flags. See ADR-014.
///
/// <para><b>Ambient access.</b> Hooks at three different layers need the same instance: the
/// agent-run middleware, the function-invocation middleware (called by
/// <c>FunctionInvokingChatClient</c>) and the chat-client guardrail below it. None of those
/// layers hands the others a per-run object, so the state is ambient
/// (<see cref="Current"/>).</para>
///
/// <para><b>Why <see cref="PinAsync{T}"/> exists.</b> An <see cref="AsyncLocal{T}"/> assigned
/// inside an async iterator is rolled back when that <c>MoveNextAsync</c> call returns, and the
/// next <c>MoveNextAsync</c> starts on the CALLER's execution context. A value set once at the
/// top of a streaming middleware is therefore gone after the first yielded update — which is
/// exactly how the tool-call budget silently never fired on streaming runs before spec 046.
/// <see cref="PinAsync{T}"/> re-asserts the value before every <c>MoveNextAsync</c> of the
/// inner stream, so everything downstream of the middleware always sees the turn.</para>
///
/// <para><b>Thread safety.</b> Tools run concurrently
/// (<c>FunctionInvokingChatClient.AllowConcurrentInvocation</c>), so every mutation here is
/// either lock-protected, interlocked, or on a concurrent collection.</para>
/// </summary>
public sealed class AgentTurnState
{
    static readonly AsyncLocal<AgentTurnState?> s_current = new();

    /// <summary>The turn the calling code runs in, or null outside an agent run.</summary>
    public static AgentTurnState? Current => s_current.Value;

    readonly Lock _gate = new();
    readonly List<string> _calls = [];
    readonly HashSet<string> _renderToolsUsed = new(StringComparer.Ordinal);
    readonly HashSet<string> _renderToolsSucceeded = new(StringComparer.Ordinal);
    readonly HashSet<string> _renderCorrections = new(StringComparer.Ordinal);
    readonly List<string> _skillCalls = [];
    int _toolCallCount;
    int _leakRetries;
    int _renderFollowUps;
    int _summaryLogged;

    /// <summary>Agent name for logs and metric tags ("ask", "copilot", …).</summary>
    public string AgentName { get; set; } = "agent";

    /// <summary>Everything tools returned this turn (plus the replayed history) — the ground truth for link verification.</summary>
    public ToolEvidence Evidence { get; } = new();

    /// <summary>Completed (or in-flight) non-render tool calls keyed by name + canonical arguments.</summary>
    public ConcurrentDictionary<string, Lazy<Task<object?>>> CallCache { get; } = new(StringComparer.Ordinal);

    /// <summary>Guardrail events recorded this turn, keyed "guardrail:outcome" → count. Feeds the end-of-turn summary.</summary>
    public ConcurrentDictionary<string, int> Events { get; } = new(StringComparer.Ordinal);

    /// <summary>The <c>[PREFER: x]</c> render mode the user picked, lower-case; null when absent or "auto".</summary>
    public string? PreferMode { get; set; }

    /// <summary>True when the question itself asks for a visual ("chart of…", "show me a graph…").</summary>
    public bool VisualIntent { get; set; }

    /// <summary>Hard tool-call limit of the budget middleware for this turn; null when no budget is installed.</summary>
    public int? ToolCallHardLimit { get; set; }

    volatile bool _rawPagesContributed;
    volatile bool _disclaimerEmitted;
    volatile bool _endAfterNextRender;

    /// <summary>A raw-pages (DataExplorer) data tool returned a non-empty result this turn.</summary>
    public bool RawPagesContributed
    {
        get => _rawPagesContributed;
        set => _rawPagesContributed = value;
    }

    /// <summary>The raw-pages disclaimer already reached the user (in a render descriptor or in the answer text).</summary>
    public bool DisclaimerEmitted
    {
        get => _disclaimerEmitted;
        set => _disclaimerEmitted = value;
    }

    /// <summary>Set by the render-expected follow-up: the next successful render ends the tool loop.</summary>
    public bool EndAfterNextRender
    {
        get => _endAfterNextRender;
        set => _endAfterNextRender = value;
    }

    // ── Tool-call budget ────────────────────────────────────────────────

    public int ToolCallCount => Volatile.Read(ref _toolCallCount);

    /// <summary>Counts one tool call and returns its 1-based ordinal within the turn.</summary>
    public int RegisterToolCall(string name)
    {
        lock (_gate)
        {
            _calls.Add(name);
            return ++_toolCallCount;
        }
    }

    /// <summary>
    /// Records a skill (playbook) load. Kept apart from <see cref="RegisterToolCall"/>: loading
    /// instructions is not a data call, so it neither spends the tool-call budget nor makes a
    /// render expected.
    /// </summary>
    public void RegisterSkillCall(string name)
    {
        lock (_gate)
            _skillCalls.Add(name);
    }

    /// <summary>Skill tool calls made this turn, in order.</summary>
    public IReadOnlyList<string> SkillCalls
    {
        get
        {
            lock (_gate)
                return [.. _skillCalls];
        }
    }

    /// <summary>
    /// Claims the single "your render arguments cannot be drawn — fix them" correction a render
    /// tool gets per turn; false once it is spent (a second bad call ends the turn as before).
    /// </summary>
    public bool TryUseRenderCorrection(string name)
    {
        lock (_gate)
            return _renderCorrections.Add(name);
    }

    readonly Dictionary<string, int> _callsByTool = new(StringComparer.Ordinal);

    /// <summary>Counts a call of <paramref name="name"/> that is about to execute and returns how many this turn has now made.</summary>
    public int CountCallOf(string name)
    {
        lock (_gate)
            return _callsByTool[name] = _callsByTool.GetValueOrDefault(name) + 1;
    }

    readonly Dictionary<string, int> _emptyResultsByTool = new(StringComparer.Ordinal);

    /// <summary>Records an empty result of <paramref name="name"/>.</summary>
    public void CountEmptyResultOf(string name)
    {
        lock (_gate)
            _emptyResultsByTool[name] = _emptyResultsByTool.GetValueOrDefault(name) + 1;
    }

    /// <summary>Empty results <paramref name="name"/> has returned this turn.</summary>
    public int EmptyResultsOf(string name)
    {
        lock (_gate)
            return _emptyResultsByTool.GetValueOrDefault(name);
    }

    /// <summary>Marks a render tool as used; false when it was already used this turn (duplicate render).</summary>
    public bool TryMarkRender(string name)
    {
        lock (_gate)
            return _renderToolsUsed.Add(name);
    }

    /// <summary>Un-marks a render tool whose call was rejected before it ran, so one corrected retry is allowed.</summary>
    public void ReleaseRender(string name)
    {
        lock (_gate)
            _renderToolsUsed.Remove(name);
    }

    /// <summary>Records that a render tool produced a descriptor the frontend will show.</summary>
    public void MarkRenderSucceeded(string name)
    {
        lock (_gate)
            _renderToolsSucceeded.Add(name);
    }

    /// <summary>True once any render tool produced a descriptor this turn.</summary>
    public bool HasRendered
    {
        get
        {
            lock (_gate)
                return _renderToolsSucceeded.Count > 0;
        }
    }

    int _budgetStopIteration = -1;

    /// <summary>
    /// Records the tool-loop iteration in which the hard tool-call budget was first exceeded and
    /// returns it. Later calls return the first value, so the budget can tell "the model was just
    /// told to stop" (same iteration) from "it was told and asked for data again" (a later one).
    /// </summary>
    public int MarkBudgetStop(int iteration)
    {
        Interlocked.CompareExchange(ref _budgetStopIteration, iteration, -1);
        return Volatile.Read(ref _budgetStopIteration);
    }

    /// <summary>True when the budget still has room for at least one more tool call.</summary>
    public bool HasToolBudget => ToolCallHardLimit is not { } limit || ToolCallCount < limit;

    public (int Count, string Calls, string Renders) BudgetSnapshot()
    {
        lock (_gate)
            return (_toolCallCount, string.Join(", ", _calls), string.Join(", ", _renderToolsUsed));
    }

    /// <summary>True for the first caller only — the end-of-turn budget summary is logged once even when two middlewares share the turn.</summary>
    public bool TryClaimSummary() => Interlocked.Exchange(ref _summaryLogged, 1) == 0;

    // ── Bounded corrective model calls ──────────────────────────────────

    /// <summary>Claims the single protocol-leak retry of this turn; false once it is spent.</summary>
    public bool TryUseLeakRetry() => Interlocked.CompareExchange(ref _leakRetries, 1, 0) == 0;

    /// <summary>Claims the single render-expected follow-up of this turn; false once it is spent.</summary>
    public bool TryUseRenderFollowUp() => Interlocked.CompareExchange(ref _renderFollowUps, 1, 0) == 0;

    public void CountEvent(string guardrail, string outcome) => Events.AddOrUpdate($"{guardrail}:{outcome}", 1, static (_, n) => n + 1);

    // ── Ambient scope ───────────────────────────────────────────────────

    /// <summary>
    /// Returns the ambient turn, or creates one and makes it ambient for the rest of the calling
    /// async method (non-streaming runs). <paramref name="created"/> tells the caller it owns it.
    /// </summary>
    public static AgentTurnState GetOrCreate(out bool created)
    {
        var existing = s_current.Value;
        created = existing is null;
        if (existing is not null)
            return existing;
        var state = new AgentTurnState();
        s_current.Value = state;
        return state;
    }

    /// <summary>
    /// Enumerates <paramref name="source"/> with <paramref name="state"/> pinned as the ambient
    /// turn for every <c>MoveNextAsync</c> (see the class remarks for why a single assignment is
    /// not enough in an async iterator).
    /// </summary>
    public static async IAsyncEnumerable<T> PinAsync<T>(AgentTurnState state, IAsyncEnumerable<T> source, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        s_current.Value = state;
        await using var enumerator = source.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            // Re-assert on every pull: this iterator resumes on the consumer's execution context,
            // where the previous assignment has already been rolled back.
            s_current.Value = state;
            if (!await enumerator.MoveNextAsync())
                yield break;
            yield return enumerator.Current;
        }
    }
}
