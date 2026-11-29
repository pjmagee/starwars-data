using System.Text.RegularExpressions;
using StarWarsData.Models.Entities;
using StarWarsData.Services.KnowledgeGraph.Ontology;

namespace StarWarsData.Services.KnowledgeGraph.NodeBuilders;

/// <summary>
/// Shared per-side encoding helper for conflict-type NodeBuilders
/// (Battle, Mission, Duel, War, Campaign, Event).
///
/// <para>Wookieepedia's combat infoboxes encode each belligerent side using a
/// numbered field-name pattern: <c>side1..4</c>, <c>commanders1..4</c>,
/// <c>ppl1..4</c>, <c>unit1..4</c>. The generic loop emits one edge per link
/// but loses the side index — so questions like "who commanded the Separatists
/// at Geonosis" can't be answered without joining through <c>belligerent</c>
/// edges to identify which side was Separatist.</para>
///
/// <para>Design-024 Pattern B: each per-type builder calls
/// <see cref="StampSideIndex"/> from <c>OnFinalize</c>. The helper parses the
/// trailing digit from <c>edge.Meta.SourceFieldLabel</c> and stamps
/// <c>edge.Meta.SideIndex</c>.</para>
///
/// <para>Also filters out commander edges with implausible target types
/// (<c>Religion, CelestialBody, Species, Family, Company</c>) — the survey
/// found ~10% of <c>commanders</c> edges target invalid types as a result of
/// MediaWiki link parsing noise on multi-link values like
/// <c>"Sith Order's Darth Maul"</c>. Drop them rather than silently flag.</para>
///
/// <para>Issue #76, two relabels on the numbered side fields:</para>
/// <list type="bullet">
///   <item>A side named after a person in the possessive ("Darth Revan's Sith Empire",
///   "Gault Rennow's crew") links the person, not a group. The person led that side, so the
///   <c>belligerent</c> edge becomes <c>commanded_by</c> with the same side index. A person
///   listed plainly as a side (duellists, lone combatants) stays a <c>belligerent</c>.</item>
///   <item>Mission infoboxes use <c>ppl1..4</c> for the forces on each side: people, but also
///   ship classes, vehicles, droid models, troop types and species ("5 T-65 X-wing
///   starfighters", "Gotal mercenaries"). Non-people targets become <c>forces_involved</c>;
///   people and droids stay <c>participants</c>. A link to a page that is not a node is a
///   generic article ("mercenaries", "battle droids", "starship") — a kind of force, never a
///   specific person — so it is <c>forces_involved</c> too.</item>
/// </list>
/// <para>Follow-up: a <c>ppl</c> value that also links a typed person ("Captain Bolvan",
/// "Jedi youngling Kildo") describes that person. Its links to pages that are not nodes are
/// titles and roles, so they are dropped instead of becoming <c>forces_involved</c>.</para>
/// </summary>
internal static class ConflictSideEncoder
{
    static readonly Regex SideSuffix = new(@"^(commanders|ppl|unit|side)([1-4])$", RegexOptions.Compiled);

    /// <summary>
    /// Target types that are never plausible commanders. The wiki's combat
    /// infobox parser has been observed to emit these as commander edges via
    /// noise links inside qualifier text. The set is intentionally small — only
    /// types that cannot literally command a battle (a <c>Religion</c> doesn't
    /// command, a religion's leader does; a <c>CelestialBody</c> doesn't command;
    /// etc.). Larger types like <c>Government</c> are preserved because the
    /// commander-of-a-state pattern is real (e.g. Empire Day commander = Emperor).
    /// </summary>
    static readonly HashSet<string> ImplausibleCommanderTargets = new(StringComparer.OrdinalIgnoreCase) { "Religion", KgNodeTypes.CelestialBody, KgNodeTypes.Species, KgNodeTypes.Family, "Company" };

    public const string Belligerent = "belligerent";
    public const string CommandedBy = "commanded_by";
    public const string Participants = "participants";
    public const string ForcesInvolved = "forces_involved";

    static readonly IReadOnlySet<string> People = OntologyCuration.TypesUnder("Agent");

    /// <summary>Target types of <c>ppl</c> fields that are forces rather than people: craft, groups, equipment and species.</summary>
    public static readonly IReadOnlySet<string> ForceTypes = new HashSet<string>(
        OntologyCuration.TypesUnder("Craft").Concat(OntologyCuration.TypesUnder("Group")).Concat(OntologyCuration.TypesUnder("Object")).Concat(OntologyCuration.TypesUnder("Lifeform")),
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    /// True when <paramref name="linkText"/> is used in the possessive in <paramref name="rawValue"/>:
    /// the link text itself ends in <c>'s</c> ("Revan's"), or the value continues it with
    /// <c>'s</c> / <c>'</c> ("Darth Malak's Sith Empire", "Jabba Desilijic Tiure' forces").
    /// Straight and curly apostrophes both count.
    /// </summary>
    public static bool IsPossessive(string linkText, string? rawValue)
    {
        if (string.IsNullOrEmpty(linkText))
            return false;
        if (EndsPossessive(linkText))
            return true;
        if (string.IsNullOrEmpty(rawValue))
            return false;
        for (var at = rawValue.IndexOf(linkText, StringComparison.OrdinalIgnoreCase); at >= 0; at = rawValue.IndexOf(linkText, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var rest = rawValue.AsSpan(at + linkText.Length);
            if (rest.Length > 0 && rest[0] is '\'' or '\u2019' && (rest.Length == 1 || rest[1] is 's' or 'S' or ' '))
                return true;
        }
        return false;
    }

    static bool EndsPossessive(string text) => text.Length > 2 && text[^1] is 's' or 'S' && text[^2] is '\'' or '\u2019';

    /// <summary>
    /// Walk <paramref name="edges"/>, stamp <c>Meta.SideIndex</c> on every edge
    /// originating from a numbered side field, and drop commander edges with
    /// implausible target types.
    /// </summary>
    public static void StampSideIndex(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        var valuesNamingAPerson = ValuesNamingAPerson(ctx, edges);
        for (var i = edges.Count - 1; i >= 0; i--)
        {
            var edge = edges[i];
            var sourceField = edge.Meta?.SourceFieldLabel;
            if (string.IsNullOrEmpty(sourceField))
                continue;

            var match = SideSuffix.Match(sourceField);
            if (!match.Success)
                continue;

            var prefix = match.Groups[1].Value;
            var side = int.Parse(match.Groups[2].Value);

            // Drop commander edges with implausible target types (per the survey).
            if (string.Equals(prefix, "commanders", StringComparison.OrdinalIgnoreCase))
            {
                var targetType = ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, "");
                if (ImplausibleCommanderTargets.Contains(targetType))
                {
                    edges.RemoveAt(i);
                    continue;
                }
            }

            var target = ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, "");

            // A ppl value that links a person is about that person: its other links that are not
            // nodes are titles and roles ("Captain" in "Captain Bolvan", "majordomo" in
            // "Ogomoor, majordomo for Soergg the Hutt"), not a generic force.
            if (prefix == "ppl" && edge.Label == Participants && target.Length == 0 && edge.ToId != 0 && edge.Meta?.RawValue is { } raw && valuesNamingAPerson.Contains((sourceField, raw)))
            {
                edges.RemoveAt(i);
                continue;
            }

            if (prefix == "side" && edge.Label == Belligerent && People.Contains(target) && IsPossessive(edge.ToName, edge.Meta?.RawValue))
                edge.Label = CommandedBy;
            else if (prefix == "ppl" && edge.Label == Participants && (ForceTypes.Contains(target) || (target.Length == 0 && edge.ToId != 0)))
                edge.Label = ForcesInvolved;

            edge.Meta ??= new EdgeMeta();
            edge.Meta.SideIndex = side;
        }
    }

    /// <summary>The (field, raw value) pairs of multi-link <c>ppl</c> values with a link to a typed person or droid.</summary>
    static HashSet<(string Field, string Raw)> ValuesNamingAPerson(NodeBuilderContext ctx, List<RelationshipEdge> edges)
    {
        var set = new HashSet<(string, string)>();
        foreach (var edge in edges)
        {
            if (edge.Meta is not { SourceFieldLabel: { } field, RawValue: { } raw } || !field.StartsWith("ppl", StringComparison.OrdinalIgnoreCase))
                continue;
            if (People.Contains(ctx.NodeTypeByPageId.GetValueOrDefault(edge.ToId, "")))
                set.Add((field, raw));
        }
        return set;
    }
}
