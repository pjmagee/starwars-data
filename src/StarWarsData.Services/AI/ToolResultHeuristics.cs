using System.Text.Json;
using System.Text.RegularExpressions;

namespace StarWarsData.Services.AI;

/// <summary>
/// Classifies a tool result as empty ("nothing found") or failed, from its serialized text.
/// One definition shared by the Copilot trace recorder (production metadata) and the golden-set
/// eval scoring (spec 046), so "empty-result rate" means the same thing in both. Pure and
/// allocation-light; it reads the result but never stores it.
/// </summary>
public static partial class ToolResultHeuristics
{
    /// <summary>Marker text of <c>ToolCallBudgetMiddleware</c>'s blocked result.</summary>
    public const string BudgetExceededMarker = "Tool call budget exceeded";

    /// <summary>
    /// True when a data tool came back with nothing usable: an empty array, an object whose only
    /// arrays are empty / whose total is 0, or a "No … found" note.
    /// </summary>
    public static bool IsEmpty(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return true;
        var text = result.Trim();
        if (text is "[]" or "{}" or "null" or "\"\"")
            return true;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return IsEmptyElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return NothingFoundRegex().IsMatch(text);
        }
    }

    static bool IsEmptyElement(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                // A string result may itself be serialized JSON (a tool that returns text, quoted
                // once more by the function-calling layer): unwrap one level.
                return el.GetString() is not { Length: > 0 } s || NothingFoundRegex().IsMatch(s) || (s.TrimStart() is ['[' or '{', ..] && IsEmpty(s));
            case JsonValueKind.Array:
                var items = el.EnumerateArray().ToList();
                return items.Count == 0 || items.All(i => i.ValueKind == JsonValueKind.Object && IsNothingFoundObject(i));
            case JsonValueKind.Object:
                if (IsNothingFoundObject(el))
                    return true;
                var arrays = el.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array).ToList();
                if (arrays.Count > 0 && arrays.All(p => p.Value.GetArrayLength() == 0))
                    return true;
                foreach (var p in el.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Name.ToLowerInvariant() is "total" or "totalresults" or "totalcount" or "count" && p.Value.TryGetInt64(out var n) && n == 0)
                        return true;
                return false;
            default:
                return false;
        }
    }

    static bool IsNothingFoundObject(JsonElement obj)
    {
        // Single-string wrappers, e.g. keyword_search's {"markdown":"No wiki pages found for that query."}.
        var props = obj.EnumerateObject().ToList();
        if (props is [{ Value.ValueKind: JsonValueKind.String } only] && NothingFoundRegex().IsMatch(only.Value.GetString() ?? ""))
            return true;
        foreach (var p in props)
            if (p.Name.ToLowerInvariant() is "error" or "note" or "message" && p.Value.ValueKind == JsonValueKind.String && NothingFoundRegex().IsMatch(p.Value.GetString() ?? ""))
                return true;
        return false;
    }

    /// <summary>A tool failure (exception text, structured error) as opposed to an empty result.</summary>
    public static bool IsError(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return false;
        var text = result.Trim();
        if (text.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("\"Error:", StringComparison.OrdinalIgnoreCase))
            return true;
        if (text.Contains(BudgetExceededMarker, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var el = doc.RootElement;
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 1)
                el = el[0];
            if (el.ValueKind != JsonValueKind.Object)
                return false;
            foreach (var p in el.EnumerateObject())
                if (
                    p.Name.Equals("error", StringComparison.OrdinalIgnoreCase)
                    && p.Value.ValueKind == JsonValueKind.String
                    && p.Value.GetString() is { Length: > 0 } e
                    && !NothingFoundRegex().IsMatch(e)
                )
                    return true;
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^\s*(?:no\b.{0,80}\b(?:found|provided|match|matching|results?|data|connection|relationships?|registered)|nothing found|not found)", RegexOptions.IgnoreCase)]
    private static partial Regex NothingFoundRegex();
}
