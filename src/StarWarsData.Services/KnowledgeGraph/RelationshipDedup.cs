using StarWarsData.Models.Entities;
using StarWarsData.Models.Queries;

namespace StarWarsData.Services.KnowledgeGraph;

/// <summary>
/// One relationship is often stored twice in <c>kg.edges</c>: once from each article's infobox
/// (<c>Luke -[master_of]-&gt; Brakiss</c> from Luke's "Apprentices", <c>Brakiss -[apprentice_of]-&gt; Luke</c>
/// from Brakiss's "Masters"). About 11% of edges have such a reverse twin. Both stay in the data
/// because each carries its own evidence and metadata, and lineage/path traversal reads either
/// spelling. Every read that shows relationships to a person or the agent collapses the pair
/// here so lists and counts show it once (issue #58).
/// </summary>
public static class RelationshipDedup
{
    /// <summary>
    /// Key for a relationship read from one entity's side: the label as it reads from that entity
    /// (inbound edges already mapped to their reverse) plus the other entity. A forward edge and
    /// its reversed twin share this key.
    /// </summary>
    public static (string Label, int OtherId) PerspectiveKey(string displayLabel, int otherId) => (displayLabel.ToLowerInvariant(), otherId);

    /// <summary>
    /// Collapse rows that describe the same relationship from the entity's side. The surviving row
    /// is the higher-weight one; on a tie, a Phase 1 row beats a Holocron-only Add and an outgoing
    /// row (the entity's own infobox) beats an inbound one. Fields the survivor lacks (years,
    /// qualifier, Holocron annotation) are filled from the dropped twin, and the Holocron
    /// timestamp is the newest of the two. Order of first appearance is kept.
    /// </summary>
    public static List<EntityEdgeRowDto> MergeRows(IEnumerable<(EntityEdgeRowDto Row, double Weight)> rows)
    {
        var order = new List<(string, int)>();
        var best = new Dictionary<(string, int), (EntityEdgeRowDto Row, double Weight)>();

        foreach (var candidate in rows)
        {
            var key = PerspectiveKey(candidate.Row.Label, candidate.Row.OtherId);
            if (!best.TryGetValue(key, out var current))
            {
                best[key] = candidate;
                order.Add(key);
                continue;
            }

            var (primary, secondary) = Prefer(candidate, current) ? (candidate, current) : (current, candidate);
            best[key] = (Merge(primary.Row, secondary.Row), Math.Max(primary.Weight, secondary.Weight));
        }

        return order.Select(k => best[k].Row).ToList();
    }

    static bool Prefer((EntityEdgeRowDto Row, double Weight) a, (EntityEdgeRowDto Row, double Weight) b)
    {
        if (a.Weight != b.Weight)
            return a.Weight > b.Weight;
        if (a.Row.IsHolocronOnly != b.Row.IsHolocronOnly)
            return !a.Row.IsHolocronOnly;
        return a.Row.Direction == "out" && b.Row.Direction != "out";
    }

    static EntityEdgeRowDto Merge(EntityEdgeRowDto primary, EntityEdgeRowDto secondary)
    {
        var newest = Newer(primary, secondary);
        return new EntityEdgeRowDto
        {
            Label = primary.Label,
            Direction = primary.Direction,
            OtherId = primary.OtherId,
            OtherName = string.IsNullOrEmpty(primary.OtherName) ? secondary.OtherName : primary.OtherName,
            OtherType = string.IsNullOrEmpty(primary.OtherType) ? secondary.OtherType : primary.OtherType,
            FromYear = primary.FromYear ?? secondary.FromYear,
            ToYear = primary.ToYear ?? secondary.ToYear,
            Phase1Qualifier = primary.Phase1Qualifier ?? secondary.Phase1Qualifier,
            // A Phase 1 record exists if either twin is one.
            IsHolocronOnly = primary.IsHolocronOnly && secondary.IsHolocronOnly,
            Role = primary.Role ?? secondary.Role,
            Qualifier = primary.Qualifier ?? secondary.Qualifier,
            Description = primary.Description ?? secondary.Description,
            HolocronAppliedAt = newest?.HolocronAppliedAt,
            HolocronJobId = newest?.HolocronJobId,
            HolocronAgentVersion = newest?.HolocronAgentVersion,
        };
    }

    static EntityEdgeRowDto? Newer(EntityEdgeRowDto a, EntityEdgeRowDto b) =>
        (a.HolocronAppliedAt, b.HolocronAppliedAt) switch
        {
            (null, null) => null,
            (null, _) => b,
            (_, null) => a,
            _ => b.HolocronAppliedAt > a.HolocronAppliedAt ? b : a,
        };

    /// <summary>
    /// Edges already rewritten to read from the entity's side (<c>FromId</c> is the entity), with
    /// reverse twins removed: the higher-weight copy of each (label, other entity) pair is kept.
    /// Input order is otherwise preserved.
    /// </summary>
    public static List<RelationshipEdge> DistinctFromEntity(IEnumerable<RelationshipEdge> edges) =>
        edges.GroupBy(e => PerspectiveKey(e.Label, e.ToId)).Select(g => g.OrderByDescending(e => e.Weight).First()).ToList();

    /// <summary>
    /// Tracks relationships across many nodes (the Graph Explorer BFS), where an edge can be seen
    /// as stored, flipped to read from the other end, or as its reverse twin from either end.
    /// <see cref="TryAdd"/> accepts the first spelling and rejects the rest.
    /// </summary>
    public sealed class Tracker
    {
        readonly HashSet<(int, int, string)> _seen = [];
        readonly HashSet<(int, int, string)> _mirrors = [];

        /// <summary>
        /// Record <paramref name="fromId"/> -[<paramref name="label"/>]-&gt; <paramref name="toId"/>.
        /// Returns false when that relationship was already recorded, or when it is the mirror
        /// (<c>toId -[reverse]-&gt; fromId</c>) of one that was. Callers that feed stored-orientation
        /// edges first get the stored spelling.
        /// </summary>
        public bool TryAdd(int fromId, int toId, string label)
        {
            var key = (fromId, toId, label.ToLowerInvariant());
            if (_seen.Contains(key) || _mirrors.Contains(key))
                return false;

            // Symmetric labels (sibling_of) are their own reverse, so A→B also matches B→A.
            // Mirrors live in their own set: several forward labels share one reverse
            // (has_event, has_important_event → happened_in), and those stay distinct.
            if (KnowledgeGraphQueryService.TryGetReverse(label, out var reverse))
            {
                var mirror = (toId, fromId, reverse.ToLowerInvariant());
                if (_seen.Contains(mirror))
                    return false;
                _mirrors.Add(mirror);
            }

            _seen.Add(key);
            return true;
        }
    }

    /// <summary>
    /// Fold per-edge (entity, label, other entity) rows into per-entity label counts, counting
    /// each relationship once even when both twins were returned. Inbound labels must already
    /// be mapped to their reverse.
    /// </summary>
    public static Dictionary<int, Dictionary<string, int>> CountLabels(IEnumerable<(int EntityId, string Label, int OtherId)> rows)
    {
        var result = new Dictionary<int, Dictionary<string, int>>();
        foreach (var group in rows.Distinct(PerEntityComparer.Instance).GroupBy(r => r.EntityId))
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in group)
                counts[r.Label] = counts.GetValueOrDefault(r.Label) + 1;
            result[group.Key] = counts;
        }
        return result;
    }

    sealed class PerEntityComparer : IEqualityComparer<(int EntityId, string Label, int OtherId)>
    {
        public static readonly PerEntityComparer Instance = new();

        public bool Equals((int EntityId, string Label, int OtherId) x, (int EntityId, string Label, int OtherId) y) =>
            x.EntityId == y.EntityId && x.OtherId == y.OtherId && string.Equals(x.Label, y.Label, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((int EntityId, string Label, int OtherId) obj) => HashCode.Combine(obj.EntityId, obj.OtherId, obj.Label.ToLowerInvariant());
    }
}
