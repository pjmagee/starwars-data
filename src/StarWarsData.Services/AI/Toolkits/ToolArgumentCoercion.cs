using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace StarWarsData.Services;

/// <summary>
/// Creates the data toolkits' <see cref="AIFunction"/>s with tolerant binding for list
/// parameters. The schema still says <c>names: string[]</c> / <c>entityIds: integer[]</c>, but
/// a model occasionally sends a bare scalar ("Yoda", 452890) or a comma-separated string
/// ("parent_of, child_of"). Without tolerance that is a binding failure, M.E.AI substitutes
/// "Error: Function failed." and the turn is spent on a retry.
///
/// Tolerance is applied through <see cref="AIFunctionFactoryOptions.ConfigureParameterBinding"/>,
/// NOT through JSON converters: a custom converter makes the schema generator emit an untyped
/// parameter (<c>{}</c>), which would hide from the model that the parameter is an array at all.
/// </summary>
static class ToolArgumentCoercion
{
    /// <summary>
    /// <see cref="AIFunctionFactory.Create(Delegate, AIFunctionFactoryOptions?)"/> with the canonical tool
    /// name, the shared serializer options and tolerant <c>List&lt;string&gt;</c> / <c>List&lt;int&gt;</c> binding.
    /// The description comes from the method's <c>[Description]</c> attribute.
    /// </summary>
    public static AIFunction Create(Delegate method, string name, JsonSerializerOptions serializerOptions) =>
        AIFunctionFactory.Create(
            method,
            new AIFunctionFactoryOptions
            {
                Name = name,
                SerializerOptions = serializerOptions,
                ConfigureParameterBinding = parameter =>
                    parameter.ParameterType == typeof(List<string>) ? new AIFunctionFactoryOptions.ParameterBindingOptions { BindParameter = BindStringList }
                    : parameter.ParameterType == typeof(List<int>) ? new AIFunctionFactoryOptions.ParameterBindingOptions { BindParameter = BindIntList }
                    : default,
            }
        );

    static object? BindStringList(ParameterInfo parameter, AIFunctionArguments arguments) =>
        TryGetArgument(parameter, arguments, out var value) ? ToStringList(value)
        : parameter.HasDefaultValue ? parameter.DefaultValue
        : new List<string>();

    static object? BindIntList(ParameterInfo parameter, AIFunctionArguments arguments) =>
        TryGetArgument(parameter, arguments, out var value) ? ToIntList(value)
        : parameter.HasDefaultValue ? parameter.DefaultValue
        : new List<int>();

    static bool TryGetArgument(ParameterInfo parameter, AIFunctionArguments arguments, out object value)
    {
        value = null!;
        if (parameter.Name is null || !arguments.TryGetValue(parameter.Name, out var raw) || raw is null)
            return false;
        if (raw is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            return false;
        value = raw;
        return true;
    }

    /// <summary>A lone string is one value unless it is clearly a list ("a, b" / "a; b").</summary>
    internal static List<string> ToStringList(object? value)
    {
        var list = new List<string>();
        switch (value)
        {
            case null:
                break;
            case string s:
                list.AddRange(s.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                break;
            case JsonElement { ValueKind: JsonValueKind.String } e:
                list.AddRange(ToStringList(e.GetString()));
                break;
            case JsonElement { ValueKind: JsonValueKind.Array } e:
                foreach (var item in e.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                        list.Add(text.Trim());
                    else if (item.ValueKind == JsonValueKind.Number)
                        list.Add(item.GetRawText());
                }
                break;
            case JsonElement { ValueKind: JsonValueKind.Number } e:
                list.Add(e.GetRawText());
                break;
            case JsonElement:
                break;
            case IEnumerable items:
                foreach (var item in items)
                {
                    if (Convert.ToString(item, CultureInfo.InvariantCulture) is { Length: > 0 } text)
                        list.Add(text.Trim());
                }
                break;
            default:
                if (Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } single)
                    list.Add(single);
                break;
        }
        return list;
    }

    internal static List<int> ToIntList(object? value)
    {
        var list = new List<int>();
        switch (value)
        {
            case null:
                break;
            case int i:
                list.Add(i);
                break;
            case string s:
                AddParsed(s, list);
                break;
            case JsonElement { ValueKind: JsonValueKind.Number } e:
                AddNumber(e, list);
                break;
            case JsonElement { ValueKind: JsonValueKind.String } e:
                AddParsed(e.GetString(), list);
                break;
            case JsonElement { ValueKind: JsonValueKind.Array } e:
                foreach (var item in e.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number)
                        AddNumber(item, list);
                    else if (item.ValueKind == JsonValueKind.String)
                        AddParsed(item.GetString(), list);
                }
                break;
            case JsonElement:
                break;
            case IEnumerable items:
                foreach (var item in items)
                    AddParsed(Convert.ToString(item, CultureInfo.InvariantCulture), list);
                break;
            default:
                AddParsed(Convert.ToString(value, CultureInfo.InvariantCulture), list);
                break;
        }
        return list;
    }

    static void AddNumber(JsonElement element, List<int> list)
    {
        if (element.TryGetInt32(out var n))
            list.Add(n);
        else if (element.TryGetDouble(out var d) && d is >= int.MinValue and <= int.MaxValue && Math.Abs(d % 1) < double.Epsilon)
            list.Add((int)d);
    }

    static void AddParsed(string? value, List<int> list)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        foreach (var part in value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                list.Add(n);
        }
    }
}
