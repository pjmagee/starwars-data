using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// Year <c>Events</c> links that are not events (issue #74).
///
/// <para>A Year page's <c>Events</c> field is a list of sentences — "Chewbacca is born",
/// "The Galactic Empire begins the Ghorman project under ISB Supervisor Dedra Meero". The
/// generic loop finds no link equal to the whole sentence and falls back to one
/// <c>has_event</c> edge per link inside it, so <c>200 BBY has_event Chewbacca</c> claimed a
/// character was an event. Widening the <c>has_event</c> range would keep that claim; the
/// links name who and what took part, so they get their own label.</para>
///
/// <para>Clean replacement (Design-024 Pattern A): a <c>has_event</c> edge whose target is not
/// an Occurrence node (an event, holiday, election, competition or conflict) becomes
/// <c>event_involves</c>; <c>SourceFieldLabel</c> is kept. That includes links to pages that
/// are not nodes — mostly the sentence's verbs and nouns ("born", "planet", "death"): only a
/// typed event earns <c>has_event</c>. Applied from the Year builder's <c>OnFinalize</c>.</para>
/// </summary>
internal static class YearEventRelabel
{
    public const string HasEvent = "has_event";
    public const string EventInvolves = "event_involves";

    /// <summary>Node types that are events: the ontology's <c>Occurrence</c> class and its subclasses.</summary>
    public static readonly IReadOnlySet<string> EventTypes = OntologyCuration.TypesUnder("Occurrence");

    /// <summary>The label for a Year <c>has_event</c> edge pointing at <paramref name="targetType"/>.</summary>
    public static string For(string targetType) => EventTypes.Contains(targetType) ? HasEvent : EventInvolves;

    public static void Apply(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.ToId == 0 || !string.Equals(edge.Label, HasEvent, StringComparison.OrdinalIgnoreCase))
                continue;
            edge.Label = For(ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, ""));
        }
    }
}
