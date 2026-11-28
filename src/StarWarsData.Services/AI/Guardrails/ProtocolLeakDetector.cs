using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>Result of probing one position of the assistant text for leaked protocol syntax.</summary>
public enum LeakProbe
{
    /// <summary>Nothing protocol-shaped starts here.</summary>
    None,

    /// <summary>Could still become a marker — hold the text back until more arrives.</summary>
    NeedMore,

    /// <summary>Protocol text starts here; the rest of this model iteration's text is not for the user.</summary>
    Leak,
}

/// <summary>
/// Recognises tool-call / protocol syntax that a model sometimes writes into its visible
/// answer instead of issuing a real function call (spec 046 research: a gpt-6-luna turn
/// streamed raw <c>{"tool_uses":…}</c> / <c>multi_tool_use.parallel</c> to the user).
///
/// <para>Detection is prefix-incremental so it can run on a live token stream: at a given
/// position the answer is "leak", "not a leak", or "need more characters". Markers:</para>
/// <list type="bullet">
///   <item><c>multi_tool_use</c>, <c>to=functions.</c>, <c>functions.&lt;registered tool&gt;</c></item>
///   <item>special tokens <c>&lt;|…|&gt;</c> and <c>&lt;tool_call&gt;</c>-style tags</item>
///   <item>the JSON keys <c>"tool_uses"</c>, <c>"recipient_name"</c>, <c>"tool_calls"</c>, <c>"function_call"</c></item>
///   <item>a JSON object starting a line whose keys are all parameters of one registered tool (a tool-argument blob)</item>
/// </list>
/// </summary>
public sealed partial class ProtocolLeakDetector
{
    /// <summary>Longest JSON blob held back while deciding; beyond it the verdict is made on what has arrived.</summary>
    const int MaxJsonHold = 6000;

    const int MaxIdentifier = 64;

    static readonly string[] s_literalMarkers = ["multi_tool_use", "to=functions.", "<tool_call>", "<function_calls>", "<invoke name=", "<|tool_call"];

    static readonly string[] s_protocolKeys = ["\"tool_uses\"", "\"recipient_name\"", "\"tool_calls\"", "\"function_call\""];

    static readonly HashSet<string> s_protocolKeyNames = new(StringComparer.Ordinal) { "tool_uses", "recipient_name", "tool_calls", "function_call" };

    [GeneratedRegex("\"(?<key>[A-Za-z_][A-Za-z0-9_]*)\"\\s*:")]
    private static partial Regex JsonKeyRx();

    readonly HashSet<string> _toolNames = new(StringComparer.Ordinal);
    readonly List<HashSet<string>> _toolParameterSets = [];
    readonly HashSet<string> _allParameters = new(StringComparer.Ordinal);

    public ProtocolLeakDetector(IEnumerable<AITool>? tools = null)
    {
        foreach (var tool in tools ?? [])
        {
            _toolNames.Add(tool.Name);
            if (tool is not AIFunctionDeclaration declaration)
                continue;
            if (declaration.JsonSchema.ValueKind != JsonValueKind.Object || !declaration.JsonSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
                continue;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in properties.EnumerateObject())
            {
                names.Add(property.Name);
                _allParameters.Add(property.Name);
            }
            if (names.Count > 0)
                _toolParameterSets.Add(names);
        }
    }

    /// <summary>The marker family of the most recent <see cref="LeakProbe.Leak"/> verdict (telemetry outcome).</summary>
    public string? LastKind { get; private set; }

    /// <summary>
    /// Probes position <paramref name="index"/> of <paramref name="text"/>.
    /// </summary>
    /// <param name="atLineStart">Only whitespace separates this position from the start of its line.</param>
    /// <param name="final">No more text will arrive — never answer <see cref="LeakProbe.NeedMore"/>.</param>
    /// <param name="previous">
    /// The character before <paramref name="text"/>[0] when the caller has already released earlier
    /// text (a streaming caller only keeps the undecided tail); <c>'\0'</c> at the very start.
    /// </param>
    public LeakProbe Probe(ReadOnlySpan<char> text, int index, bool atLineStart, bool final, char previous = '\0')
    {
        var rest = text[index..];
        var needMore = false;

        foreach (var marker in s_literalMarkers)
        {
            if (rest.StartsWith(marker, StringComparison.Ordinal))
                return Leak("tool_syntax");
            needMore |= IsProperPrefix(rest, marker);
        }

        switch (rest[0])
        {
            case '<' when Classify(ProbeSpecialToken(rest, final), "special_token", ref needMore):
            case 'f' when Classify(ProbeFunctionsNamespace(rest, index > 0 ? text[index - 1] : previous, final), "tool_syntax", ref needMore):
            case '"' when Classify(ProbeProtocolKey(rest, final), "tool_json", ref needMore):
            case '{' when atLineStart && Classify(ProbeJsonBlob(rest, final), "tool_json", ref needMore):
                return LeakProbe.Leak;
        }

        return needMore && !final ? LeakProbe.NeedMore : LeakProbe.None;
    }

    bool Classify(LeakProbe probe, string kind, ref bool needMore)
    {
        if (probe == LeakProbe.Leak)
        {
            LastKind = kind;
            return true;
        }
        needMore |= probe == LeakProbe.NeedMore;
        return false;
    }

    LeakProbe Leak(string kind)
    {
        LastKind = kind;
        return LeakProbe.Leak;
    }

    static bool IsProperPrefix(ReadOnlySpan<char> rest, string marker) => rest.Length < marker.Length && marker.AsSpan().StartsWith(rest, StringComparison.Ordinal);

    /// <summary><c>&lt;|im_start|&gt;</c>, <c>&lt;|channel|&gt;</c>, <c>&lt;|constrain|&gt;</c> …</summary>
    static LeakProbe ProbeSpecialToken(ReadOnlySpan<char> rest, bool final)
    {
        if (rest.Length < 2)
            return final ? LeakProbe.None : LeakProbe.NeedMore;
        if (rest[1] != '|')
            return LeakProbe.None;
        for (var i = 2; i < rest.Length && i < MaxIdentifier; i++)
        {
            var c = rest[i];
            if (c == '|')
            {
                if (i == 2)
                    return LeakProbe.None;
                if (i + 1 >= rest.Length)
                    return final ? LeakProbe.None : LeakProbe.NeedMore;
                return rest[i + 1] == '>' ? LeakProbe.Leak : LeakProbe.None;
            }
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return LeakProbe.None;
        }
        return rest.Length >= MaxIdentifier || final ? LeakProbe.None : LeakProbe.NeedMore;
    }

    /// <summary><c>functions.search_entities</c> — only for a tool that is actually registered, so prose is safe.</summary>
    LeakProbe ProbeFunctionsNamespace(ReadOnlySpan<char> rest, char previous, bool final)
    {
        const string Prefix = "functions.";
        if (char.IsLetterOrDigit(previous))
            return LeakProbe.None; // "malfunctions."
        if (!rest.StartsWith(Prefix, StringComparison.Ordinal))
            return IsProperPrefix(rest, Prefix) && !final ? LeakProbe.NeedMore : LeakProbe.None;

        var end = Prefix.Length;
        while (end < rest.Length && end < Prefix.Length + MaxIdentifier && (char.IsAsciiLetterOrDigit(rest[end]) || rest[end] is '_' or '-'))
            end++;
        if (end == rest.Length && !final)
            return LeakProbe.NeedMore; // identifier may still be growing
        return _toolNames.Contains(rest[Prefix.Length..end].ToString()) ? LeakProbe.Leak : LeakProbe.None;
    }

    /// <summary><c>"tool_uses":</c> and friends, anywhere in the text.</summary>
    static LeakProbe ProbeProtocolKey(ReadOnlySpan<char> rest, bool final)
    {
        var needMore = false;
        foreach (var key in s_protocolKeys)
        {
            if (rest.StartsWith(key, StringComparison.Ordinal))
            {
                var after = rest[key.Length..].TrimStart();
                if (after.Length == 0)
                    return final ? LeakProbe.None : LeakProbe.NeedMore;
                return after[0] == ':' ? LeakProbe.Leak : LeakProbe.None;
            }
            needMore |= IsProperPrefix(rest, key);
        }
        return needMore && !final ? LeakProbe.NeedMore : LeakProbe.None;
    }

    /// <summary>A JSON object opening a line: held until it closes, then judged by its keys.</summary>
    LeakProbe ProbeJsonBlob(ReadOnlySpan<char> rest, bool final)
    {
        var firstInner = 1;
        while (firstInner < rest.Length && char.IsWhiteSpace(rest[firstInner]))
            firstInner++;
        if (firstInner >= rest.Length)
            return final ? LeakProbe.None : LeakProbe.NeedMore;
        if (rest[firstInner] != '"')
            return LeakProbe.None; // not a JSON object ("{braces} in prose")

        var end = FindBalancedEnd(rest);
        if (end < 0)
        {
            if (!final && rest.Length < MaxJsonHold)
                return LeakProbe.NeedMore;
            return IsToolPayload(ExtractKeys(rest.ToString())) ? LeakProbe.Leak : LeakProbe.None;
        }

        var json = rest[..end].ToString();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return LeakProbe.None;
            return IsToolPayload([.. doc.RootElement.EnumerateObject().Select(p => p.Name)]) ? LeakProbe.Leak : LeakProbe.None;
        }
        catch (JsonException)
        {
            return IsToolPayload(ExtractKeys(json)) ? LeakProbe.Leak : LeakProbe.None;
        }
    }

    bool IsToolPayload(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return false;
        if (keys.Any(s_protocolKeyNames.Contains))
            return true;
        // {"name": "...", "arguments"|"parameters": {...}} — a serialised function call.
        if (keys.Contains("name") && (keys.Contains("arguments") || keys.Contains("parameters")))
            return true;
        // Every key is a parameter of one registered tool → the model wrote a call's arguments as text.
        return _toolParameterSets.Any(parameters => keys.All(parameters.Contains));
    }

    /// <summary>Best-effort key list for JSON that did not parse (truncated mid-stream).</summary>
    List<string> ExtractKeys(string json)
    {
        var keys = JsonKeyRx().Matches(json).Select(m => m.Groups["key"].Value).Distinct(StringComparer.Ordinal).ToList();
        // Nested keys are included, so only trust the "all keys are tool parameters" rule when
        // every key is at least a known parameter somewhere.
        if (keys.Count > 0 && !keys.Any(s_protocolKeyNames.Contains) && !keys.All(_allParameters.Contains))
            return [];
        return keys;
    }

    /// <summary>Index just past the brace that closes the object opening at 0, or -1 when it is not closed yet.</summary>
    static int FindBalancedEnd(ReadOnlySpan<char> text)
    {
        var depth = 0;
        var inString = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\')
                    i++;
                else if (c == '"')
                    inString = false;
                continue;
            }
            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    if (--depth == 0)
                        return i + 1;
                    break;
            }
        }
        return -1;
    }
}
