using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// The generic infobox <c>Affiliation</c> field, by source and target class (issue #75).
///
/// <para>Every template's <c>Affiliation</c> / <c>Affiliation(s)</c> field became
/// <c>affiliated_with</c>, whatever it linked to. Wookieepedia uses the field for different
/// facts depending on the page: on a weapon, armour or swoop bike it names who uses it; on a
/// hut, estate or cantina it names the owner; on a dish it names the cantina that serves it;
/// on a character it names the academy or casino they work from; and on cosmetics and
/// characters from <i>Star Wars: Hunters</i> it names the in-universe sporting show
/// <c>Hunters of the Outer Rim</c> (an Event, correctly typed).</para>
///
/// <para>Rules (first match wins), for edges still labelled <c>affiliated_with</c> after the
/// per-type <c>OnFinalize</c> refinements (Character, Droid, StarshipClass, IndividualShip run
/// first and keep their more specific labels):</para>
/// <list type="bullet">
///   <item>Object or Craft source → Agent or Species target: <c>used_by</c>. Objects and ships
///   have a separate <c>Owner(s)</c> field (<c>owned_by</c>), so <c>Affiliation</c> on them is
///   the wielder, pilot or user — "Boba Fett's proton torpedo launcher", a podracer's pilot,
///   the Akwin net gun of the Akwin.</item>
///   <item>Place source → Agent target: <c>owned_by</c>. A place whose affiliation is one person
///   is that person's property or seat: Yoda's hut, Sturg Ganna's estate, Brotwu's.</item>
///   <item>Any source → Craft target (a named ship, a ship class): the crew and complement of
///   that ship. A person or droid <c>serves_aboard</c> it (the FarStar's crew, a cruiser's
///   droids); food is <c>served_at</c> it (the diner ship Tuggs' Grub); anything else — a
///   mounted weapon, an auxiliary shuttle, a band — is <c>located_aboard</c> it.</item>
///   <item>Any source → Occurrence target (event, holiday, conflict…): <c>involved_in_event</c>.</item>
///   <item>Food source → non-astronomical Place target: <c>served_at</c>.</item>
///   <item>Any other source → non-astronomical Place target (Structure, Location, City,
///   SpaceStation, Store…): <c>based_at</c> — academies, cantinas and casinos people work
///   from or attend.</item>
/// </list>
/// <para>Left as <c>affiliated_with</c> (the declared range is widened instead, because these
/// are genuine allegiances): a person's allegiance to another person (Jabba's enforcers), a
/// species as a political actor, and planets, systems and sectors standing for their polity.</para>
///
/// <para>Clean replacement (Design-024 Pattern A); <c>SourceFieldLabel</c> is kept. Applied by
/// <see cref="NodeBuilderBase.Build"/> after <c>OnFinalize</c>, for every node type.</para>
/// </summary>
internal static class AffiliationRelabel
{
    public const string AffiliatedWith = "affiliated_with";
    public const string UsedBy = "used_by";
    public const string OwnedBy = "owned_by";
    public const string InvolvedInEvent = "involved_in_event";
    public const string ServedAt = "served_at";
    public const string BasedAt = "based_at";
    public const string ServesAboard = "serves_aboard";
    public const string LocatedAboard = "located_aboard";

    /// <summary>The infobox fields this rule covers ("Affiliated organizations" and "Affiliations involved" always name groups).</summary>
    public static readonly IReadOnlySet<string> Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Affiliation", "Affiliation(s)" };

    static readonly IReadOnlySet<string> Agents = OntologyCuration.TypesUnder("Agent");
    static readonly IReadOnlySet<string> Things = Union(OntologyCuration.TypesUnder("Object"), OntologyCuration.TypesUnder("Craft"));
    static readonly IReadOnlySet<string> Places = OntologyCuration.TypesUnder("Place");
    static readonly IReadOnlySet<string> AstronomicalPlaces = OntologyCuration.TypesUnder("AstronomicalPlace");
    static readonly IReadOnlySet<string> Occurrences = OntologyCuration.TypesUnder("Occurrence");
    static readonly IReadOnlySet<string> Crafts = OntologyCuration.TypesUnder("Craft");

    /// <summary>The label an <c>Affiliation</c> edge from <paramref name="sourceType"/> to <paramref name="targetType"/> should carry.</summary>
    public static string For(string sourceType, string targetType)
    {
        if (Things.Contains(sourceType) && (Agents.Contains(targetType) || targetType == KgNodeTypes.Species))
            return UsedBy;
        if (Places.Contains(sourceType) && Agents.Contains(targetType))
            return OwnedBy;
        if (Crafts.Contains(targetType))
            return Agents.Contains(sourceType) ? ServesAboard
                : sourceType == KgNodeTypes.Food ? ServedAt
                : LocatedAboard;
        if (Occurrences.Contains(targetType))
            return InvolvedInEvent;
        if (Places.Contains(targetType) && !AstronomicalPlaces.Contains(targetType))
            return sourceType == KgNodeTypes.Food ? ServedAt : BasedAt;
        return AffiliatedWith;
    }

    public static void Apply(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        foreach (var edge in edges)
        {
            if (edge.ToId == 0 || !string.Equals(edge.Label, AffiliatedWith, StringComparison.OrdinalIgnoreCase))
                continue;
            if (edge.Meta?.SourceFieldLabel is not { } field || !Fields.Contains(field))
                continue;
            edge.Label = For(ctx.Type, ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, ""));
        }
    }

    static HashSet<string> Union(IReadOnlySet<string> a, IReadOnlySet<string> b) => new(a.Concat(b), StringComparer.OrdinalIgnoreCase);
}
