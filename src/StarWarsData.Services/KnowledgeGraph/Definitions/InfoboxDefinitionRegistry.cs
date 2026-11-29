using System.Collections.Concurrent;

namespace StarWarsData.Services.KnowledgeGraph.Definitions;

/// <summary>
/// Per-template definition lookup. For each template (Battle, Character, Organization…)
/// produces an <see cref="InfoboxDefinition"/> containing ONLY the fields that template
/// actually has in the wiki data, classified using the global <see cref="FieldSemantics"/>.
///
/// <para>
/// Two data sources are combined at lookup time:
/// <list type="bullet">
///   <item><see cref="TemplateFields"/> — which fields each template actually has (auto-generated from MongoDB)</item>
///   <item><see cref="FieldSemantics"/> — what each field means (hand-curated semantic mappings)</item>
/// </list>
/// </para>
///
/// <para>
/// This solves the template-collision problem: if "Type" appears on both Character and
/// Starship with different meanings, each template's definition can still route it
/// through its own slice of the semantic lookup. It also ensures unknown-to-semantics
/// fields on a template fall through to the fallback link-extraction path instead of
/// being silently classified as something unrelated.
/// </para>
/// </summary>
public static class InfoboxDefinitionRegistry
{
    static readonly ConcurrentDictionary<string, InfoboxDefinition> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fallback definition used for templates not present in <see cref="TemplateFields"/>
    /// (rare — usually because the template has fewer than 5 pages or hasn't been
    /// re-inventoried yet). Exposes the full global semantic dictionary so unknown
    /// pages still get sensible classification.
    /// </summary>
    public static readonly InfoboxDefinition Fallback = BuildFallback();

    /// <summary>
    /// Get the definition for a specific template type. Returns the fallback
    /// (full global semantics) for templates not in the whitelist.
    /// </summary>
    public static InfoboxDefinition ForTemplate(string? templateName)
    {
        if (string.IsNullOrEmpty(templateName))
            return Fallback;

        return _cache.GetOrAdd(templateName, BuildForTemplate);
    }

    /// <summary>
    /// Look up the edge metadata for a field on a specific template.
    /// Returns null if the field is not a relationship on that template.
    /// </summary>
    public static LabelDefinition? FindRelationship(string templateName, string fieldLabel)
    {
        var def = ForTemplate(templateName);
        return def.Relationships.TryGetValue(fieldLabel, out var rel) ? rel : null;
    }

    /// <summary>
    /// True if the given field is a scalar property on the given template.
    /// </summary>
    public static bool IsProperty(string templateName, string fieldLabel)
    {
        var def = ForTemplate(templateName);
        return def.Properties.Contains(fieldLabel);
    }

    /// <summary>
    /// Look up the temporal facet mapping for a field on a specific template.
    /// Returns null if the field is not a temporal field on that template.
    /// </summary>
    public static TemporalFieldDefinition? FindTemporal(string templateName, string fieldLabel)
    {
        var def = ForTemplate(templateName);
        return def.TemporalFields.TryGetValue(fieldLabel, out var temp) ? temp : null;
    }

    /// <summary>
    /// All distinct edge label definitions across the global semantics registry,
    /// paired with the canonical edge label. Used to populate <c>kg.labels</c>.
    /// </summary>
    public static IEnumerable<LabelDefinition> AllLabelDefinitions() => FieldSemantics.Relationships.Values.DistinctBy(d => d.Label);

    /// <summary>
    /// True if a title-like target (TitleOrPosition, ForcePower, LightsaberForm) on an edge with
    /// this label is qualifier noise to drop. On a person-only label it always is ("Commander:
    /// Admiral" names no one). On a label that accepts people and groups (<c>belligerent</c>,
    /// <c>affiliated_with</c>, <c>owned_by</c>…) a title that is the whole value is a group
    /// descriptor ("Dark Jedi", "Bounty hunters", "Emperor's Hand" as a side or affiliation) and
    /// is kept; only a title inside a longer value ("Darth" in "Darth Gravid", "Padawan" in
    /// "Padawan Luke Skywalker") is dropped. <paramref name="rawValue"/> is
    /// <c>EdgeMeta.RawValue</c>: null when the link text was the whole value (issues #75 / #76).
    /// </summary>
    public static bool IsTitleQualifier(string edgeLabel, string? rawValue)
    {
        var targetsPerson = false;
        var targetsGroup = false;
        foreach (var def in FieldSemantics.Relationships.Values)
        {
            if (def.Label != edgeLabel)
                continue;
            targetsPerson |= def.TargetsPerson;
            targetsGroup |= def.TargetsGroup;
        }
        return targetsPerson && (!targetsGroup || rawValue is not null);
    }

    static InfoboxDefinition BuildForTemplate(string templateName)
    {
        var def = new InfoboxDefinition(templateName);

        if (!TemplateFields.ByTemplate.TryGetValue(templateName, out var fields))
        {
            // Unknown template — return an empty scoped definition. Callers will fall
            // back to link-extraction for any field with links; no stale semantics leak in.
            return def;
        }

        // Intersect the template's actual fields with the global semantic dictionary.
        foreach (var field in fields)
        {
            if (FieldSemantics.Properties.Contains(field))
                def.Properties.Add(field);
            if (FieldSemantics.Relationships.TryGetValue(field, out var rel))
                def.Relationships[field] = rel;
            if (FieldSemantics.TemporalFields.TryGetValue(field, out var temp))
                def.TemporalFields[field] = temp;
        }

        return def;
    }

    static InfoboxDefinition BuildFallback()
    {
        var def = new InfoboxDefinition("_fallback");
        foreach (var p in FieldSemantics.Properties)
            def.Properties.Add(p);
        foreach (var (k, v) in FieldSemantics.Relationships)
            def.Relationships[k] = v;
        foreach (var (k, v) in FieldSemantics.TemporalFields)
            def.TemporalFields[k] = v;
        return def;
    }
}
