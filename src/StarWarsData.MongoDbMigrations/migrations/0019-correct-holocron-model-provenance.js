// Migration 0019: Correct mislabelled Holocron model provenance (ADR-012, #42 Q6)
//
// Until #45 (merged 2026-11-28), Holocron and its verifier resolved the host's
// default (unkeyed) IChatClient, which was gpt-5.4-mini in every build since
// Holocron landed (30825c5ef9, 2026-04-26):
//   - ApiService: AsIChatClient("gpt-5.4-mini") literal
//   - Admin:      AsIChatClient(settings.OpenAiModel), default "gpt-5.4-mini",
//                 never overridden in appsettings / AppHost / compose
// But provenance was stamped from Settings.HolocronModel, which defaulted to
// "gpt-5.4" and was never wired to any client. So every stored
// modelId = "gpt-5.4" record was really produced by gpt-5.4-mini. There is no
// truth window: no build ever sent Holocron traffic to gpt-5.4.
//
// After #45, HolocronModel defaults to "gpt-5.4-mini" and the keyed "holocron"
// IChatClient calls exactly that model, so new rows are correct.
//
// Affected collections and the field that carries the model id:
//   kg.enrichments       modelId   (NodeEnrichment)
//   kg.edge_enrichments  modelId   (EdgeEnrichment)
//   kg.enrichment_jobs   modelId   (HolocronJob)
// kg.events, kg.holocron_audits and genai.holocron_* carry no model field.
//
// Each corrected row gets an audit marker:
//   modelIdCorrectedFrom: "gpt-5.4"
//   modelIdCorrectedAt:   <run time>
// The C# models declare both fields (nullable, BsonIgnoreIfNull) so the
// rows still deserialize; they have no BsonIgnoreExtraElements.
//
// Idempotent by construction: the filter matches only modelId = "gpt-5.4"
// rows without a marker, and the update moves them out of that filter, so a
// re-run matches 0 rows. The runner also records it in `migrations`.
//
// Caveat: this assumes HolocronModel was not overridden to "gpt-5.4" (now a
// real, wired model) in an environment before this migration applied there.
// No such override exists in the repo.

globalThis.__currentMigration = {
  id: "0019-correct-holocron-model-provenance",
  description: "Rewrite mislabelled Holocron provenance modelId gpt-5.4 -> gpt-5.4-mini with audit marker (ADR-012)",

  up(db) {
    const WRONG = "gpt-5.4";
    const ACTUAL = "gpt-5.4-mini";
    const COLLECTIONS = ["kg.enrichments", "kg.edge_enrichments", "kg.enrichment_jobs"];
    const now = new Date();
    const result = {};

    for (const name of COLLECTIONS) {
      const coll = db.getCollection(name);
      const r = coll.updateMany(
        { modelId: WRONG, modelIdCorrectedAt: { $exists: false } },
        { $set: { modelId: ACTUAL, modelIdCorrectedFrom: WRONG, modelIdCorrectedAt: now } }
      );
      const remaining = coll.countDocuments({ modelId: WRONG });
      print(`    ${name}: matched ${r.matchedCount}, modified ${r.modifiedCount}, remaining "${WRONG}" ${remaining}`);
      result[name] = { matched: r.matchedCount, modified: r.modifiedCount, remaining };
    }

    return result;
  },
};
