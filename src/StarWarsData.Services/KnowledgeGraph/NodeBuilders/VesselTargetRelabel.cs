using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// Place-ranged labels whose infobox value is a vessel (issue #67).
///
/// <para>Some infobox fields that normally name a place name a ship or a ship class instead:
/// Yuuzhan Vong characters list the worldship class <c>Koros-Strohna</c> as their
/// <c>Homeworld</c>, objects are <c>Location</c>-ed on the Millennium Falcon, organisations are
/// <c>Headquartered</c> on the Lodestar, missions take <c>Place</c> on the Absolution, and food is
/// <c>Found</c> on the Halcyon. The link resolves correctly; the problem is that one label meant
/// both "on this planet" and "aboard this ship". The place labels feed spatial consumers
/// (galaxy map, citations, the ontology's declared ranges), and a ship has no position there.</para>
///
/// <para>Each relabel is a clean replacement (Design-024 Pattern A): the place label is gone for
/// that edge and an <c>…_aboard</c> label carries the vessel meaning. <c>SourceFieldLabel</c> is
/// kept. Applied by <see cref="NodeBuilderBase.Build"/> to every node type before the per-type
/// <c>OnFinalize</c>, so the rule holds for every template that uses these fields.</para>
/// </summary>
internal static class VesselTargetRelabel
{
    /// <summary>Place label → the label used when the target is a vessel.</summary>
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [KgLabels.Homeworld] = HomeVessel,
        ["located_at"] = "located_aboard",
        ["headquartered_at"] = "headquartered_aboard",
        [KgLabels.TookPlaceAt] = "took_place_aboard",
        ["found_at"] = "found_aboard",
    };

    public const string HomeVessel = "home_vessel";

    /// <summary>
    /// Vessel node types: the ontology's <c>Craft</c> class (ships, ship classes, ship series,
    /// space-station classes and vehicles). A named <c>SpaceStation</c> stays a Place.
    /// </summary>
    public static readonly IReadOnlySet<string> VesselTypes = new HashSet<string>(OntologyCuration.AbstractClasses["Craft"].Types, StringComparer.OrdinalIgnoreCase);

    /// <summary>The vessel label for <paramref name="label"/> when <paramref name="targetType"/> is a vessel; otherwise null.</summary>
    public static string? For(string label, string targetType) => VesselTypes.Contains(targetType) && Labels.TryGetValue(label, out var aboard) ? aboard : null;

    /// <summary>Relabel every edge in <paramref name="edges"/> whose place label points at a vessel.</summary>
    public static void Apply(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.ToId == 0)
                continue;
            var aboard = For(edge.Label, ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, ""));
            if (aboard is not null)
                edge.Label = aboard;
        }
    }
}
