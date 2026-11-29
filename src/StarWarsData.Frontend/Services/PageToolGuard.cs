using System.Text.Json;
using Microsoft.Extensions.AI;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Makes the Copilot's browser-side tools (page-control <c>&lt;page&gt;_*</c> and global
/// <c>sp4_*</c>) survive a call with bad arguments.
///
/// <para>These tools are invoked by the client-side function loop inside the AG-UI chat client.
/// When the model omits a required argument or sends one of the wrong type, argument binding
/// throws, the loop lets the exception escape, and the whole Copilot turn ends in "Unexpected
/// error" — the user's request is lost for a mistake the model would correct if it were told.
/// The guard turns that failure into an ordinary tool result that names the tool's parameters,
/// so the model can call it again properly (spec 046 Track D; first seen as a
/// <c>timeline_select_event</c> call without <c>pageId</c>).</para>
///
/// <para>Only argument problems are caught. An exception thrown by the page action itself is a
/// real bug and still propagates.</para>
/// </summary>
public static class PageToolGuard
{
    /// <summary>Wraps every tool so that an argument-binding failure becomes a corrective result.</summary>
    public static List<AITool> Wrap(IEnumerable<AIFunction> tools) => [.. tools.Select(t => (AITool)(t as GuardedPageTool ?? new GuardedPageTool(t)))];

    /// <summary>The message the model receives instead of a crashed turn.</summary>
    internal static string Describe(AIFunction tool, Exception error)
    {
        var message = error.Message;
        var cut = message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        if (cut > 0)
            message = message[..cut];
        return $"{tool.Name} did not run: {message.TrimEnd('.')}. Its parameters are: {Parameters(tool)}. Call it again with every required parameter; nothing on the page has changed.";
    }

    /// <summary>"pageId (integer, required), name (string, optional)" from the tool's JSON schema.</summary>
    internal static string Parameters(AIFunction tool)
    {
        var schema = tool.JsonSchema;
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return "none";

        var required = schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array ? req.EnumerateArray().Select(r => r.GetString()).ToHashSet() : [];
        var parts = properties
            .EnumerateObject()
            .Select(p =>
            {
                var type = p.Value.TryGetProperty("type", out var t)
                    ? t.ValueKind == JsonValueKind.Array
                        ? t.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => x != "null") ?? "value"
                        : t.GetString() ?? "value"
                    : "value";
                return $"{p.Name} ({type}, {(required.Contains(p.Name) ? "required" : "optional")})";
            })
            .ToList();
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    sealed class GuardedPageTool(AIFunction inner) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            try
            {
                return await base.InvokeCoreAsync(arguments, cancellationToken);
            }
            // What argument binding throws: a missing required value (ArgumentException), or a value
            // that cannot be converted to the parameter type (JsonException and friends).
            catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException or InvalidCastException or NotSupportedException)
            {
                return Describe(InnerFunction, ex);
            }
        }
    }
}
