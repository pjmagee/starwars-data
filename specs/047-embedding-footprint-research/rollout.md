# Rollout 047: binary-quantized vector index + float32 embedding storage

**Status:** Done on `starwars-dev` (2026-11-29). Prod is pending: run the runbook below after this PR deploys.
**Issue:** [#61](https://github.com/pjmagee/starwars-data/issues/61) (implements [research.md](research.md))
**Code:** `Settings.ChunksVectorIndexName` / `ChunksVectorIndexQuantization` / `VectorNumCandidatesMultiplier` / `EmbeddingStorageFormat`. The Admin endpoints are in `Admin/Features/Search/ArticleChunksController.cs` and `Admin/Features/Admin/AdminController.cs`. The services are `ArticleChunkingService` (index create/list/drop), `ChunkEmbeddingConversionService` and `VectorIndexRecallCheckService`.

## What changed

| Item | Before | After |
| --- | --- | --- |
| Index the query path uses | literal `chunks_vector_index` | `Settings.ChunksVectorIndexName`: code default `chunks_vector_index_bq`. The published compose defaults to `${CHUNKS_VECTOR_INDEX:-chunks_vector_index}` on `apiservice` and `admin`. |
| Vector field quantization | none (float) | `Settings.ChunksVectorIndexQuantization` = `binary` |
| `numCandidates` | `limit × 20` | `limit × Settings.VectorNumCandidatesMultiplier` (40), capped at 10,000 |
| Stored `embedding` | BSON array of 1536 doubles (~20.4 KB) | packed float32 binData vector, subtype 9 (6,146 B). Readers accept both shapes. |
| `CreateVectorIndexAsync` | creates one fixed definition; throws if the index exists | any name and quantization; does nothing if the name exists |

**Why a Hangfire job, not a migration, for the conversion.** The `MongoDbMigrations` container runs once at deploy time, unthrottled, and the deploy waits for it. Rewriting about 650k–800k docs (14–18 GB) on a server that both environments share needs four things a Hangfire job has and a migration does not: throttling (batch size and delay settings), a visible cursor (`admin.migration_state`), cancellation, and resume. The job is idempotent: the update filter re-checks `$type: "array"`, so a rerun or an overlap never rewrites a converted doc.

## Dev results (starwars-dev, 808,042 chunks, 2026-11-29)

**Recall and latency.** Measured client-side over the LAN (WSL → Unraid).

- *Text queries:* 81 retrieval-shaped queries, chosen the way the research chose them (golden-set first turns, hand-written `semantic_search`-style queries, and Holocron `"{Name} ({Type})"` queries). Ground truth is exact (ENN) search on the full index for a stratified 48-query subset.
- *Random queries:* the Admin gate job, with 80 sampled chunk embeddings as queries and the self-match excluded.

| Configuration | recall@10 (text) | MRR | page-hit@10 (n=54) | first pass p50 / p95 | warm p95 (3 passes) | recall@10 / p50 / p95 (random, gate job) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **Before:** float, nc 200 (prod config today) | 0.829 | 0.896 | 0.870 | 102 / 251 ms; idle rerun 275 / **821 ms** | 14, 13, 14 ms | 0.935 / 49 / 211 ms |
| float, nc 400 | 0.885 | 0.938 | 0.889 | 54 / 135 ms | 19, 18 ms | – |
| binary, nc 200 | 0.898 | 0.958 | 0.926 | – (warm) | 11, 10, 10 ms | – |
| **binary, nc 400 (new default)**, both indexes present | **0.919** | **0.958** | **0.926** | 41 / 606 ms (first query after build: 26 s) | 15, 14, 13 ms | **0.970 / 34 / 75 ms** |
| binary, nc 400, old index dropped | 0.919 | 0.958 | 0.926 | 27 / **71 ms** | 14, 13, 14 ms | – |
| binary, nc 800 | 0.952 | 0.958 | 0.926 | 24 / 30 ms | 19 ms | – |
| **After:** binary nc 400, float32 storage, compacted | 0.969 (32 queries²) | 0.969 | – | 20 / 329 ms (index idle 7 h) | 11, 11, 11 ms | 0.968 / **19 / 54 ms** |

- **The research's absolute gate (recall@10 ≥ 0.97) does not hold at full scale, even for today's float index.**
  - On the full 808k index, float at nc 200 scores 0.83, against 0.989 on the 37.8k sample. Ties are not the cause: no duplicate chunks were found, and the misses are genuine HNSW misses in dense, close-scored neighbourhoods.
  - **The gate used is therefore relative:** binary at the new multiplier must reach today's production configuration (float, nc 200) on the same full index, at the same or lower latency.
  - Binary at nc 400 beats it on every metric: recall +0.09 on text queries and +0.035 on random queries, plus higher MRR and page-hit.
- **The cold tail is the real gain.**
  - On the float index, a pass after idle time had p95 821 ms, max 1.3 s.
  - On the binary index with the old index dropped, the first pass had p95 71 ms, and the gate job's random queries had p95 54 ms after conversion.
- ² The final row uses 32 of the original 48 ground-truth queries: 16 golden-set and 16 hand-written. The 16 random Holocron queries were lost with a cleared scratch directory. Ground truth is exact search on the binary index, which scores the full-precision vectors, so it is the same cosine kNN.
- **First query after a build:** one query took 26 s while mongot loaded the new index. Expect the same once on prod.

**Memory and disk**

| Measure | Before | After | Notes |
| --- | ---: | ---: | --- |
| Container (`docker stats`) | 11.96 GiB | 12.48 GiB | Includes reclaimable page cache. cgroup `anon` was 11.43 GB, now 11.97 GB. |
| `mongod` RSS | 9.46 GB | 9.27 GB | WiredTiger cache, capped |
| `mongot` RSS | 1.74 GB | 7.18 GB, of which **anon 2.45 GB** + 4.65 GB mapped index files | The file-backed part is page cache and holds *both* environments' index files. JVM heap growth peaked during the build. |
| Dev hot vector set (must stay resident for traversal) | 4.99 GB (float `.vec`) | ≈ 0.13 GB (`.veq`) + 0.02 GB (`.vex`) | The binary index still keeps the float `.vec` on disk for rescoring, but only about 440 × 6 KB of it is read per query. |
| Dev mongot index dir | 4.7 GB | 5.0 GB | `.vec` + `.veq` + graph. Quantization saves RAM, not disk. |
| `search.chunks` data size | 18.08 GB | **6.56 GB** | avg doc 22.4 KB → 8.1 KB |
| `search.chunks` on disk (`storageSize`) | 16.11 GB | **7.22 GB** | after `compact` (26 s, 8.94 GB freed) |

**Peak container memory during the steps**

| Step | Peak | Duration |
| --- | ---: | --- |
| Parallel index build | **14.79 GiB** (from a base of 11.9 GiB); mongot RSS peaked at 5.6 GB | **≈ 6 min** to READY for 808k vectors (03:29:40 → 03:35:20) |
| Conversion | **11.9 GiB** | 808,145 docs in **≈ 16 min** (≈ 840 docs/s at batch 500, delay 200 ms). It was cut off by an unrelated session restart at 695,500 and **resumed from its saved cursor**, which proves the resume path. |
| `compact` | flat at 11.6 GiB | 26 s |

Search stayed live throughout. During the conversion, text-query recall was 0.94 and warm p95 was 15 ms.

**Smoke test.** ApiService ran locally against dev with the new defaults:

- `GET /api/search?q=kyber crystals and lightsaber construction` returned 5 relevant hits (Kyber crystal 0.877, Lightsaber › Kyber crystals 0.868, and so on).
- An `/ask` turn ("Why did the Jedi fail to detect Palpatine…") made 3 `semantic_search` calls with 5 passages each and rendered its answer with `render_markdown`.

**Spend:** OpenAI query embeddings, 1,444 tokens ≈ **$0.00003**. No re-embed.

**Dev state left behind**

- `starwars-dev.search.chunks` has a single search index, `chunks_vector_index_bq` (binary, READY). The old float `chunks_vector_index` was dropped.
- Every `embedding` is float32 binData, and the collection has been compacted.
- `admin.migration_state` holds the completed conversion cursor and the last gate result.
- ⚠ Code from before this PR hardcodes `chunks_vector_index`, so `main` run against starwars-dev gets **empty semantic search** until this PR merges. Locally, `Settings__ChunksVectorIndexName` must not be set to the old name.

## Prod runbook (`starwars-prod`, run after this PR is deployed)

Prod shares the `mongodb-atlas` container with dev; about 11.3–12.5 GiB of 18 GiB is in use. Run these steps in a quiet window. Avoid the Hangfire windows: 03:00 sync, 04:00 KG rebuild, 04:30 spend, 05:00 chunking, 06:00 Holocron.

```bash
ADMIN=http://192.168.1.102:9082     # prod Admin (compose ADMIN_HOST_PORT)
API=http://192.168.1.102:9080       # prod ApiService
mem() { ssh root@192.168.1.102 'docker stats --no-stream --format "{{.MemUsage}}" mongodb-atlas'; }
```

### 0. Pre-checks (read-only)

- `curl -s $ADMIN/api/ArticleChunks/vector-indexes`: expect `chunks_vector_index` with READY and `active: true`. The compose default keeps prod on the old index, so the deploy changes nothing yet.
- `mem` reads below 13.5 GiB, and nothing is building on dev.

**What the deploy itself changes on prod before the flip**

- `numCandidates` becomes 400 on the float index. On dev that raised recall from 0.83 to 0.89 for about +5 ms warm p95.
- New chunks from the 05:00 job are written as float32 binData. The float index accepts both shapes; this was verified on dev with a mixed collection.

### 1. Build the binary index next to the live one (≈ 5 min for 654k vectors)

```bash
curl -s -X POST "$ADMIN/api/ArticleChunks/vector-indexes?name=chunks_vector_index_bq&quantization=binary"
while sleep 30; do date +%T; mem; curl -s $ADMIN/api/ArticleChunks/vector-indexes | jq -c '.[] | {name,status,queryable,active}'; done
```

- **Expected:** a transient +3 GiB, as on dev (11.9 → 14.8 GiB), then back down once READY.
- **Abort** if the container passes **16.5 GiB**: `curl -s -X DELETE $ADMIN/api/ArticleChunks/vector-indexes/chunks_vector_index_bq`. The drop is allowed because that index is not active. Prod keeps serving from the float index.

### 2. Gate: recall and latency against exact search (≈ 1–2 min, no OpenAI spend)

```bash
curl -s -X POST "$ADMIN/api/Admin/mongo/vector-index-recall-check?candidate=chunks_vector_index_bq&baseline=chunks_vector_index&sample=80"
sleep 120; curl -s $ADMIN/api/ArticleChunks/vector-indexes/recall-check | jq
```

- **Pass if** `candidateRecall10 ≥ baselineRecall10 − 0.02` and `candidateP95Ms ≤ baselineP95Ms`.
- On dev: 0.970 vs 0.935, and 75 vs 211 ms.
- Run it twice: samples differ by about ±0.02.
- **Fail:** raise `Settings__VectorNumCandidatesMultiplier` (dev: nc 800 gave 0.95 on text queries at warm p95 19 ms) and re-check. Or drop `_bq` and stop.

### 3. Flip the query path (≈ 1 min, restarts ApiService and Admin)

- Add `CHUNKS_VECTOR_INDEX=chunks_vector_index_bq` to the host's prod compose `.env`, the same file that holds `HOLOCRON_ENABLED`.
- Then recreate both services: `docker compose up -d apiservice admin`.

**Verify the flip**

- `curl -s $ADMIN/api/ArticleChunks/vector-indexes`: `chunks_vector_index_bq` now shows `active: true`.
- `curl -s "$API/api/search?q=kyber%20crystals&limit=5" | jq '.results | length'` returns 5.
- Ask one question on `/ask` that needs passages.
- Watch ApiService logs for `SemanticSearch: 0 results returned` spikes. Optionally, run the spec 046 golden set.

### 4. Drop the old float index (seconds)

```bash
curl -s -X DELETE $ADMIN/api/ArticleChunks/vector-indexes/chunks_vector_index
```

- The endpoint returns **409 if `chunks_vector_index` is still the active index**, which also confirms whether step 3 took.
- The drop frees about 4.3 GB of mongot disk and prod's 4.5 GB float hot set.

### 5. Convert stored embeddings to float32 (≈ 13 min for 654k docs)

```bash
curl -s -X POST $ADMIN/api/Admin/mongo/convert-chunk-embeddings
while sleep 60; do date +%T; mem; curl -s $ADMIN/api/ArticleChunks/embedding-conversion | jq -c; done   # until completed: true
```

- This is also available as the Aspire admin command **"4d. Convert Embeddings to float32"**.
- **Expected:** no memory rise; dev stayed at or below 11.9 GiB.
- **Stop:** delete the job in Hangfire (`$ADMIN/hangfire`).
- **Resume:** POST again; the job continues from the saved cursor. `?fromStart=true` re-walks the whole collection, and is cheap once converted.

### 6. Reclaim disk (optional, ≈ 1 min; manual, privileged)

- Prod is at about 25 GB on disk and should drop to about 6 GB.
- No app path runs `compact`, by design: it needs `force: true` on the single-node primary.
- From an admin mongosh session:

  ```js
  db.getSiblingDB('starwars-prod').runCommand({compact: 'search.chunks', force: true})
  ```

- On dev it took 26 s with no memory rise.

### Rollback

| When | How | Time |
| --- | --- | --- |
| After step 1, 2 or 3, before step 4 | Remove `CHUNKS_VECTOR_INDEX` from `.env` (or set it to `chunks_vector_index`), then `docker compose up -d apiservice admin`. Optionally drop `_bq`. | ~1 min |
| After step 4 | Rebuild a float index *without* flipping: `POST $ADMIN/api/ArticleChunks/vector-indexes?name=chunks_vector_index&quantization=none`. Wait until READY (~6 min), then flip `CHUNKS_VECTOR_INDEX` back. Search keeps serving from `_bq` meanwhile. | ~7 min |
| Conversion | Not needed: the conversion is lossless, and both index types and every reader accept binData. `Settings__EmbeddingStorageFormat=double` only changes how *new* chunks are written. | – |

### Follow-up

- Once prod runs on `chunks_vector_index_bq`, a small PR changes the compose default to `${CHUNKS_VECTOR_INDEX:-chunks_vector_index_bq}` so the `.env` line can go.
- Alternatively, keep the `.env` line.
- The code default is already `chunks_vector_index_bq`, so local dev and new installs (ONBOARDING "Ensure All Indexes") build and query the same name.
