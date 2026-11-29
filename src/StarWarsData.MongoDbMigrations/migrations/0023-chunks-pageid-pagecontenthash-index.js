// Migration 0023: index search.chunks on (pageId, pageContentHash)
//
// The article-chunking job (issue #71) plans each run from ids and hashes only:
// it reads one row per chunked page with the raw.pages.contentHash the chunks
// were written from, through a $sort + $group/$first pipeline. With this index
// that pipeline is a DISTINCT_SCAN that never reads a chunk document (each
// carries a 6 KB embedding); without it, it scans the whole collection.
//
// ArticleChunkingService.EnsureIndexesAsync creates the same index, so a
// rebuilt collection keeps it.
//
// Idempotent: skipped when an index with this name already exists.

globalThis.__currentMigration = {
  id: "0023-chunks-pageid-pagecontenthash-index",
  description: "Index ix_pageId_pageContentHash on search.chunks for chunking-run planning (issue #71)",

  up(db) {
    const coll = db.getCollection("search.chunks");
    const name = "ix_pageId_pageContentHash";
    if (coll.getIndexes().find((i) => i.name === name)) {
      print(`    ${name} already exists on search.chunks — nothing to do.`);
      return { created: false, existed: true };
    }

    print(`    Creating ${name} on search.chunks (pageId, pageContentHash)...`);
    return { created: true, index: coll.createIndex({ pageId: 1, pageContentHash: 1 }, { name }) };
  },
};
