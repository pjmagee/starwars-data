// Migration 0024: index search.chunks on createdAt (descending)
//
// The Admin dashboard's chunking-staleness warning (issue #71 follow-up) reads
// the newest chunk's createdAt on every check. With this index that is a
// one-key covered IXSCAN; without it, a sort over ~800k chunk documents (each
// carrying a 6 KB embedding). The same index backs the site-activity
// "recently chunked" feed.
//
// ArticleChunkingService.EnsureIndexesAsync has created ix_createdAt since
// Design-037, but only when someone runs "4b. Ensure Chunk Indexes", so a
// database where that never ran lacks it. This migration makes it certain.
//
// Idempotent: skipped when an index named ix_createdAt, or any index with the
// same key pattern, already exists (createIndex would fail on a name clash).

globalThis.__currentMigration = {
  id: "0024-chunks-createdat-index",
  description: "Index ix_createdAt on search.chunks for the Admin chunking-staleness warning",

  up(db) {
    const coll = db.getCollection("search.chunks");
    const name = "ix_createdAt";
    const existing = coll
      .getIndexes()
      .find((i) => i.name === name || (Object.keys(i.key).length === 1 && i.key.createdAt === -1));
    if (existing) {
      print(`    ${existing.name} already covers { createdAt: -1 } on search.chunks — nothing to do.`);
      return { created: false, existed: true, name: existing.name };
    }

    print(`    Creating ${name} on search.chunks (createdAt desc)...`);
    return { created: true, index: coll.createIndex({ createdAt: -1 }, { name }) };
  },
};
