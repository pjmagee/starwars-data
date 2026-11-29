# Feature Specification: A knowledge-graph ontology for question understanding and path planning

**Feature Branch**: `research/kg-ontology`
**Created**: 2026-11-29
**Status**: Phase 1 implemented (issue #62); phases 2–3 open
**Related**: [research.md](research.md) · [ADR-003](../../eng/adr/003-kg-query-architecture.md) · [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) · [ADR-014](../../eng/adr/014-agent-pre-post-hooks-and-output-guardrails.md) · [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md) · [specs/035](../035-kg-per-type-builders/spec.md) · [specs/046](../046-agent-answer-quality/spec.md) ([evals.md](../046-agent-answer-quality/evals.md), [eval-track-d.md](../046-agent-answer-quality/eval-track-d.md)) · issues #51, #58
**Evidence**: [research.md](research.md): a profile of the starwars-dev graph, an analysis of the Track D eval transcripts, a short literature scan, and a prototype measured on 25 golden-set cases × 3 replicates × 4 arms.

## Question

The owner asked: "Could an ontology help us better understand a user's question by understanding the domain/area/dataset/type of data the user is asking about to better understand how to help answer the user's question. Rather than trying to find what matches by vector search and KG, an ontology helps us understand the path to the right answer."

## What the ontology is here

The graph already holds most of an ontology, spread over code and data. It was never put in one place.

| Part | Where it lives today | What the prototype adds |
| --- | --- | --- |
| Node types | `kg.nodes.type`: 128 infobox templates (49 of them real-world media) | 15 abstract classes in a shallow hierarchy (`Agent`, `Group`, `Place` ⊃ `AstronomicalPlace`, `Occurrence` ⊃ `Conflict`, `Craft`, `Object`, `Lifeform`, …), curated in `OntologyCuration` |
| Relations | `FieldSemantics.Relationships`: 190 labels with reverse, category and expected target types. `kg.edges` stores 388 distinct labels in 5,600 label × from-type × to-type combinations | Domain and range observed per label (the types covering 95 % of edges), symmetric and transitive flags, dated share, unresolved-target share |
| Synonyms | none | 172 phrasings across 34 labels ("trained" = `apprentice_of` walked backwards; "home planet" = `homeworld`) |
| Properties per type | `InfoboxDefinitionRegistry` (template fields ∩ FieldSemantics) | copied onto each class |
| Hierarchies / transitivity | `HierarchyRegistry`: 6 lineage labels | marked `transitive` |
| Querying it | `describe_schema`, which runs live aggregations per call | one versioned document, `kg.ontology`, cached in memory |

Size on starwars-dev: 144 classes (16 abstract including the root) and 388 relations. That is 69k tokens as JSON, or 1.6k tokens as the compact card the prototype renders.

## Findings in brief

1. **The agents do not lack schema knowledge.** In the Track D transcripts (207 turns), `describe_schema` was called in 20 turns, and no turn failed because of a wrong label. Today's tool results already list the labels that exist.
2. **The p90 tail comes from fan-out, not misunderstanding.** The slowest turns call `get_relationships` once per entity per hop. The Luke/Leia homeworlds question took 16–20 calls, 8–11 of them `get_relationships`. A typed path that runs in one call over several entities removes that fan-out. That is plan execution, not question understanding.
3. **Literature and practice agree.** Planning over relation types and checking calls against the schema help (Reasoning on Graphs: removing the planner cost about 21 F1 points; Cypher schema correctors). Putting a large schema in the prompt does not, and a pruned schema mainly saves tokens.
4. **The hierarchy pays for itself on the data side.** Checked against FieldSemantics' declared target types, 69.5 % of edges conform. With the class hierarchy it is 95.0 %. The remaining 5 % become a concrete fix list for the ETL: 120 range violations over 22k edges, 54 labels with ≥ 20 % unresolved targets (30k edges), and 73 undeclared labels (12k edges).
5. **The prototype measured no gain beyond noise.** On 25 cases × 3 replicates, pass rates were 96 % (Off), 95 % (Card), 92 % (Paths) and 93 % (CardAndPaths). Judge means were 3.97, 3.89, 3.77 and 3.75. Paths was the only arm to trim the tail: p90 tool calls 8 → 7, max 17 → 13. The model used `follow_path` in 8 of 99 turns and always with a single hop. The card added 1.6k tokens per call for nothing measurable. Details: [research.md § Measurement](research.md#measurement).

## Recommendation

**Adopt partially, on the data side first.** Build the ontology as a generated artifact of Phase 5 and use it in the places where it is cheap and checkable. Do not add a separate question-understanding planner, and do not put the schema in the prompt.

| Phase | What | Why |
| --- | --- | --- |
| 1 | Generate `kg.ontology` at the end of Phase 5 (`KgOntologyBuilder`, already in this PR). Add a Unit drift test that fails when a new node type has no class. Report `Issues` in the admin ETL dashboard. | Data quality (#51/#58-style work) gets a measured list. Zero agent risk. |
| 2 | Have `describe_schema` and tool notes read from the cached ontology: one source for inverses, categories and domain/range, instead of live aggregations plus FieldSemantics lookups. Resolve synonyms in `get_relationships` and `count_entities` label arguments ("trained", "parents"). | Same tool surface (ADR-013), lower latency, fewer label misses. |
| 3 | Typed multi-entity traversal, gated on its own eval. Prefer extending `get_relationships` (several `entityIds`, a `path` of labels checked against the domain per hop) over a new tool, so the ADR-013 budget stays at 23. | Targets the measured p90 tail. |
| — | Not recommended: a schema card in the prompt (ADR-015 keeps data facts out of prompts, and it costs 1.6k tokens per call); a model-generated plan step before tool calls; OWL/RDF tooling. | See research.md. |

**Risks:** staleness (mitigated: generated with every KG build, and the provider checks node/edge totals); over-constraining (hop checks accept sibling types under the same abstract class and never block a direct lookup); maintenance (curation is about 120 lines; new templates are reported by the build, not discovered at runtime).

## Phase 1 (issue #62, implemented)

- **Generated in Phase 5.** `InfoboxGraphService.BuildGraphAsync` ends with `KgOntologyStore.TryBuildAndSaveAsync`: build the ontology from the new `kg.*`, attach up to 3 example edges to each issue, write the versioned document to `kg.ontology` and keep the newest 5 (index `ix_schemaVersion_builtAt`, created on save). A failure there is logged and does not fail the KG build. On starwars-dev the step takes under 1 s.
- **Production.** Phase 5 writes the ontology of whichever database it builds, including the deployed one. The production guard (Principle II) therefore lives in the dev tooling that calls `KgOntologyProvider.SaveAsync` (`KgOntologySnapshotTests`), not in `SaveAsync`.
- **Drift test.** `KgOntologyTests.Every_producible_node_type_has_an_ontology_class` (Unit tier) fails when a node type has no class in `OntologyCuration.AbstractClasses`. The node types it checks are the registered NodeBuilders, the `KgNodeTypes` constants and every template in `TemplateFields.ByTemplate`. On its first run it found `Starship` and `Comic`. Both are now classified.
- **Admin page.** `/kg-ontology` (nav: *KG Ontology Issues*; there is also a link under step 5 on the dashboard) shows the newest build's version, build time and totals, and its issues. The issues can be filtered by kind and by label or type, sorted by edge count, and expanded to show example edges. Endpoint: `GET /api/admin/kg/ontology/issues`.
- **First generated build (starwars-dev, 2026-11-29):** 239 issues, against 247 in the research. They are 112 range violations (20.5k edges), 54 unresolved-target labels (29.9k edges) and 73 undeclared labels (12.3k edges). The eight range violations that disappeared were false positives. FieldSemantics declares `Starship` as a range, and before the drift fix `Starship` had no class, so `produces`, `has_notable_ship`, `has_flagship` and `has_escape_craft` edges to real ship and vehicle types were flagged.
- **First fix from the issue list (issue #67):** place labels whose target is a ship or vehicle are relabelled to `…_aboard` / `home_vessel` at Phase 5 ([specs/035 § vessel targets](../035-kg-per-type-builders/spec.md#place-labels-whose-target-is-a-vessel-issue-67-2026-11-29)). On starwars-dev the issues went from 239 to 233, and range violations from 112 (20.5k edges) to 106 (19.4k edges).
- **Issues #74–#76:** Phase 5 now widens the declared ranges that were too narrow for correct data, relabels the generic `Affiliation` field by source and target class, splits Mission forces from participants, moves possessive belligerents to `commanded_by`, and relabels equipment manufacturers to `component_made_by` ([specs/035 § range-violation fixes](../035-kg-per-type-builders/spec.md#range-violation-fixes-from-the-ontology-issue-list-issues-7476-2026-11-29)). On starwars-dev the issues went from 233 to 190, and range violations from 106 (19.4k edges) to 63 (3.8k edges), with no new issues.
- **Remaining small range violations:** `affiliated_with` → ship becomes `serves_aboard` / `served_at` / `located_aboard`. `manufactured_by` += Species, `belligerent` += CelestialBody, and `has_participant` += Organization, Species. Title and role links that describe a named person in Mission `ppl` values are dropped ([specs/035 § remaining small range violations](../035-kg-per-type-builders/spec.md#remaining-small-range-violations-2026-11-29)). On starwars-dev the issues went from 190 to 183, and range violations from 63 (3.8k edges) to 56 (3.2k edges), with no new issues.
- The agent modes stay **Off** (`Settings.AgentOntologyMode`).

## Prototype in this PR (behind a setting, off by default)

- `Services/KnowledgeGraph/Ontology/`: `KgOntology` (model and runtime index), `OntologyCuration` (class hierarchy and synonyms), `KgOntologyBuilder` (a pure builder plus two aggregations, under 1 s on dev), `KgOntologyProvider` (Mongo is the source and memory the cache; builds in memory when `kg.ontology` is empty and never writes at runtime), and `OntologyCard`.
- `OntologyToolkit.follow_path`: up to 10 start entities and up to 4 hops. Each hop is a label, a reverse label or a synonym, checked against the ontology before it runs, and continuity follows the site filter.
- `Settings.AgentOntologyMode`: `Off` (default), `Card`, `Paths` or `CardAndPaths`. Ask agent only. The eval knob is `EVAL_ONTOLOGY`.
- `KgOntologySnapshotTests` (Agent tier, manual) builds from a database and, with `ONTOLOGY_SAVE=1`, stores the result in `kg.ontology`. It refuses any database name containing "prod". `KgOntologyTests` (Unit tier) cover the builder, resolution and hop checks.

Principle VI: the ontology is derived from `kg.*` and stored in `kg.*`. Runtime only reads it, and data problems it surfaces are fixed in the node builders, not patched around.
