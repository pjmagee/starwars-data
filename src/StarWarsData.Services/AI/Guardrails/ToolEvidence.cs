using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// Everything the agent has actually been shown this turn: integers, strings and
/// id ↔ name pairs harvested from tool results (and from the replayed conversation
/// history, which carries earlier turns' tool results). It is the ground truth
/// <see cref="LinkVerifier"/> checks answer links and reference pageIds against.
///
/// <para>Harvesting is deliberately shape-agnostic — it walks whatever JSON a tool
/// returned rather than knowing each DTO — so toolkit changes never silently disable
/// verification. The cost of that is leniency: any integer seen anywhere counts as a
/// seen id. The verifier is built to never strip a real link; a fabricated id only
/// survives if it collides with a number the tools happened to return.</para>
/// </summary>
public sealed partial class ToolEvidence
{
    readonly Lock _gate = new();
    readonly HashSet<long> _integers = [];
    readonly StringBuilder _text = new();
    readonly Dictionary<long, HashSet<string>> _namesById = [];
    readonly Dictionary<string, HashSet<long>> _idsByName = new(StringComparer.Ordinal);
    string? _textSnapshot;

    [GeneratedRegex(@"\d{1,12}")]
    private static partial Regex DigitsRx();

    // "pageId", "id", "fromId", "rootEntityId", "from_page_id" → stem "", "", "from", "root", "from"
    [GeneratedRegex(@"^(?<stem>.*?)_?(?:page|entity)?_?id$", RegexOptions.IgnoreCase)]
    private static partial Regex IdKeyRx();

    // "name", "title", "fromName", "rootEntityName" → stem "", "", "from", "root"
    [GeneratedRegex(@"^(?<stem>.*?)_?(?:entity)?_?(?:name|title)$", RegexOptions.IgnoreCase)]
    private static partial Regex NameKeyRx();

    /// <summary>True when nothing has been recorded yet.</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_gate)
                return _integers.Count == 0 && _text.Length == 0;
        }
    }

    /// <summary>Records a tool result as the function-invocation middleware sees it (usually a <see cref="JsonElement"/>).</summary>
    public void AddToolResult(object? result)
    {
        switch (result)
        {
            case null:
                return;
            case JsonElement element:
                AddJson(element);
                return;
            case string s:
                AddStringOrJson(s);
                return;
            case TextContent text:
                AddStringOrJson(text.Text);
                return;
            default:
                try
                {
                    AddJson(JsonSerializer.SerializeToElement(result, AIJsonUtilities.DefaultOptions));
                }
                catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
                {
                    AddText(result.ToString() ?? "");
                }
                return;
        }
    }

    /// <summary>
    /// Seeds the evidence from the conversation the client posted: prior tool results, tool
    /// arguments and message text. Calls to a tool matching <paramref name="skipTool"/> are left
    /// out entirely (skill tools return instructions, which must not count as evidence).
    /// </summary>
    public void AddMessages(IEnumerable<ChatMessage> messages, Func<string, bool>? skipTool = null)
    {
        var list = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        var skipped = skipTool is null ? null : list.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Where(c => skipTool(c.Name)).Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);

        foreach (var message in list)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionResultContent result:
                        if (skipped?.Contains(result.CallId) != true)
                            AddToolResult(result.Result);
                        break;
                    case FunctionCallContent { Arguments: { } args } call:
                        if (skipped?.Contains(call.CallId) == true)
                            break;
                        foreach (var value in args.Values)
                            AddToolResult(value);
                        break;
                    case TextContent text:
                        AddText(text.Text);
                        break;
                }
            }
        }
    }

    /// <summary>A tool result that crossed the AG-UI wire arrives as a string holding JSON text; parse it when it is.</summary>
    void AddStringOrJson(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return;
        var trimmed = s.AsSpan().TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is '{' or '[' or '"')
        {
            try
            {
                using var doc = JsonDocument.Parse(s);
                AddJson(doc.RootElement);
                return;
            }
            catch (JsonException)
            {
                // Not JSON after all — fall through to plain text.
            }
        }
        AddText(s);
    }

    /// <summary>Records free text (digits become seen ids, the text itself backs wiki-title checks).</summary>
    public void AddText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        lock (_gate)
            AddTextCore(text);
    }

    void AddJson(JsonElement element)
    {
        lock (_gate)
            Walk(element, depth: 0);
    }

    void Walk(JsonElement element, int depth)
    {
        if (depth > 64)
            return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                PairIdsWithNames(element);
                foreach (var property in element.EnumerateObject())
                    Walk(property.Value, depth + 1);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Walk(item, depth + 1);
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var n))
                    _integers.Add(n);
                break;
            case JsonValueKind.String:
                AddTextCore(element.GetString());
                break;
        }
    }

    /// <summary>
    /// Pairs id-like and name-like properties of one object by key stem
    /// (<c>pageId</c>↔<c>name</c>, <c>fromId</c>↔<c>fromName</c>/<c>from</c>, <c>rootId</c>↔<c>rootName</c>).
    /// </summary>
    void PairIdsWithNames(JsonElement obj)
    {
        Dictionary<string, long>? ids = null;
        Dictionary<string, string>? names = null;
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt64(out var id) && IdKeyRx().Match(property.Name) is { Success: true } im)
            {
                (ids ??= new(StringComparer.OrdinalIgnoreCase)).TryAdd(im.Groups["stem"].Value, id);
            }
            else if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 and <= 200 } s)
            {
                names ??= new(StringComparer.OrdinalIgnoreCase);
                if (NameKeyRx().Match(property.Name) is { Success: true } nm)
                    names.TryAdd(nm.Groups["stem"].Value, s);
                else
                    // "from": "Anakin Skywalker" next to "fromId": 123 — the bare stem is the name.
                    names.TryAdd("\u0001" + property.Name, s);
            }
        }
        if (ids is null || names is null)
            return;
        foreach (var (stem, id) in ids)
        {
            if (names.TryGetValue(stem, out var name) || (stem.Length > 0 && names.TryGetValue("\u0001" + stem, out name)))
                AddPair(id, name);
        }
    }

    void AddPair(long id, string name)
    {
        var key = NormalizeName(name);
        if (key.Length == 0)
            return;
        if (!_namesById.TryGetValue(id, out var names))
            _namesById[id] = names = new(StringComparer.Ordinal);
        names.Add(key);
        if (!_idsByName.TryGetValue(key, out var ids))
            _idsByName[key] = ids = [];
        ids.Add(id);
    }

    void AddTextCore(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        foreach (var m in DigitsRx().EnumerateMatches(text))
        {
            if (long.TryParse(text.AsSpan(m.Index, m.Length), out var n))
                _integers.Add(n);
        }
        _text.Append(NormalizeText(text)).Append('\n');
        _textSnapshot = null;
    }

    // ── Queries ─────────────────────────────────────────────────────────

    /// <summary>True when <paramref name="id"/> appeared anywhere in the evidence.</summary>
    public bool HasId(long id)
    {
        lock (_gate)
            return _integers.Contains(id);
    }

    /// <summary>True when the (normalised) text appears in any recorded string — used for wiki titles and exact URLs.</summary>
    public bool ContainsText(string text)
    {
        var needle = NormalizeText(text).Trim();
        if (needle.Length == 0)
            return false;
        string haystack;
        lock (_gate)
            haystack = _textSnapshot ??= _text.ToString();
        return haystack.Contains(needle, StringComparison.Ordinal);
    }

    /// <summary>
    /// Decides whether a link whose visible text is <paramref name="linkText"/> points at the
    /// wrong entity. Only a DEFINITE mismatch counts: the text is exactly the name the tools
    /// gave for some other id, and it is not a name they gave for <paramref name="id"/>.
    /// Descriptive link text ("his master") never matches a name, so it is never flagged.
    /// </summary>
    /// <param name="correctId">The single id the tools paired with that name, when unambiguous.</param>
    public bool IsDefiniteMismatch(long id, string linkText, out long? correctId)
    {
        correctId = null;
        var key = NormalizeName(linkText);
        if (key.Length == 0)
            return false;
        lock (_gate)
        {
            if (!_namesById.TryGetValue(id, out var names) || names.Count == 0 || names.Contains(key))
                return false;
            if (!_idsByName.TryGetValue(key, out var ids) || ids.Count == 0 || ids.Contains(id))
                return false;
            if (ids.Count == 1)
                correctId = ids.First();
            return true;
        }
    }

    /// <summary>Lower-case, percent-decoded, underscores as spaces — so a wiki slug and a page title compare equal.</summary>
    internal static string NormalizeText(string text)
    {
        var s = text;
        if (s.Contains('%'))
        {
            try
            {
                s = Uri.UnescapeDataString(s);
            }
            catch (UriFormatException)
            {
                // Keep the raw text.
            }
        }
        return s.Replace('_', ' ').ToLowerInvariant();
    }

    /// <summary>Entity-name key: markdown emphasis stripped, whitespace collapsed, lower-case.</summary>
    internal static string NormalizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        var pendingSpace = false;
        foreach (var ch in name)
        {
            if (ch is '*' or '`' or '_')
                continue;
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
}
