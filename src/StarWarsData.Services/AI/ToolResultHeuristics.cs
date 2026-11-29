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
    /// The property that carries a tool's rows on the consolidated tool surface (ADR-013):
    /// <c>search_entities</c> → <c>results[].matches</c>, <c>search_pages</c> → <c>pages</c>,
    /// <c>count_entities</c> / <c>top_connected_entities</c> / <c>count_by_year_range</c> →
    /// <c>rows</c>, <c>get_entity_details</c> / <c>find_entities_by_year</c> → <c>entities</c>.
    /// When it is empty the result is empty, whatever advice is attached next to it
    /// (<c>suggestions</c>, <c>availableLabels</c>, <c>commonValues</c>, a <c>note</c>).
    /// </summary>
    static readonly HashSet<string> s_rowListNames = new(StringComparer.OrdinalIgnoreCase) { "results", "matches", "pages", "rows", "entities" };

    /// <summary>
    /// True when a data tool came back with nothing usable. Decided in this order: an empty array;
    /// an object whose row list is empty (or holds only lookups that matched nothing); an object
    /// whose only arrays are empty; a total of 0 (a positive total means data); and only then a
    /// "No … found" note. A repeated-call wrapper (<c>{ "note": …, "result": … }</c>, ADR-014) is
    /// judged by the result it carries.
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
                if (RepeatedCallResult(el) is { } cached)
                    return IsEmptyElement(cached);
                // Data decides before prose does. The consolidated tools recover from an over-narrow
                // argument and say so in `note` ("No relationships labelled x; returned all of them"):
                // such a result carries rows and is NOT empty, although its note reads like a miss.
                foreach (var p in el.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Array && s_rowListNames.Contains(p.Name))
                        return IsEmptyRowList(p.Value);
                var arrays = el.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array).ToList();
                if (arrays.Count > 0 && arrays.All(p => p.Value.GetArrayLength() == 0))
                    return true;
                foreach (var p in el.EnumerateObject())
                    if (
                        p.Value.ValueKind == JsonValueKind.Number
                        && p.Name.ToLowerInvariant() is "total" or "totalresults" or "totalcount" or "totalmatches" or "count"
                        && p.Value.TryGetInt64(out var n)
                    )
                        return n == 0;
                return IsNothingFoundObject(el);
            default:
                return false;
        }
    }

    /// <summary>
    /// An empty row list, or one whose every item found nothing: a per-name lookup with no matches
    /// (<c>{ name, matches: [] }</c>) or a "nothing found" object. A lookup group WITH matches counts
    /// as data even when its note explains a fallback ("No Organization of that name; it is a Religion").
    /// </summary>
    static bool IsEmptyRowList(JsonElement list)
    {
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return false;
            var hasRowList = false;
            var hasRows = false;
            foreach (var p in item.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Array || !s_rowListNames.Contains(p.Name))
                    continue;
                hasRowList = true;
                hasRows |= p.Value.GetArrayLength() > 0;
            }
            if (hasRows)
                return false;
            if (!hasRowList && !IsNothingFoundObject(item))
                return false;
        }
        return true;
    }

    /// <summary>The <c>result</c> of a repeated-call wrapper — exactly <c>{ "note", "result" }</c> — or null.</summary>
    static JsonElement? RepeatedCallResult(JsonElement obj)
    {
        JsonElement? result = null;
        var count = 0;
        foreach (var p in obj.EnumerateObject())
        {
            count++;
            if (p.NameEquals("result"))
                result = p.Value;
            else if (!p.NameEquals("note"))
                return null;
        }
        return count == 2 ? result : null;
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
