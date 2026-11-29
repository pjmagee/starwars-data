// Migration 0022: kg.nodes.enriched joins Active enrichments by status only (issue #69)
//
// Migration 0010 created the view with a second filter,
//   contentHashAtCreation === <node's current contentHash>,
// which hid every node enrichment whenever kg.nodes.contentHash moved (any KG rebuild after
// a wiki edit to the page, however unrelated to the evidence). Holocron now stamps
// contentHashAtCreation from raw.pages.contentHash as provenance only, and the staleness
// sweep decides Active vs Stale from the evidence itself (HolocronEvidenceCheck), so the
// view must trust status alone, the same as kg.edges.enriched already does.
//
// Idempotent: drops and recreates the view.

globalThis.__currentMigration = {
  id: "0022-kg-nodes-enriched-status-only",
  description: "Recreate kg.nodes.enriched without the contentHashAtCreation filter (issue #69)",

  up(db) {
    try {
      db.getCollection("kg.nodes.enriched").drop();
      print("    Dropped existing kg.nodes.enriched.");
    } catch (_) {
      // View didn't exist
    }

    db.createView("kg.nodes.enriched", "kg.nodes", [
      {
        $lookup: {
          from: "kg.enrichments",
          let: { nodePageId: "$_id" },
          pipeline: [
            {
              $match: {
                $expr: {
                  $and: [
                    { $eq: ["$pageId", "$$nodePageId"] },
                    { $eq: ["$status", "Active"] },
                  ],
                },
              },
            },
            { $sort: { createdAt: -1 } },
          ],
          as: "enrichments",
        },
      },
      {
        $addFields: {
          _enrichmentCount: { $size: "$enrichments" },
        },
      },
    ]);

    print("    Recreated kg.nodes.enriched (status-only join).");
    return { recreated: true };
  },
};
