// Migration 0020: Create chat.copilot_traces collection
//
// One row per POST /copilot/stream, written by CopilotTraceMiddleware (spec 046
// FR-7). Copilot conversations were never persisted, so there was nothing to
// analyse when tuning the agent; chat.sessions only covers /ask for signed-in
// users.
//
// The rows are behavioural METADATA only: tool names + timings + outcomes,
// counts, page slug, subject kind/pageId, continuity, token usage. They hold no
// message text, no tool arguments or results, no user id and no IP address
// (schema + privacy contract: CopilotTrace.cs in StarWarsData.Models).
//
// Retention: TTL on `expiresAt` with expireAfterSeconds 0 — each row carries
// its own expiry (createdAt + Settings.CopilotTraceRetentionDays, default 90),
// so changing the setting never needs an index rebuild.
//
// Idempotent: createCollection is skipped when the collection exists and
// createIndex is a no-op for an identical definition.

globalThis.__currentMigration = {
  id: "0020-create-copilot-traces-collection",
  description: "Create chat.copilot_traces (metadata-only Copilot traces) with TTL + analysis indexes",

  up(db) {
    const collectionName = "chat.copilot_traces";

    if (!db.getCollectionNames().includes(collectionName)) {
      db.createCollection(collectionName);
      print(`    Created collection ${collectionName}.`);
    } else {
      print(`    Collection ${collectionName} already exists.`);
    }

    const coll = db.getCollection(collectionName);

    // 1. Retention. MongoDB's TTL monitor deletes a row once expiresAt has passed.
    print("    Creating TTL index on expiresAt...");
    coll.createIndex(
      { expiresAt: 1 },
      { name: "expiresAt_ttl", expireAfterSeconds: 0 },
    );

    // 2. Time-window scans ("last 30 days"), optionally per page.
    print("    Creating index on (createdAt, page)...");
    coll.createIndex(
      { createdAt: -1, page: 1 },
      { name: "createdAt_-1_page_1" },
    );

    // 3. Reassemble a conversation / a multi-request turn.
    print("    Creating index on (conversationKey, turnIndex)...");
    coll.createIndex(
      { conversationKey: 1, turnIndex: 1 },
      { name: "conversationKey_1_turnIndex_1", sparse: true },
    );

    return { collection: collectionName, indexes: coll.getIndexes().map((i) => i.name) };
  },
};
