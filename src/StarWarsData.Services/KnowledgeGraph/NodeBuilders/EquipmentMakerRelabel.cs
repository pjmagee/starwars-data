using StarWarsData.Models.Entities;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// Ship and vehicle equipment fields whose link is the component's manufacturer (issue #76).
///
/// <para>Equipment values name the maker and the model in one string — "ArMek SW-7 ion cannons
/// (36)", "Kuat Galaxy-15 ion engines (7)", "Merkuni propulsion units". No link matches the
/// whole value, so <see cref="NodeBuilderBase"/>'s multi-link fallback emits one edge per link
/// inside it, and the manufacturer link became <c>Home One armed_with ArMek</c>. The company is
/// a real fact about the ship — who made its parts — just not a weapon or an engine.</para>
///
/// <para>Clean replacement (Design-024 Pattern A): an <c>armed_with</c>, <c>has_engine</c>,
/// <c>has_shielding</c>, <c>has_sensors</c> or <c>has_hyperdrive</c> edge whose target is a
/// company becomes <c>component_made_by</c>; <c>SourceFieldLabel</c> keeps which part it was.
/// Applied by <see cref="NodeBuilderBase.Build"/> for every node type.</para>
/// </summary>
internal static class EquipmentMakerRelabel
{
    public const string ComponentMadeBy = "component_made_by";

    /// <summary>Equipment labels (FieldSemantics: Armament, Engine unit(s), Shielding, Sensor systems, Hyperdrive system).</summary>
    public static readonly IReadOnlySet<string> EquipmentLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "armed_with",
        "has_engine",
        "has_shielding",
        "has_sensors",
        "has_hyperdrive",
    };

    static readonly IReadOnlySet<string> CompanyTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Company", "RealCompany" };

    /// <summary><c>component_made_by</c> when <paramref name="label"/> is an equipment label and <paramref name="targetType"/> a company; otherwise null.</summary>
    public static string? For(string label, string targetType) => EquipmentLabels.Contains(label) && CompanyTypes.Contains(targetType) ? ComponentMadeBy : null;

    public static void Apply(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.ToId == 0)
                continue;
            if (For(edge.Label, ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, "")) is { } relabel)
                edge.Label = relabel;
        }
    }
}
