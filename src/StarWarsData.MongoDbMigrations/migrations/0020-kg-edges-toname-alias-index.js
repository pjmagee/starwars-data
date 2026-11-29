// Migration 0020: case/diacritic/punctuation-insensitive index on kg.edges.toName
//
// The agent's entity resolver (spec 046 FR-4, ADR-013) treats infobox link anchor
// text as an alias source: kg.edges.toName holds the text other pages used when
// linking to an entity, so "Rebel Alliance" resolves to "Alliance to Restore the
// Republic" and "Leia Organa" to "Leia Skywalker Organa Solo" — names the target
// page itself never carries (the page downloader skips wiki redirects).
//
// The lookup is an equality match on toName under a collation that ignores case,
// diacritics and punctuation. Without this index it is a ~90 ms scan of ~600K
// edges per resolved name; with it, an index seek.
//
// The collation MUST equal KnowledgeGraphQueryService.AnchorCollation
// ({ locale: "en", strength: 1, alternate: "shifted" }) or the planner will not
// use the index. InfoboxGraphService creates the same index in its authoritative
// kg.edges index set, so a Phase 5 rebuild keeps it; this migration covers
// databases that are not rebuilt.
//
// Idempotent: createIndex is a no-op when an index with the same name, keys and
// options already exists.

globalThis.__currentMigration = {
  id: "0020-kg-edges-toname-alias-index",
  description: "Collated index ix_toName_ci on kg.edges.toName for anchor-text alias resolution (spec 046 FR-4)",

  up(db) {
    const coll = db.getCollection("kg.edges");
    const name = "ix_toName_ci";
    const existing = coll.getIndexes().find((i) => i.name === name);
    if (existing) {
      print(`    ${name} already exists on kg.edges — nothing to do.`);
      return { created: false, existed: true };
    }

    print(`    Creating ${name} on kg.edges (toName, collation en/strength 1/shifted)...`);
    const created = coll.createIndex(
      { toName: 1 },
      { name, collation: { locale: "en", strength: 1, alternate: "shifted" } }
    );
    return { created: true, index: created };
  },
};
