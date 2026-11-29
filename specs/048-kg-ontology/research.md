# Research: a knowledge-graph ontology for the agents

**Status**: Research, measured 2026-11-29 on `research/kg-ontology` (from `origin/main` `fc93f0aab2`)
**Related**: [spec.md](spec.md) · [specs/046 evals.md](../046-agent-answer-quality/evals.md) · [eval-track-d.md](../046-agent-answer-quality/eval-track-d.md) · [ADR-013](../../eng/adr/013-consolidated-agent-tool-surface.md) · [ADR-015](../../eng/adr/015-agent-core-prompts-and-playbooks.md)

All data below comes from read-only queries against `starwars-dev` after the #51 Legends-link rebuild (166,727 nodes; 600,588 edges). The only write was the `kg.ontology` document itself, to `starwars-dev`.

## 1. What the ontology is, concretely

### Profile of the graph

- **Types.** `kg.nodes.type` has 128 values, each an infobox template. 49 are mostly real-world (`Person` 10.4k, `ComicBook`, `Book`, `MagazineArticle`, …). The largest in-universe types are `Character` 43.8k, `System` 11.6k, `CelestialBody` 8.6k, `Species` 6.5k, `Structure`, `Location`, `IndividualShip`, `Organization` 4.7k and `Battle` 4.2k. A type is a template, not a semantic class: the Jedi Order is a `Religion`, which is why `belligerent → Religion` has 2,030 edges.
- **Relations.** `kg.edges` stores 388 distinct labels in 5,600 label × fromType × toType combinations.
  - 187 labels are declared in `FieldSemantics.Relationships` (190 declared labels) and carry 97.8 % of the edges.
  - The other 201 have no reverse. They are infobox field names stored as labels (`member_of` 4,143, `organization` 1,214, `starring`, `crewmembers`, …: 13k edges).
  - Domain and range are small: on average the types covering 95 % of a label's edges are 1.8 source types and 2.5 target types.
- **Inverses.** 31 inverse pairs are stored in both directions (`apprentice_of` / `master_of`, `child_of` / `parent_of`, `has_moon` / `orbits`, …). That is the root of #58's duplicate rows.
- **Symmetric labels.** Five: `sibling_of`, `partner_of`, `concurrent_with`, `associated_with`, `collaborates_with`.
- **Transitive labels.** The six lineages in `HierarchyRegistry`.
- **Unresolved targets.** 8.8 % of edges (52.7k) have an empty `toType`: the linked page is not a node. The worst are `armed_with` (5.9k), `illustrated_by`, `has_point_of_interest` and the comic-credit labels.

### Generated ontology (prototype, `KgOntologyBuilder`)

| | Count | Source |
| --- | --- | --- |
| Classes | 144 = 128 node types + 15 abstract + root `Thing` | types from data; abstract classes curated in `OntologyCuration` (about 120 lines) |
| Relations | 388 (187 declared, 5 symmetric, 6 transitive) | data + FieldSemantics + HierarchyRegistry |
| Synonyms | 172 phrasings over 34 labels, forward and inverse | curated |
| Properties | per type, from `InfoboxDefinitionRegistry` | code |
| Issues | 247: 120 range violations (22.0k edges), 54 unresolved-target labels (29.9k), 73 undeclared labels (12.3k) | derived |
| Size | 69k tokens as JSON (o200k); 1,639 tokens as the compact card | |
| Build time | under 1 s (two `$group` aggregations) | |

The abstract classes are: `Agent` (Character, Person, Droid, Deity); `Group`; `Place` ⊃ `AstronomicalPlace`; `Occurrence` ⊃ `Conflict`; `Period`; `Craft`; `Object`; `Lifeform`; `Material`; `Concept`; `InUniverseWork`; `Publication`; and `Production`.

**The hierarchy turns the declared ranges into something checkable.** FieldSemantics declares `in_region → Location`, but every target is a `Region`. Checked flat, 69.5 % of 509,661 range-checked edges conform. Checked "under the same abstract class", 95.0 % do. What is left is a real list: `apprentice_of → TitleOrPosition` (Yoda's "Masters" field links "Jedi Master"), `affiliated_with → Character/Structure/Event`, `participants → StarshipClass`, `belligerent → Species`.

**What the data cannot give:** temporal semantics per relation beyond "dated share" (`affiliated_with` on planets is dated, 20–60 %; most labels are not), and cardinality. Both would be curated if needed. No current failure needs them.

## 2. Where it could help, and what the transcripts say

Track D release run, 207 turns (`20261129-002137`):

| Tool | Calls |
| --- | --- |
| get_relationships | 181 |
| search_entities | 132 |
| semantic_search | 72 |
| get_entity_details | 69 |
| count_entities | 36 |
| describe_schema | 22 (in 20 turns) |

- **The tail.** Turns with ≥ 7 calls: `leia-luke-homeworlds` (16, 18, 20), `raw-holocrons` (10, 11), `yoda-apprentices-dark-side` (8–10), `lineage-yoda-to-anakin` (8–9), `dooku-quigon` (7–8). In every one the pattern is the same: one `get_relationships` per entity, a re-resolve of the entities those results name, and `semantic_search` used to find a relation the graph has no label for ("who ruled Tatooine").
- **Labels the model passed** were all real (`master_of` 22, `homeworld` 19, `apprentice_of` 17, …). I found no turn that failed on a misunderstood type or relation.

| Mechanism | Concrete form | Verdict |
| --- | --- | --- |
| (a) Question understanding | Map "Who trained Dooku's apprentices?" to Character –master_of→ Character –apprentice_of→ Character | gpt-6-luna already does this; the transcripts show correct labels. No measured gap to close. |
| (b) Path plan before tool calls | Typed path template → one traversal | The gap is execution (fan-out), not planning. Prototyped as `follow_path`; see §4. |
| (c) Routing / argument validation | Reject hops whose domain does not fit, suggest labels that do; resolve synonyms | Cheap and safe inside tools. Today's tools already return "what exists" on a miss; synonyms would remove the remaining misses. |
| (d) Schema context for the model | Card in prompt vs `describe_schema` | Card measured in §4: +1.6k tokens per call, no gain. `describe_schema` already serves this on demand. |
| (e) Guardrail: claimed relation exists | Check answer claims against the schema | Low value: the risk is wrong *facts* (wrong entity on a real relation), which the schema cannot see. ADR-014's evidence check is the better tool. |
| (f) ETL / KG data quality | Domain/range checks per build | The clearest win: 247 issues, a fix list, and #58's duplicate source (the 31 pairs stored both ways) is explicit in the ontology. |

Model plan vs parser vs hybrid. A deterministic parser from questions to paths would need an NER and relation-phrase grammar on top of the resolver, which is expensive to build and brittle. A model-generated plan step adds a model round trip, and the model already plans implicitly in its tool calls. The hybrid that fits this code base is for the model to choose the path, and the tool to resolve, check and run it in one call. That is what `follow_path` does.

## 3. Storage and runtime

- **Mongo as the source, memory as the cache.** `kg.ontology` holds one document per build (the newest five are kept), written by the ETL side. `KgOntologyProvider` (singleton) reads the newest one and caches it for 6 h. When the collection is empty it builds in memory and does not write. This keeps Principle VI: the ontology is derived from `kg.*`, stored in `kg.*`, and issues are fixed in node builders.
- **Format.** Use a lightweight JSON document, not OWL/RDF. Nothing here needs a reasoner: the hierarchy is two levels deep and the rules are domain/range lookups. SKOS ideas carry over without the tooling: `prefLabel` is the label, `altLabel` the synonyms, and the precomputed ancestor list stands in for `broaderTransitive`.
- **`$graphLookup`** follows one `connectFromField → connectToField` with one `restrictSearchWithMatch` for every depth. It cannot express a per-hop label sequence (homeworld, then in_system). A typed path therefore needs one indexed `find` per hop, which `follow_path` does: one query per hop over all frontier ids, on the existing `{fromId, label}` and `{toId, label}` indexes. `$graphLookup` stays right for single-label closures, and those are already precomputed as `lineages.*`.
- **Current practice** (short scan; links checked unless noted):
  - Reasoning on Graphs (ICLR 2024) plans relation paths first; removing the planner cost about 21 F1 points on WebQSP and CWQ. <https://arxiv.org/html/2310.01061v2>
  - Ontology-based query checking with LLM repair raised KG-QA accuracy from 54 % to 72 %. <https://arxiv.org/abs/2405.11706>
  - LangChain's `CypherQueryCorrector` and Neo4j's CyVer check relation direction against (source, rel, target) triples. That is the same idea as the per-hop domain check. <https://neo4j.com/blog/developer/verify-neo4j-cypher-queries-with-cyver/>
  - Neo4j Text2Cypher found that a smaller schema in the prompt scores better; the full schema grew prompts from about 150 to over 2,700 tokens. <https://neo4j.com/blog/developer/schema-representation-in-text2cypher/>
  - Schema linking for strong models mainly saves tokens and can hurt when it over-prunes (RSL-SQL). <https://arxiv.org/html/2411.00073v2>
  - Microsoft GraphRAG and LightRAG use only a light entity-type list, with no domain/range. <https://neo4j.com/blog/developer/under-the-covers-with-lightrag/>
  - OG-RAG reports large gains from ontology-grounded retrieval, but over document corpora, not an existing KG. <https://aclanthology.org/2025.emnlp-main.1674/>

## Measurement

Golden set v1.0.0, 25 Ask cases (99 turns) chosen for multi-hop, relationship, chart, comparison and temporal intent. Every case in `category:relationship`, `chart`, `comparison` and `temporal` is included, plus four multi-entity lookups (`leia-luke-homeworlds`, `dooku-master`, `jarjar-homeworld`, `c3po-builder`). Three replicates, `gpt-6-luna`, effort `none`, Standard tier, judge on, same build for all arms. The arms differ only in `EVAL_ONTOLOGY`.

| Metric | Off (main) | Card | Paths | CardAndPaths |
| --- | --- | --- | --- | --- |
| Cases passing | 96 % | 95 % | 92 % | 93 % |
| Turns passing | 97 % | 96 % | 94 % | 95 % |
| Judge mean | 3.97 | 3.89 | 3.77 | 3.75 |
| Tool calls / turn, median / p90 / max | 4 / 8 / 17 | 4 / 8 / 19 | 4 / 7 / 13 | 4 / 8 / 18 |
| Tool calls / turn, mean | 4.58 | 4.75 | 4.56 | 4.78 |
| Correct entity on first lookup | 100 % | 99 % | 100 % | 100 % |
| Render when expected | 96 % | 96 % | 94 % | 97 % |
| Empty-result turns | 6 % | 4 % | 7 % | 5 % |
| Budget-exceeded turns | 1 | 3 | 0 | 1 |
| Prompt + tool-schema tokens / call | 9,705 | 11,344 | 10,038 | 11,677 |
| Input tokens / turn, mean | 50,301 | 54,095 | 49,719 | 54,235 |
| Model calls / turn | 3.65 | 3.59 | 3.65 | 3.53 |
| Latency / turn, median / p90 | 9.3 s / 16.6 s | 8.3 s / 15.4 s | 8.5 s / 14.8 s | 8.1 s / 15.3 s |
| Agent spend (75 conversations) | $0.129 | $0.134 | $0.125 | $0.132 |

`follow_path` usage: 8 of 99 turns in `Paths` and 8 in `CardAndPaths` (9 and 10 calls). Every call had a **single hop**: the model used it as a multi-entity `get_relationships`, never as a path. One hop was refused by the domain check and the suggested label was used next.

**Reading it.**

- **No arm beats Off beyond noise.** Track D's three full runs of the same code spread 94–96 % on pass rate and 4.22–4.31 on the judge, so a 1–4 point move on 75 case runs is one to three runs.
- **Pass rate leans worse with Paths.** The case that moved most is `lineage-yoda-to-anakin` (3/3 → 1/3). Its failures are "answer missing 'Dooku'" in runs that never called `follow_path`, so the drop is not the tool's doing. The judge's lean is also negative, though, and there is no positive signal to set against it.
- **Paths cut the tail.** Max calls fell from 17 to 13, p90 from 8 to 7, with no budget-exceeded turns. The Luke/Leia case dropped from 42 to 33 calls over three runs. It is the only arm that moved the metric the spec 046 tail was about, and the move is small.
- **The card costs about 1.6k tokens per call (+17 %)** and changed nothing measurable. The model does not need the schema up front.
- **Latency** is 0.8–1.1 s lower in every ontology arm than in Off. Off ran first. I would not attribute that to the ontology without a re-run in a different order.

**Spend:** $0.96 for the four arms (agent $0.52 + judge $0.44), plus about $0.01 for the smoke run. Total about $0.97 of the $3 budget.

## 4. What I would do next (if pursued)

1. Phase 1 of the spec (generate in Phase 5, Unit drift test, show `Issues` in Admin): no agent risk. Feed the range-violation list into node-builder fixes, like #51.
2. Move synonyms into the existing tools' label resolution (`KnowledgeGraphQueryService.LabelVariants` is the natural seam), and back `describe_schema` with the cached ontology.
3. Only then re-try typed traversal, as a `path` argument on `get_relationships` (several ids, hops checked per domain), with a playbook line in `graphs-and-paths.md` that shows a two-hop example. The prototype shows the tool alone is not enough: without guidance the model only ever passed one hop. Gate it on a full-suite 3-replicate run that shows p90 ≤ 6 with no pass-rate loss.

## Reproduce

```bash
# build + store the ontology (dev only)
ONTOLOGY_SAVE=1 ONTOLOGY_OUT=/tmp/onto dotnet test --project src/StarWarsData.Tests --filter "FullyQualifiedName~KgOntologySnapshotTests"
# one arm of the measurement
EVAL_MCP=off EVAL_REPEAT=3 EVAL_ONTOLOGY=Paths EVAL_LABEL=onto-paths \
EVAL_CASES="category:relationship,category:chart,category:comparison,category:temporal,ask-entity-leia-luke-homeworlds,ask-entity-dooku-master,ask-entity-jarjar-homeworld,ask-entity-c3po-builder" \
  dotnet test --project src/StarWarsData.Tests --no-build --filter "FullyQualifiedName~GoldenSetEvalTests.RunGoldenSet"
```
