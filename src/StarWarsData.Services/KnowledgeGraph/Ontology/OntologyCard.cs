using System.Text;

namespace StarWarsData.Services.KnowledgeGraph.Ontology;

/// <summary>
/// Renders the compact schema card of the ontology prototype (spec 048, <c>Card</c> mode): the
/// class hierarchy and the most used relations as <c>label: Domain → Range</c>, in a few
/// thousand tokens. In-universe only — real-world publication types are listed by class name.
///
/// <para>Note: a schema card is a data fact in the prompt, which ADR-015 keeps out of the core
/// prompts. It exists here to be measured; shipping it would need an ADR-015 amendment.</para>
/// </summary>
public static class OntologyCard
{
    /// <summary>Relations listed: declared, at least this many edges, or with curated synonyms.</summary>
    const long MinEdges = 400;
    const int MaxRelations = 70;

    public static string Render(KgOntology o)
    {
        var sb = new StringBuilder();
        sb.AppendLine("KNOWLEDGE GRAPH SCHEMA (generated from the data)");
        sb.AppendLine("- A node's type is its infobox template; classes group types. Relations read `label: from-types → to-types`.");
        sb.AppendLine("  Walk a relation backwards by its inverse name (in brackets). * = a lineage (can be followed hop by hop).");
        sb.AppendLine("CLASSES");
        foreach (var cls in o.Classes.Where(c => c.Kind == "abstract" && c.Parent is not null))
        {
            var members = o.Classes.Where(c => c.Kind == "type" && c.Parent == cls.Name).OrderByDescending(c => c.Nodes).ToList();
            if (members.Count == 0)
                continue;
            if (members.All(m => m.Realm == "real-world"))
            {
                sb.AppendLine($"- {cls.Name} (real-world media): {string.Join(", ", members.Take(8).Select(m => m.Name))}{(members.Count > 8 ? ", …" : "")}");
                continue;
            }
            var parent = cls.Parent == OntologyCuration.Root ? "" : $" ⊂ {cls.Parent}";
            sb.AppendLine($"- {cls.Name}{parent}: {string.Join(", ", members.Select(m => m.Realm == "real-world" ? m.Name + " (real world)" : m.Name))}");
        }

        sb.AppendLine("RELATIONS");
        var picked = o
            .Relations.Where(r => r.Declared && (r.Edges >= MinEdges || r.Synonyms.Count > 0 || r.Transitive))
            .Where(r => r.Category is not "publication" and not "sequence")
            .OrderByDescending(r => r.Edges)
            .Take(MaxRelations);
        foreach (var byCategory in picked.GroupBy(r => r.Category ?? "other").OrderBy(g => g.Key))
        {
            sb.Append("- ").Append(byCategory.Key).Append(": ");
            sb.AppendJoin("; ", byCategory.Select(Describe));
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd() + "\n";
    }

    static string Describe(OntologyRelation r)
    {
        var from = string.Join("/", r.Domain.Take(3).Select(d => d.Type));
        var to = string.Join("/", r.Range.Take(3).Select(d => d.Type));
        var inverse =
            r.Symmetric ? " (symmetric)"
            : string.IsNullOrEmpty(r.Inverse) ? ""
            : $" [{r.Inverse}]";
        return $"{r.Label}{(r.Transitive ? "*" : "")}: {from} → {to}{inverse}";
    }
}
