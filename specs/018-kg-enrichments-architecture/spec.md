# Design-018: Knowledge Graph Enrichments Architecture

**Status:** Implemented (2026-04-26 → 2026-04-28). Architecture shipped on `main`: `kg.enrichments`/`kg.edge_enrichments`/`kg.events` collections + `kg.nodes.enriched`/`kg.edges.enriched` views (migrations 0009/0010), HolocronAgent + async pipeline, Stage E1 provenance UI (`f5231616d7`, `cf0916183b`, `013574df09`). The full per-consumer Stage E2–E9 migration (galaxy map, timeline, all toolkits) remains partial — see "Migration sequencing". Cross-page context gathering subsequently superseded by the tool-using agent (Design-025).
**Date:** 2026-04-26
**Author:** Patrick Magee + Claude
**Related:** [Design-035 KG Per-Type Node Builders](../035-kg-per-type-builders/spec.md), [Design-013 KG Property/Edge Duality](../013-kg-property-edge-duality/spec.md), [ADR-003 KG Query Architecture](../../eng/adr/003-kg-query-architecture.md), [ADR-005 MongoDB Migration Strategy](../../eng/adr/005-mongodb-migration-strategy.md)

## Problem

Phase 1 of the KG ETL ([InfoboxGraphService](../../src/StarWarsData.Services/KnowledgeGraph/InfoboxGraphService.cs)) is a **delete-and-reinsert** rebuild. Every daily Hangfire run does:

```csharp
await _nodes.DeleteManyAsync(FilterDefinition<GraphNode>.Empty, ct);
await _nodes.InsertManyAsync(nodes, ...);
await _edges.DeleteManyAsync(FilterDefinition<RelationshipEdge>.Empty, ct);
await _edges.InsertManyAsync(filteredEdges, ...);
```

This is intentional and correct for Phase 1: the wiki content drifts, infobox templates evolve, and re-extraction is cheap. The unique constraint on edges (`fromId, toId, label`) plus the per-type builder dispatch keeps the rebuild idempotent.

Phase 2 — agentic enhancement of the KG by an LLM "Holocron" agent — breaks this assumption. Agent-enhanced data lives nowhere stable. If the agent enriches a Character node with a refined birth year, fills in a missing relationship from an article chunk, or writes an evidence-backed description, the next Phase 1 run silently destroys all of it. Re-running the agent on every Phase 1 cycle is impractical: the work is **expensive** (LLM calls), **slow** (rate-limited), and **non-deterministic** (different runs produce slightly different outputs).

We need a separation: Phase 1 owns the canonical infobox-derived view of the KG; Phase 2 owns an additive layer that survives Phase 1 reruns and carries provenance.

## Goals

1. **Phase 1 stays delete-and-reinsert.** No upsert complexity, no merge logic, no special-casing for agent data. The owner contract is unchanged.
2. **Agent work is durable.** Holocron's enrichments survive every Phase 1 rerun. They are never silently overwritten or lost.
3. **Provenance is first-class.** Every enriched property, edge, or facet carries `source` and `evidence`. The AI can distinguish what it's seeing came from the wiki vs from past agent work, and the frontend can surface citations.
4. **Read paths see the merged picture.** Existing consumers swap a single collection name and get the enriched view; their query patterns don't change otherwise.
5. **Stale enrichments are detectable.** When the text an enrichment's evidence quotes changes on the wiki, the enrichment gets flagged for re-evaluation, not silently invalidated. An edit elsewhere on the page doesn't count (amended 2026-11-29, [#69](https://github.com/pjmagee/starwars-data/issues/69)).
6. **No race conditions between writers.** Phase 1 (`InfoboxGraphService`), Phase 6 (`RelationshipGraphBuilderService`), and Phase 2 (Holocron) operate on disjoint collections — they cannot clobber each other.

## v1 policy: what Holocron will and won't do

The wiki infobox extraction is the **canonical truth foundation**. Holocron polishes around the edges — it adds, it never contradicts. The policy below resolves what would otherwise be open questions about precedence, conflict, and review.

### Permitted (v1)

- **Add** a property when the infobox doesn't have one. Pre-flight: `kg.nodes[pageId].properties[fieldPath]` must be missing or empty.
- **Add** an edge when **no edge already connects the two nodes** — regardless of label or direction. Pre-flight checks an unordered node-pair key (`min(a,b)-max(a,b)`) against both `kg.edges` and Active `kg.edge_enrichments`. The original v1 only checked the `(fromId, toId, label)` tuple, but that allowed the agent to add `member_of` next to an existing `affiliated_with` between the same pair (Obi-Wan → Galactic Republic, observed 2026-04-26 dev test) — semantically duplicate, visually two parallel lines in the graph viewer, double-counted in aggregations. The unordered-pair rule prevents that. **Add is the last resort** — when the relationship genuinely doesn't exist yet. For relationships that DO exist but are under-specified, use `Annotate` (richer context) or `FillGap` (temporal bounds).
- **Annotate** an edge that exists with the right canonical label, attaching `role` (e.g. "Jedi General"), `qualifier` (e.g. "during the Clone Wars"), and/or `description` (longer narrative). The annotation is stored on `kg.edge_enrichments` with `operation: "Annotate"` and surfaced alongside the base edge by the merged read view — **zero parallel lines** in the graph viewer, richer context on hover/expand. This is the **primary operation for edges that already exist** — Phase 1 extracts the relationship but rarely the narrative context around it. Pre-flight: edge `(fromId, toId, label)` MUST exist in `kg.edges`, and at least one of `role`/`qualifier`/`description` must be non-empty.
- **Edge labels must come from the canonical registry**. The user prompt includes a top-K-by-usage list of labels scoped to the target's type (drawn from `kg.labels`), and the system prompt instructs the agent to pick from that list. Pre-flight rejects any label not in `InfoboxDefinitionRegistry.AllLabelDefinitions()` — the curated `FieldSemantics` vocabulary. This prevents synonym sprawl (e.g. `employs` vs `hires` vs `employer_of`) and ensures Phase 2 enrichments stay consistent with Phase 1 extractions. Holocron does not introduce new label vocabulary — that remains the wiki's job (via `FieldSemantics` → Phase 1).

### Edge-operation priority order

When the agent considers proposing an edge enrichment, it should prefer the highest-precision operation that fits:

1. **`Annotate`** — existing edge with under-specified context. Most common case; the wiki captured the relationship but not the narrative around it.
2. **`FillGap`** — existing edge with null `fromYear`/`toYear`. Cleaner temporal data is high-value, low-risk.
3. **`Add`** — last resort. Only when no edge between the pair exists at all and the article text clearly establishes a missing relationship.

The system prompt encodes this hierarchy explicitly so the agent doesn't reach for `Add` (the riskiest operation) when `Annotate` would do.
- **Augment** a list-valued property with new items, deduped against the existing list. Pre-flight: each proposed item must not already appear in `kg.nodes[pageId].properties[fieldPath]` (case-insensitive).
- **FillGap** a null sub-property on an existing entity — the canonical example is filling `kg.edges[(from, to, label)].fromYear` when it's `null`. Pre-flight: the targeted sub-property must currently be `null` in the base collection.

### Forbidden (v1)

- **No Refine.** Holocron never proposes a value when one already exists. The enum doesn't even include the operation. If a future version needs corrections-with-review, it lands as a separate decision and a re-introduced enum value, not a quiet escalation of v1 semantics.
- **No type / name / pageId / wikiUrl mutations.** Those are Phase 1's identity layer.
- **No removal.** Holocron never marks an existing infobox value as "wrong" or hides it. Disagreement gets logged in `kg.events` for human review but does not affect the read view.

### Why this works

If the infobox is wrong, the fix lands via a Wookieepedia edit — that's the source of truth, and it flows back through Phase 1 the next day. Holocron doesn't try to be a second opinion against the wiki; it tries to be the missing context the wiki didn't have room for. Every read consumer can therefore treat infobox values as authoritative and Holocron values as additive context, with no precedence resolution at the merge layer.

### Implications

- The "Temporal precedence" risk in the Risks section disappears — there's no precedence question because conflict is impossible by construction.
- The merged view's `source` flag is binary: a property is either `infobox` (came from `kg.nodes`) or `holocron` (came from a v1-permitted operation). No third category for "agent-corrected".
- Pre-flight checks in `EnhanceNodeAsync` (Stage C) are the load-bearing safety net. The agent prompt teaches the policy, but C# code enforces it before any insert into `kg.enrichments` / `kg.edge_enrichments`.

## Non-goals

- **Full event sourcing.** Nodes are not projections of events; they remain documents. We add an append-only audit log (`kg.events`) for transparency, not for replay.
- **Per-property version history.** Enrichments supersede each other (`status: superseded`); we do not keep a full diff history beyond the event log.
- **Modifying canonical fields.** Holocron does not change `pageId`, `name`, `type`, or `wikiUrl`. Those remain Phase 1's domain.
- **Synchronous read-time LLM calls.** Enrichments are pre-computed and stored. The read path is pure Mongo.
- **Refine operations.** See "v1 policy — forbidden" above. Treated as a separate future decision, not a quiet v2 expansion.

## Architecture overview

```
┌───────────────────────┐              ┌───────────────────────┐
│ InfoboxGraphService   │ writes       │ RelationshipGraph-    │
│   (Phase 1, daily)    ├─────┐        │ BuilderService        │
└───────────────────────┘     │        │   (Phase 6, every 5m) │
                              ▼        └─────┬─────────────────┘
                  ┌───────────────────┐      │ writes
                  │ kg.nodes          │◄─────┘ (edges only)
                  │ kg.edges          │
                  │ kg.labels         │
                  └─────────┬─────────┘
                            │ $lookup (left join)
                            ▼
                  ┌───────────────────┐         ┌──────────────────────┐
                  │ kg.nodes.enriched │◄────────┤ HolocronAgent        │
                  │ kg.edges.enriched │         │   (Phase 2,          │
                  │   (read-only      │         │    background)       │
                  │    Mongo views)   │         └─────┬────────────────┘
                  └─────────┬─────────┘               │ writes
                            │                         ▼
                            │              ┌──────────────────────┐
                            │              │ kg.enrichments       │
                            │              │ kg.edge_enrichments  │
                            │              │ kg.events            │
                            │              └──────────────────────┘
                            ▼
            ┌───────────────────────────────┐
            │ All read consumers            │
            │   (12+ services — see below)  │
            └───────────────────────────────┘
```

The architecture is a **strict separation of writers**:

| Collection | Writer | Pattern | Read consumers |
| --- | --- | --- | --- |
| `kg.nodes`, `kg.edges`, `kg.labels` | `InfoboxGraphService` (Phase 1) | delete-and-reinsert daily | the merged view |
| `kg.edges` (LLM-derived subset) | `RelationshipGraphBuilderService` (Phase 6) | upsert by `sourcePageId` | the merged view |
| `kg.enrichments`, `kg.edge_enrichments` | `HolocronAgent` (Phase 2) | append-only with status transitions | the merged view |
| `kg.events` | `HolocronAgent` (Phase 2) | append-only, immutable | frontend changelog page |
| `kg.nodes.enriched`, `kg.edges.enriched` | — (Mongo views) | computed at read time | every consumer service |

No two writers share a collection. The only contention point — Phase 1's delete-and-reinsert of `kg.edges` overlapping with Phase 6's upserts — is a pre-existing concern with `sourcePageId`-keyed conditional logic and remains unchanged by this design.

## Data model

### `kg.enrichments`

One document per `(pageId, fieldPath)` enhancement.

```js
{
  _id: ObjectId,
  pageId: 12345,                          // links back to kg.nodes._id
  fieldPath: "properties.affiliations",   // dotted path inside kg.nodes
  operation: "Add" | "Augment" | "FillGap",
  // - "Add"     : field didn't exist in infobox; agent created it
  // - "Augment" : field exists as a list; agent appended new items (deduped against existing values)
  // - "FillGap" : field exists but a sub-property is null (e.g. an existing temporal facet
  //               with year=null); agent fills only the null sub-property
  // Refine (changing an existing non-null value) is forbidden in v1 — see "v1 policy" below
  value: <any>,                           // the enrichment payload
  claim: "Anakin Skywalker's birthplace was Tatooine, in the village of Mos Espa.",
  evidence: [
    {
      sourcePageId: 67890,                // citation: another KG page
      chunkId: "chunk_67890_42",          // optional: ArticleChunks reference
      excerpt: "Anakin Skywalker was born on the desert planet of Tatooine...",
      relevanceScore: 0.93
    }
  ],
  llmReasoning: "Three sources agree on Tatooine; ...",
  contentHashAtCreation: "sha256:...",    // raw.pages.contentHash when proposed; provenance only (#69)
  staleReason: "evidence_changed" | null, // why it is stale (#69)
  statusChangedAt: ISODate | null,        // last stale/reactivated transition
  status: "active" | "superseded" | "stale" | "rejected",
  supersededBy: ObjectId | null,          // points to the newer enrichment
  createdAt: ISODate,
  appliedAt: ISODate,                     // when this became visible in the merged view
  agentVersion: "holocron-v1.0.0",
  modelId: "gpt-5.4-mini",
}
```

Indexes: `(pageId, fieldPath, status)`, `status`, `createdAt`.

**Status lifecycle:**

- `active` — visible in `kg.nodes.enriched`. Newest active enrichment for a `(pageId, fieldPath)` wins.
- `superseded` — replaced by a newer enrichment. Hidden from the view but retained in `kg.enrichments` for the audit trail.
- `stale` — the evidence no longer holds, or the target node was deleted (see "Staleness handling"; `staleReason` says which). Hidden from the view.
- `rejected` — agent or human flagged the enrichment as wrong. Hidden permanently.

### `kg.edge_enrichments`

Same shape as `kg.enrichments` but keyed by edge identity.

```js
{
  _id: ObjectId,
  fromId: 12345,
  toId: 67890,
  label: "apprentice_of",
  operation: "Add" | "FillGap",
  // - "Add"     : agent proposes a NEW edge that doesn't exist in kg.edges
  //              and isn't already an Active enrichment in kg.edge_enrichments
  // - "FillGap" : edge exists in kg.edges but fromYear / toYear is null;
  //              agent fills only the null sub-property
  value: { fromYear?, toYear?, weight?, meta?, ... },
  claim: "...",
  evidence: [...],
  llmReasoning: "...",
  contentHashAtCreation: "sha256:...",
  status: "active" | "superseded" | "stale" | "rejected",
  ...
}
```

Edge enrichments do not violate `kg.edges`' unique constraint because they live in a separate collection. The merged view (`kg.edges.enriched`) handles the join and applies precedence rules.

### `kg.events`

Append-only audit log. One event per state transition (creation, supersession, staleness, rejection).

```js
{
  _id: ObjectId,
  eventType: "EnrichmentCreated" | "EnrichmentSuperseded" | "EnrichmentMarkedStale" | "EnrichmentRejected" | "EdgeEnrichmentCreated" | ...,
  enrichmentId: ObjectId,                 // the kg.enrichments doc this event refers to
  pageId: 12345,                          // for fast filtering
  fieldPath: "properties.affiliations",
  summary: "Holocron added affiliation 'Old Republic' to Yoda based on 3 sources.",
  triggeredBy: "scheduled" | "manual" | "phase1-staleness",
  occurredAt: ISODate,
  agentVersion: "holocron-v1.0.0",
}
```

Indexes: `pageId`, `occurredAt`, `eventType`. This is the collection the frontend changelog page reads from.

## Read path: `kg.nodes.enriched` view

A Mongo view that left-joins `kg.nodes` with active enrichments and merges them into a single document with provenance flags.

```js
db.createView("kg.nodes.enriched", "kg.nodes", [
  {
    $lookup: {
      from: "kg.enrichments",
      let: { pid: "$_id", hash: "$contentHash" },
      pipeline: [
        { $match: {
            $expr: {
              $and: [
                { $eq: ["$pageId", "$$pid"] },
                { $eq: ["$status", "active"] }
                // 0010 also matched contentHashAtCreation to the node's hash;
                // migration 0022 dropped that (#69): status is the only gate.
              ]
            }
        }},
        { $sort: { createdAt: -1 }}
      ],
      as: "enrichments"
    }
  },
  // For each enrichment, fold the value into the appropriate fieldPath with a
  // provenance marker. Properties that come from the infobox carry source: "infobox";
  // overlaid enrichments carry source: "holocron" with their evidence and event id.
  { $addFields: { _enrichmentApplied: { $size: "$enrichments" }}}
])
```

The exact `$set` / `$mergeObjects` logic to apply each enrichment by `fieldPath` is moderately complex and best built incrementally as a Mongo migration script (`0009-create-kg-enriched-view.js`).

The shape returned to consumers is the existing `GraphNode` plus:

- Each enriched property reads `{ value: ..., source: "infobox" | "holocron", evidenceIds?: [...], enrichmentId?: ObjectId }`.
- New properties added by Holocron have `source: "holocron"` and don't appear in `kg.nodes.properties` at all.
- The `enrichments` array (active list) is exposed for consumers that want to inspect provenance directly (the AI toolkits, the frontend changelog).

`kg.edges.enriched` is the equivalent view over `kg.edges` ⨝ `kg.edge_enrichments`. It composes with the existing `kg.edges.bidir` view (the bidir view is the bottom layer; enrichment is the top layer).

## Write path: Holocron only writes enrichments

`HolocronAgent` (the Phase 2 background service) is the **sole writer** to `kg.enrichments`, `kg.edge_enrichments`, and `kg.events`. Its workflow:

1. **Pick a node to enhance.** Strategies: round-robin over `kg.nodes`, prioritise nodes with low property count, prioritise high-traffic nodes, react to a stale-enrichment queue.
2. **Gather context.** Read the target node, its 1–2 hop neighbours via `kg.edges.enriched`, and relevant `articleChunks` from the source page (and from cited cross-references).
3. **Propose enhancements.** Single LLM call with toolkit access. The agent emits structured proposals: `{operation, fieldPath, value, claim, evidence}`.
4. **Validate.** Each proposal must cite at least one `evidence[].sourcePageId` or `evidence[].chunkId` that exists. Proposals failing validation are dropped (not written).
5. **Supersede prior enrichments.** If a previous active enrichment exists for the same `(pageId, fieldPath)`, mark it `superseded` and write `EnrichmentSuperseded` to `kg.events`.
6. **Insert new enrichment.** Write `kg.enrichments` document with `status: "active"` and `contentHashAtCreation` set to the current node's hash.
7. **Log.** Write `EnrichmentCreated` to `kg.events`.

`HolocronAgent` **never writes to `kg.nodes` or `kg.edges`**. The merged view does the work at read time.

## Phase 1 contract

To preserve the strict-separation guarantee, `InfoboxGraphService` must:

1. **Never reference `kg.enrichments`, `kg.edge_enrichments`, or `kg.events`** — neither read nor write.
2. **Continue to use delete-and-reinsert.** No upsert logic, no merge.
3. **Set `contentHash` on every node** (already done via [GraphNode.ContentHash](../../src/StarWarsData.Models/KnowledgeGraph/GraphNode.cs)). This is the staleness detector's anchor.
4. **Emit `Phase1RebuildCompleted` to a queue/event** so a separate Holocron staleness pass can run after Phase 1 (see "Staleness handling" below).

## Staleness handling

> **Amended 2026-11-29 ([#69](https://github.com/pjmagee/starwars-data/issues/69)).** The original rule compared `contentHashAtCreation` with the node's current `contentHash`, and with both endpoints' hashes for edges. A SHA-256 over the whole article plus infobox changes on every edit, so any edit to a busy hub page (Galactic Empire, Human, Outer Rim…) invalidated every edge touching it, whatever its evidence said. With the KG rebuild off for months on prod, one sweep on 2026-11-29 flagged 2,996 enrichments: 91% of edge enrichments. Stamping from `kg.nodes`, which lags `raw.pages` between rebuilds, also built a mismatch in at creation.

**Rule.** An enrichment is stale only when its **evidence** no longer holds ([`HolocronEvidenceCheck`](../../src/StarWarsData.Services/AI/Agents/Holocron/HolocronEvidenceCheck.cs)). Each evidence item is checked against the current state of the page it quotes, cheapest test first:

1. **Chunk unchanged.** The cited chunk still exists with the `chunkContentHash` recorded on the evidence at creation: the item **holds**. Only new evidence carries this hash.
2. **Page gone.** The source page (`sourcePageId`, else the cited chunk's page) is gone from `raw.pages`: **source deleted**.
3. **Page not edited.** `raw.pages.lastModified <= createdAt`: the item **holds**. This keeps evidence that was cited against a sibling chunk, or lightly paraphrased at creation, from being flagged when nothing on the wiki changed.
4. **Excerpt match.** Otherwise the excerpt must still be on the current page (article markdown plus `Label: values` infobox lines). The match is tolerant:
   - Markdown links, HTML, `[1]` citations, punctuation, case and diacritics are normalised away.
   - Text around `…` is matched fragment by fragment, and a word cut by the ellipsis is ignored.
   - At least 80% of the excerpt's words must be covered by word 3-grams found on the page, so a typo fix inside a sentence isn't a change.
   - Found: **holds**. Not found: **changed**.

How item verdicts combine:

- **Any** evidence item holds: the enrichment holds.
- Otherwise, any item changed or source deleted: it goes stale (`staleReason`: `evidence_changed` / `evidence_source_deleted`).
- Unverifiable evidence (no page reference, empty excerpt) never flips status.
- **Orphaning is unchanged.** A node enrichment whose page, or an edge enrichment with an endpoint, is gone from `kg.nodes` goes stale with `page_deleted` / `endpoint_deleted` and an `EnrichmentOrphaned` event.

**Why the page, not the cited chunk, is the reference text.**

- The wiki sync deletes every chunk of a changed page (`PageDownloader.InvalidateDownstreamAsync`), and re-chunking mints new chunk ids, so a missing chunk says nothing about the evidence.
- `raw.pages` is current right after the 03:00 sync, whether or not the 05:00 chunking job has caught up. On prod, chunking had produced nothing since 2026-10-28.
- Many excerpts also quote a different chunk of the same page than the one cited.

**`contentHashAtCreation`.**

- Stamped from `raw.pages.contentHash` (`fromHash|toHash` on edges), falling back to `kg.nodes.contentHash` when the raw page has none.
- Kept as provenance only, and out of the decision: a full-page hash can't tell an edit to the quoted sentence from an edit anywhere else.
- The read paths no longer compare it either. Migration 0022 recreated `kg.nodes.enriched` without the hash filter, and `KnowledgeGraphQueryService` dropped its C# copy. Status is the only gate.

**When it runs.**

- The sweep ([`HolocronStalenessService.RunSweepAsync`](../../src/StarWarsData.Services/AI/Agents/Holocron/HolocronStalenessService.cs)) runs at the start of the 06:00 Holocron pass.
- Every transition writes `staleReason` + `statusChangedAt` on the enrichment, and a `kg.events` entry with a machine-readable `reason`. The Holocron Log shows the reason as a chip.

**Re-evaluation of Stale enrichments.**

- `POST /api/admin/holocron/staleness/reevaluate` on the Admin service is dry-run by default; pass `?dryRun=false` to apply. It re-checks every Stale enrichment with the same rule.
- Enrichments that hold go back to Active with an `EnrichmentReactivated` event (`reason: evidence_holds`, `triggeredBy: staleness-reevaluation`).
- It never reactivates an orphan, a row with `supersededBy`, or a row that a newer, non-Rejected enrichment for the same target replaced. The target is `(pageId, fieldPath)` for nodes and `(fromId, toId, label, operation)` for edges. No code path writes `supersededBy` today, so "replaced" is read from the rows.
- It is idempotent. `POST …/staleness/sweep` runs the sweep on demand, also dry-run by default.

On 2026-11-29 a read-only dry run against prod would reactivate 181 of the 194 Stale node enrichments and 2,687 of the 2,813 Stale edge enrichments. The rest stay Stale: 101 evidence changed, 22 replaced by newer, 11 orphaned, 5 unverifiable.

Stale enrichments stay out of the merged view. A later Holocron pass over the node can reassert the claim (a new Active enrichment), update it, or drop it. Enrichments are never lost, only invalidated and re-evaluated.

## Per-consumer migration plan

12 services read `kg.nodes` and/or `kg.edges` today (see [the consumer matrix](../#kg-consumers) below). Migration is one PR per consumer, in this order:

| Order | Consumer | Risk | What changes |
| --- | --- | --- | --- |
| 1 | [GraphRAGToolkit](../../src/StarWarsData.Services/AI/Toolkits/GraphRAGToolkit.cs) | Low | Swap `Collections.KgNodes` → `Collections.KgNodesEnriched`. Update prompt to teach the agent about the `source` field. |
| 2 | [KGAnalyticsToolkit](../../src/StarWarsData.Services/AI/Toolkits/KGAnalyticsToolkit.cs) | Medium | Same swap; **but** decide policy: do enrichments count in aggregations? Default yes; document. |
| 3 | [RelationshipAnalystToolkit](../../src/StarWarsData.Services/AI/Toolkits/RelationshipAnalystToolkit.cs) | Medium | Swap to `kg.edges.enriched`; same prompt update. |
| 4 | [KnowledgeGraphQueryService](../../src/StarWarsData.Services/KnowledgeGraph/KnowledgeGraphQueryService.cs) | Medium | Swap both. This is the central read API; once it migrates, anything routed through it inherits enrichments. |
| 5 | [TimelineService](../../src/StarWarsData.Services/Timeline/TimelineService.cs) + [KgTimelineBuilderService](../../src/StarWarsData.Services/Timeline/KgTimelineBuilderService.cs) | Medium | Temporal facets are sensitive — apply precedence policy (infobox wins on specific values; Holocron only fills gaps). |
| 6 | [PageDiscoveryExecutor](../../src/StarWarsData.Services/CharacterTimelines/Workflows/PageDiscoveryExecutor.cs) + [CharacterTimelineService](../../src/StarWarsData.Services/CharacterTimelines/CharacterTimelineService.cs) | Low | Read-only graph walk; benefits from enrichments. |
| 7 | [GalaxyMapETLService](../../src/StarWarsData.Services/GalaxyMap/GalaxyMapETLService.cs) | Medium | Pre-compute consumes enriched data; output `galaxy.years` becomes stale on every enrichment change. Accept daily-lag pattern initially. |
| 8 | [MapService](../../src/StarWarsData.Services/GalaxyMap/MapService.cs) | Low–medium | Frontend galaxy map. User-visible changes — coordinate UI flag for "show agent-enhanced data". |
| 9 | [ChartToolKit](../../src/StarWarsData.Services/AI/Toolkits/ChartToolKit.cs) | Low | Reads via the analytics path; inherits #2's choice. |

[InfoboxGraphService](../../src/StarWarsData.Services/KnowledgeGraph/InfoboxGraphService.cs) and [RelationshipGraphBuilderService](../../src/StarWarsData.Services/KnowledgeGraph/RelationshipGraphBuilderService.cs) **never migrate** — they own the base collections.

Each migration PR is small (a `Collections.X` constant swap plus prompt/policy adjustments). Read-only consumers can be tested in isolation against a seeded enriched fixture.

## Risks and complexities

### High severity

**1. Edge enrichment + 3-writer overlap.** `kg.edges` already has two writers: `InfoboxGraphService` (delete-and-reinsert) and `RelationshipGraphBuilderService` (upsert by `sourcePageId`). Adding Holocron to `kg.edge_enrichments` makes a third concern. The strict separation in this design (Holocron writes a *different collection*, the enriched view joins) sidesteps the race entirely. **No edge writer ever touches another writer's collection.**

**2. ETL invalidation cascade.** `galaxy.years` is a pre-computed snapshot derived from KG state. When Holocron writes an enrichment, that snapshot becomes stale. Three options, all imperfect:

- *Trigger ETL on every enrichment write.* Chatty; expensive; ETL takes ~minutes.
- *Mark stale + lazy rebuild on read.* Adds read-path complexity.
- *Daily Hangfire rebuild picks up enrichments.* Current pattern; UI lags ~24h behind agent work.

**Decision: accept the daily-lag pattern initially.** Promote to event-triggered rebuild only if users complain. The Holocron's per-day write volume will be moderate; UI freshness within 24h is acceptable for a continuity-database tool.

**3. Provenance leak into AI prompts.** If `GraphRAGToolkit` returns enriched properties without a `source` flag, the AI cites Holocron's own past output as evidence — circular reasoning, no new information. The merged view's shape **must** tag every property `{value, source, evidenceIds?, enrichmentId?}` from day one. Existing toolkit prompts must teach the agent: **infobox is canonical; Holocron enrichments are inference subject to verification**. Adding this later is a breaking prompt change.

### Medium severity

**4. Temporal precedence — resolved by v1 policy below.** Originally framed as a precedence question ("infobox 22 BBY vs Holocron 22 BBY (3:14 ABY) — which wins?"). The v1 policy resolves it categorically: Holocron never proposes a value when one exists, so the conflict cannot occur. See the v1 policy section below.

**5. Index alignment on the enriched view.** Mongo views can use base-collection indexes only when the `$lookup` doesn't disturb the leading-key prefix. `KGAnalyticsToolkit`'s aggregations rely heavily on `ix_temporal_semantic_year`. Need `explain()` after the view is in place. The same risk was present for `kg.edges.bidir` and worked out — strong precedent.

**6. Test fixture pollution.** [ApiFixture](../../src/StarWarsData.Tests/Infrastructure/ApiFixture.cs) seeds `kg.nodes` directly. Tests against the enriched view need fixtures that:

- Seed pure-`kg.nodes` documents (no enrichments) → must round-trip cleanly through the view (left-join semantics).
- Seed `kg.nodes` + matching `kg.enrichments` → exercises the merge logic.
- Seed `kg.enrichments` with Stale rows → exercises stale exclusion (status is the only gate since #69).

Add a dedicated `EnrichmentFixture` for the third case.

**7. Schema validators don't apply to views.** `kg.nodes` has a `$jsonSchema` validator (ADR-005). The enriched view doesn't, and Mongo can't add one. Consumers that assume strict shape need to tolerate the additional `enrichments` and `_enrichmentApplied` fields. Currently no consumer enforces shape strictly, so this is a watching brief, not a blocker.

**8. Cache invalidation.** `MapService` results are cached in places. Enrichments arriving need cache busting. The merged view document carries an `_enrichmentApplied` count; cache key can incorporate it, or we add a per-node `version: number` field that increments on every enrichment write.

### Lower severity

**9. Orphaned enrichments.** Wookieepedia deletes a page → Phase 1 omits it → enrichments point at a non-existent `pageId`. The staleness sweep handles this (`reason: "page_deleted"`, status → `stale`). Periodically purge `stale` enrichments older than N days; keep the `kg.events` log forever.

**10. Single-writer assumption is gone.** Today, `InfoboxGraphService` is the sole node writer. Adding Holocron means race conditions are *theoretically* possible — Phase 1's `DeleteMany` racing with Holocron's enrichment write. The separate-collection design avoids this entirely (different collections, no shared keys), which is one of the strongest arguments for the architecture as drawn.

## Open questions

These are pending decisions that block detailed implementation but not the high-level shape.

1. **View materialisation strategy.** Pure Mongo view (`createView`) or materialised collection refreshed via `$merge`? Pure view is simpler; materialised is faster reads but needs a refresh trigger. Default to pure view; promote to materialised only if `KGAnalyticsToolkit`'s aggregations get slow.
2. **Holocron cadence.** Hourly? Daily? Burst-when-Phase-1-completes? Likely daily after Phase 1 completes, with an event trigger; details land in the Holocron-specific design doc.
3. **Frontend changelog UX.** Paginated table? Per-node detail panels? Cite-able permalinks? Belongs in a separate frontend design doc.
4. **Agent isolation model.** Is `HolocronAgent` an `AIAgent` registered like `AskAIAgent`, or is it a `BackgroundService` that constructs its own `IChatClient` per pass? Likely the latter — its lifetime model is different from the streaming chat agent. Belongs in Stage A's agents-folder refactor.
5. **Retention policy on `kg.events`.** Forever? 6 months? Cap collection size? Audit trail value vs storage cost. Default forever; revisit if the collection grows unmanageable.

## Not in scope

- Implementation of the Holocron agent itself (separate design doc, Stage B–C of the rollout).
- Frontend changelog page (separate design doc, Stage D).
- Edge enrichment for the LLM-batch `RelationshipGraphBuilderService` — Phase 6's edges are already provenance-tagged via `sourcePageId` and don't need a second enrichment layer.
- User-facing approval workflow for corrections. v1 forbids Refine entirely (see "v1 policy"); a review UI for proposed corrections only matters if and when Refine is reintroduced.
- Automated rollback. If Holocron writes a bad batch of enrichments, manual `kg.enrichments.updateMany({status: "rejected"})` is the answer for now. A "rollback agentVersion X" workflow can come later.

## Migration sequencing

This design lands in stages, each on its own branch:

1. **Stage A** ✅ shipped — structural refactor of existing agents into `Services/AI/Agents/`. Commit `5aea4644f5..e9a0637bc3` on `main`.
2. **Stage B** ✅ shipped on branch `feature/holocron-skeleton` — collections + views + validators + skeleton class.
3. **v1 policy lockdown** ✅ shipped on same branch — Refine forbidden, FillGap added.
4. **Stage C** ✅ shipped on same branch — LLM pipeline, Hangfire schedule, manual admin endpoints, per-node Enhance button on Graph Explorer.
5. **Stage D** ✅ shipped on same branch — Holocron Log page at `/holocron`, paginated, public read, expandable evidence.
6. **Cross-page context gathering** 🔴 **REQUIRED — CURRENT GAP** — see "Cross-page context" section below. The agent currently only reads the target page's own chunks; it must also read content from linking pages and vector-similar passages.
7. **Stages E1–E9** (per-consumer migration PRs) ⏳ in progress —
   - **Stage E1** ⏳ in progress — `KnowledgeGraphQueryService` swaps to `kg.nodes.enriched` + `kg.edges.enriched`, and the `/knowledge-graph` page renders Phase 1 vs Phase 2 with distinct chip/row styling. UI provenance pattern documented in [Design-019](../019-kg-enrichment-ui-provenance/spec.md) and reused by E2–E9.
   - **Stage E2** (Graph Explorer d3 viewer) — deferred until after E1 lands, same provenance pattern but applied to edge stroke colour + hover tooltips for `role`/`qualifier`/`description`.
   - **Stages E3–E9** — Galaxy Map, Timeline, GraphRAG/KGAnalytics/RelationshipAnalyst toolkits, ChartToolKit. Apply the visual contract from Design-019 once E1 has validated it.

   Edge enrichments view (`kg.edges.enriched`) currently has zero C# consumers; the first reader lands as part of Stage E1.

Branch `feature/holocron-skeleton` carries Stages B+v1+C+D as 7 stacked commits — not yet merged to main.

## Cross-page context gathering — open work

Surfaced during the first end-to-end test (2026-04-26, Yoda PageId=452890). The current `BuildContextAsync` in `HolocronAgent` only reads chunks from the target page itself:

```csharp
var chunks = await _chunks
    .Find(Builders<ArticleChunk>.Filter.Eq(c => c.PageId, pageId))  // <-- target only
    .SortBy(c => c.ChunkIndex)
    .Limit(maxChunks)
    .ToListAsync(ct);
```

So when enhancing Yoda, the agent saw "Padmé Amidala" and "Jedi High Council" only as `(PageId, Name, Type, StartYear, EndYear)` summaries — never the actual content of those pages. Every enrichment was sourced from Yoda's own article. That's strictly less than the user's mental model: the agent should also be reading what *other* pages say *about* the target.

### Proposed fix (next implementation step)

Two complementary chunk-fetching strategies, both bounded by the existing `HolocronMaxChunksForContext`:

1. **Cross-corpus vector search** — embed the target's name + key infobox fields, vector-search `search.chunks` (excluding the target's own page) for top-K most relevant chunks. Pulls in passages from any page that talks about the node, even if there's no direct edge yet. Uses the existing `SemanticSearchService`.
2. **Linking-page chunks** — for each top-K incoming-edge source page, pull the first 1–2 chunks where the target's name appears (text search). Cheaper than vector; pairs naturally with the existing edge graph.

Suggested split of the existing budget: 3 own-page + 5 linking-page + 5 vector. Stays bounded; significantly more material for the agent to draw on.

### Why this matters

The whole point of Holocron is to find connections the wiki has but the infobox didn't capture. Most of those connections live in *other articles' prose* — "Anakin's relationship with Padmé" is described in Padmé's article, the Battle of Geonosis article, the Episode II article, etc. Reading only the target's own page misses the cross-references the agent is supposed to surface.

## Implementation notes / lessons learned

### OpenAI strict-output schema rejects shared `$ref` deeper than top-level

Caught during the first end-to-end test. The `.NET JsonSchemaExporter` emits a `$ref` to a shared `definitions` entry whenever a record type is referenced from multiple places. OpenAI's strict structured-output mode rejects refs deeper than the top-level `$defs`:

```text
HTTP 400 (invalid_request_error: invalid_json_schema)
Invalid schema for response_format 'holocron_proposals': In context=
('properties', 'edgeProposals', 'items', 'properties', 'evidence', 'items'),
reference can only point to definitions defined at the top level of the schema.
```

**Rule of thumb**: when defining records used as `ChatResponseFormat.ForJsonSchema<T>()` payloads, **never share a child record across two collection-typed properties**. Duplicate the record (e.g. `NodeProposalEvidence` + `EdgeProposalEvidence`) so the generator inlines each copy. Common helpers can still operate over a tuple/interface projection.

### `HolocronEnabled` forwarding (RESOLVED 2026-05-18)

The AppHost only forwards a curated set of `Settings__*` env vars to the API child process. `Settings__HolocronEnabled` is in that set: the `apiservice` chain in `AppHost/Program.cs` calls `.WithEnvironment("Settings__HolocronEnabled", "true")`, and `ConfigureComposeFile`'s `apiservice` block rewrites it to `${HOLOCRON_ENABLED:-true}` (mirroring the `KeycloakAdminClientSecret` precedent). **Default flipped to ON 2026-05-18** — `SettingsOptions.HolocronEnabled` now defaults to `true`. Prod can still kill the billed pass via the hand-maintained deploy `.env` (`HOLOCRON_ENABLED=false`) without a code change or redeploy; absent ⇒ on.

Scope note: this covers the **on-demand node-enhance** path (Frontend → API). The **daily Hangfire Holocron pass** runs in the **Admin** service and is gated by the same `SettingsOptions.HolocronEnabled` (now default `true`); the Admin app is not given a separate compose literal, so it follows the code default unless `Settings__HolocronEnabled` is set in its environment.

For **local dev**, the literal is now `"true"` (until `ConfigureComposeFile`, which only runs for compose publish/deploy), so Holocron is enabled on localhost by default. Set `Settings:HolocronEnabled=false` (API service user-secrets, or `Settings__HolocronEnabled=false`) to disable it locally.

### Schema validators caveat

The Mongo `$jsonSchema` validators on `kg.enrichments` / `kg.edge_enrichments` / `kg.events` are in `moderate / warn` mode. They log violations but don't reject documents. Once the agent's output stabilises, promote to `error`.

## Verified output (2026-04-26 dev test)

Single-node enhance on Yoda (PageId=452890) produced 2 valid enrichments + 1 evidence failure (dropped — invalid chunk citation):

| Type | Detail |
| --- | --- |
| Node enrichment | `properties.occupations += "Jedi Grand Master"` with chunk evidence + reasoning |
| Edge enrichment | `Yoda --led--> Jedi High Council` (Add), `toYear: -19` (Order 66), `weight: 0.91` |
| Events | 2 × `EnrichmentCreated`, `triggeredBy: "manual"`, `agentVersion: "holocron-v1.0.0"`, `modelId: "gpt-5.4"` |

The Holocron Log page renders both correctly, with clickable node links, full evidence excerpts, agent reasoning, and proposed-value JSON. The pre-flight validator dropped the third proposal because its cited chunkId didn't resolve to a real `search.chunks._id`.

## Verification

Each stage carries its own verification checklist. The architecture as a whole is verified when:

- Phase 1 runs end-to-end with active enrichments present, and 0 enrichments are lost.
- The staleness sweep flags an enrichment only when its quoted evidence changed or its source/target was deleted (`HolocronEvidenceCheckTests`, #69).
- The merged view's `explain()` shows expected index usage for the AI toolkit's hottest queries.
- Frontend galaxy map renders identically when enrichments collection is empty (parity with current behaviour).
- Frontend changelog page paginates correctly through `kg.events` with citations resolving to live pages.
