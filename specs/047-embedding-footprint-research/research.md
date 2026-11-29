# Research 047: Embedding footprint (dimensions vs quantization vs storage)

**Status:** Research (complete 2026-11-29). Items 2 and 3 are implemented ([#61](https://github.com/pjmagee/starwars-data/issues/61)) and rolled out on `starwars-dev`; prod is pending. See [rollout.md](rollout.md).

> **Full-scale correction (2026-11-29, rollout):** on the full 808k dev index, recall@10 is lower than on the sample for *every* configuration: float at nc 200 scores 0.83, not 0.989. Binary at nc 400 scores 0.92 on text queries and 0.97 on sampled-chunk queries, beating the float index at the same latency. The absolute "≥ 0.97" gate in A3 was replaced by a relative gate (binary at nc 400 must reach float at nc 200 on the same index). Numbers are in [rollout.md](rollout.md).
**Issue:** [#46](https://github.com/pjmagee/starwars-data/issues/46)
**Server measured:** Unraid `mongodb-atlas` container, image `mongodb/mongodb-atlas-local:latest` (built 2026-10-26), MongoDB **8.3.13** Community, mongot **1.78.0** (`mongot-edition: localDev`)

## TL;DR: recommendation

1. **Keep 1536 dims. Do not re-embed.** Cutting dimensions loses recall, and the loss comes from the vectors themselves: an exact brute-force search at reduced dims loses the same amount. At 768 dims recall@10 is 0.85; at 512 dims it is 0.78.
2. **Add `"quantization": "binary"` to `chunks_vector_index` and raise `numCandidates` from `limit × 20` to `limit × 40`.**
   - The vectors that must stay in RAM for graph traversal shrink from about **4.96 GB to 0.16 GB** (about 30×) at full scale.
   - recall@10 is **0.982**, against 0.989 for today's float index.
   - p95 latency is about the same as today: 7.8 ms vs 7.4 ms on the sample.
   - **Conservative fallback:** `"quantization": "scalar"` with `numCandidates` unchanged. RAM drops 4× (to about 1.25 GB) at recall 0.976.
   - The server supports both quantization modes. Both built READY on this server; see Q3.
3. **Store `embedding` as BSON binData float32 instead of an array of doubles.** This is a separate item, and it is the biggest *disk* win.
   - The array of doubles is about **20 KB of each 22 KB document** (about 91%).
   - Packed float32 takes 6 KB. This cuts `search.chunks` from **18.1 GB to about 6.6 GB** (dev) and from **14.6 GB to about 5.3 GB** (prod), and frees most of the 9.1 GB WiredTiger cache for real data.
   - The values are already float32, so the conversion is lossless and needs no re-embed.
4. **Ops (cheap, not measured):** the mongot and db bind mounts go through Unraid's FUSE `shfs` (`/mnt/user/appdata/...`). Mount the pool path directly (`/mnt/cache/appdata/...`, NVMe, cache-only share) so Lucene's mmap reads skip FUSE.

Items 2 and 3 need no OpenAI spend. Item 1 avoids a re-embed of about $3.70 (Batch) to $7.30 (sync), and the much larger risk of serving a mixed-dimension index during a switch.

## Q1: Footprint today

Measured 2026-11-29. Read-only commands: `docker stats`, `/proc/*/status`, cgroup `memory.stat`, `du` and `ls` on the mongot data dir, `collStats`, `serverStatus`, `$listSearchIndexes`.

**Container memory**

| Item | Value |
| --- | --- |
| Container memory limit | 18 GiB (`HostConfig.Memory`) |
| Container usage | 12.9 GiB (cgroup `anon` 12.7 GB + `file` 2.3–4.4 GB page cache) |
| `mongod` RSS | 9.0 GB (WiredTiger cache max 9.13 GB, 7.2 GB in use) |
| `mongot` (JVM) RSS | 3.4 GB |
| Host | 24 cores, 93 GB RAM, 30 GB available |

**Vector indexes and collections**

| Item | Value |
| --- | --- |
| Vector indexes on the server | 2 × `chunks_vector_index` (prod and dev, both 1536-d cosine, 3 filter fields) |
| prod index on disk | 4.3 GB dir; **4.53 GB** `.vec` (float vectors) + 30 MB `.vex` (HNSW graph); 1 segment; about 737k vectors for 654k live docs (deletes not yet merged away) |
| dev index on disk | 4.7 GB dir; 105 files, many segments (built 2026-11-28, not yet merged) |
| `starwars-dev.search.chunks` | 808,042 docs, 18.08 GB data, 16.11 GB on disk, avg doc 22.4 KB, avg `text` 1.47 KB |
| `starwars-prod.search.chunks` | 654,279 docs, 14.55 GB data, 25.16 GB on disk |
| Embedding storage | BSON **array of 1536 doubles** (about 20.4 KB per doc) on every doc |
| mongot data path | `/mnt/user/appdata/mongodb-atlas-mongot` (FUSE `shfs`) → `/mnt/cache` (NVMe pool) |

**What this means**

- Lucene HNSW memory-maps the vector file. To search without page faults, the float vectors (`.vec`) and the graph (`.vex`) have to sit in the page cache.
- Today that is about **9.2 GB of float vectors** across the two indexes. They compete for the 2–4 GB of page cache left inside the 18 GiB cgroup after mongod and mongot take their anonymous memory.
- **Latency once the cache is warm:** app-shaped queries on the full dev index (limit 10, numCandidates 200) ran at **p50 9 ms, p95 10 ms** (178 queries).
- **Latency while cold:** the first pass over the full dev index (numCandidates 1000, limit 100) had single queries taking **about 2 s** each (seen in `$currentOp`). The second pass was still p50 26 ms but **p95 380 ms**, max 937 ms.
- **Conclusion:** the latency problem is page-cache eviction, not compute. Shrinking the hot vector set is the fix.

## Method

- **Query set:** 89 queries.
  - 39 retrieval-shaped first turns from `golden-set.v1.json`. Off-topic, injection, chart-only and UI-only turns were dropped.
  - 20 hand-written semantic queries in the `semantic_search` style.
  - 30 Holocron-style `"{Name} ({Type})"` queries, built from a seeded sample of `kg.nodes`. This is `HolocronAgent`'s exact query shape.
  - No user chat text was used.
  - 28 of the queries carry known target page ids, which gives a relevance metric (page-hit@10).
- **Sample collection:** `starwars-dev.search.chunks_dimtest`, 37,793 chunks.
  - The pool is the union of the top 100 results for every query from the real index (8,112 chunks) and a 30,000-chunk `$sample`. The union keeps realistic near neighbours in the sample.
  - No zero vectors were present.
- **Variants without re-embedding:**
  - `text-embedding-3-*` is Matryoshka-trained: `dimensions=d` returns the first d components, L2-renormalised. We truncated and renormalised the stored 1536-d vectors locally and stored every variant as binData float32 (`e1536`, `e1024`, `e768`, `e512`, `e256`).
  - **Checked against the API:**

    | Check | Mean cosine |
    | --- | --- |
    | 89 queries: API `dimensions=1024/768/512/256` vs local truncation | ≥ 0.99994 |
    | 150 chunks: API `dimensions=1024/512/256` vs local truncation | ≥ 0.99999 |
    | 150 chunks: fresh 1536 embedding vs stored embedding (model drift) | 0.99997 (min 0.9982) |

    The truncated vectors are what a real re-embed at those dims would produce.
- **Indexes:** 13 small vector indexes, one per dims × quantization cell, with the same filter fields as production.
- **Metrics:**
  - Ground truth is exact cosine kNN over the 1536-d float sample.
  - recall@10 is the overlap of the top 10 with the exact top 10.
  - MRR is the reciprocal rank of the exact top-1 hit within the top 10.
  - page-hit@10 is the share of the 28 target-page queries with any chunk of the target page in the top 10.
  - Latency is client-side over the LAN with 3 warm repeats of 89 queries (267 samples). Queries use the app's shape: `limit 10`, `numCandidates 200` (= `limit × 20`, as in `SemanticSearchService`).

## Results (Q2 + Q3)

### Dims × quantization (numCandidates 200, the current app setting)

| Dims | Quantization | recall@10 | MRR | page-hit@10 (n=28) | exact-search recall@10 at these dims¹ | Hot RAM at full scale² | mongot disk at full scale³ | p95 ms (sample)⁴ |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1536 | none (today) | **0.988** | 0.972 | 0.857 | 1.000 | **4.99 GB** | 4.99 GB | 7.6 |
| 1536 | scalar (int8) | 0.978 | **0.983** | 0.857 | 1.000 | 1.28 GB | 6.24 GB | 7.5 |
| 1536 | binary (1-bit + rescore) | 0.967 | 0.955 | 0.821 | 1.000 | **0.19 GB** | 5.15 GB | 6.0 |
| 1024 | none | 0.898 | 0.915 | 0.821 | 0.901 | 3.34 GB | 3.34 GB | 6.5 |
| 1024 | scalar | 0.896 | 0.932 | 0.821 | 0.901 | 0.86 GB | 4.17 GB | 6.0 |
| 768 | none | 0.848 | 0.854 | 0.821 | 0.853 | 2.51 GB | 2.51 GB | 5.3 |
| 768 | scalar | 0.851 | 0.868 | 0.821 | 0.853 | 0.65 GB | 3.13 GB | 5.1 |
| 768 | binary | 0.837 | 0.864 | 0.786 | 0.853 | 0.12 GB | 2.60 GB | 4.5 |
| 512 | none | 0.778 | 0.836 | 0.786 | 0.783 | 1.69 GB | 1.69 GB | 3.9 |
| 512 | scalar | 0.779 | 0.838 | 0.750 | 0.783 | 0.45 GB | 2.11 GB | 3.7 |
| 512 | binary | 0.766 | 0.843 | 0.714 | 0.783 | 0.09 GB | 1.75 GB | 3.7 |
| 256 | none | 0.620 | 0.707 | 0.821 | 0.625 | 0.86 GB | 0.86 GB | 3.8 |
| 256 | scalar | 0.624 | 0.691 | 0.821 | 0.625 | 0.24 GB | 1.07 GB | 3.8 |

¹ Brute-force cosine over the truncated vectors, so no ANN or quantization effect. **Almost all the loss at lower dims is already here.** The ANN and quantization layer adds at most about 0.02 on top.
² See [Extrapolation](#extrapolation-to-full-scale). This is the part of the index that must stay in page cache for traversal to run without faults: float vectors, or for quantized indexes the quantized vectors, plus the HNSW graph (about 0.03 GB).
³ Quantized indexes **also** keep the full-precision `.vec` on disk, for rescoring. Quantization saves RAM, not disk.
⁴ p95 on the 37.8k sample. It ranks the cells, but it does not predict full-scale latency.

### numCandidates sweep at 1536 dims (recall@10 / p95 ms on the sample)

| numCandidates | none | scalar | binary |
| ---: | ---: | ---: | ---: |
| 100 | 0.976 / 6.3 | 0.960 / 6.1 | 0.937 / 4.7 |
| 200 (today: `limit × 20`) | 0.989 / 7.4 | 0.976 / 7.2 | 0.966 / 5.7 |
| **400 (`limit × 40`)** | 0.994 / 9.7 | 0.980 / 9.3 | **0.982 / 7.8** |
| 800 | 0.997 / 13.8 | 0.982 / 12.2 | 0.994 / 10.8 |

- **Binary at numCandidates 400 roughly matches today's float index at numCandidates 200**, at the same latency, with about 1/26 of the hot RAM.
- Binary keeps improving as numCandidates rises. mongot rescores the binary candidates against the full-precision vectors, so recall reaches 0.994 at 800.
- Scalar levels off at about 0.98.

### Q3 answer: is quantization supported on our version?

**Yes.** mongot 1.78.0 on Atlas Local 8.3.13 accepted `"quantization": "scalar"` and `"quantization": "binary"` on a `vector` field and built both READY in about 15 s for 38k vectors. The on-disk Lucene formats confirm both modes:

- **scalar:** `Lucene99HnswScalarQuantizedVectorsFormat`; `.veq` = 516 B per vector at 512 dims (int8 + correction).
- **binary:** `Mongot01042HnswBinaryQuantizedVectorsFormat`; `.veq` ≈ 70 B per vector at 512 dims (1 bit per dim + correction).

Both formats keep the float `.vec` alongside.

## Extrapolation to full scale

All sizes are per vector. The sample's files confirm the formulas:

- **512-d float segment:** `.vec` 63.49 MB = 31,001 vectors × 2,048 B.
- **512-d scalar `.veq`:** 15.92 MB / 30,861 vectors = 516 B (= D + 4).
- **512-d binary `.veq`:** 2.15 MB / 31,001 vectors ≈ 69.5 B (≈ D/8 + 6).
- **HNSW graph (`.vex`):** the prod index has 29.8 MB for about 737k vectors, about 40 B per vector, independent of dims.

| Format | Bytes per vector (traversal) | × 808,042 | + graph | Hot set |
| --- | --- | ---: | ---: | ---: |
| float, D=1536 | 4·D = 6,144 | 4.96 GB | 0.03 GB | 4.99 GB |
| scalar, D=1536 | D + 4 = 1,540 | 1.24 GB | 0.03 GB | 1.28 GB |
| binary, D=1536 | D/8 + 6 ≈ 198 | 0.16 GB | 0.03 GB | 0.19 GB |

- The other rows of the results table use the same formulas.
- **mongot disk** = float `.vec` (4·D·N) + quantized `.veq` + graph.
- **Cross-check against today's real footprint:** prod `.vec` is 4.53 GB for about 737k vectors, which is 6,144 B per vector, as predicted.
- **Prod (654k live docs) scales by 0.81** once its deleted docs are merged away.
- **Binary rescoring** reads `numCandidates` full-precision vectors per query from `.vec`: 400 × 6 KB ≈ 2.4 MB of random reads on NVMe. These pages don't have to stay resident.

**Latency at full scale.**

- *Measured:* the warm float index at 808k serves app queries at p95 10 ms, against 7.4 ms on the 38k sample. HNSW cost grows roughly with log N.
- *Inferred, not measured:* quantized traversal uses cheaper distance operations on a hot set that fits in cache. Warm latency should therefore stay at or below today's.
- *Inferred, not measured:* the real gain is under memory pressure. A 0.19 GB (binary) or 1.28 GB (scalar) hot set per index fits in the 2–4 GB of page cache this container has. Two 5 GB float sets do not, which is what causes today's 380 ms–2 s cold tail.

**Collection storage (item 3).** On dev, `$bsonSize` averages 22,373 B per doc, of which `text` is 1,474 B. A 1536-double array costs about 1536 × (1 type byte + about 4.6 key bytes + 8) ≈ 20.9 KB. A packed float32 binData vector costs 6,144 + 3 B.

| Collection | Data today | After binData float32 | Calculation |
| --- | ---: | ---: | --- |
| `starwars-dev.search.chunks` | 18.1 GB | ≈ 6.6 GB | 808k × (22.4 − 14.2) KB |
| `starwars-prod.search.chunks` | 14.6 GB | ≈ 5.3 GB | 654k × same saving |

- On-disk compressed sizes shrink in proportion. Prod's 25 GB on-disk size also carries fragmentation that a `compact` after the conversion would reclaim.
- The sample collection used binData for every variant: 18.1 KB per doc for five vectors (4,096 floats in total) plus metadata.

## Q4: Re-embed cost (in case dims ever change)

We don't recommend this; the cost is given here for completeness.

**Corpus size**

| Input | Value |
| --- | --- |
| Σ `text` length | **1,182,491,558 chars** over 808,145 chunks (aggregation, 2026-11-29) |
| Title/heading prefix added at embed time (`"{title} — {heading}: "`) | ≈ +40 chars per chunk → ≈ 1.215 B chars |
| Measured chars per token (150 sampled embed inputs) | **3.32** (the markdown links are token-dense) |
| Estimated tokens | ≈ **366 M** |

**Cost**

| Path | Price (`text-embedding-3-small`) | Cost |
| --- | --- | ---: |
| Sync `/v1/embeddings` (existing `EmbedBatchedAsync`, 96 inputs per request) | $0.02 / 1M tokens | **≈ $7.30** |
| Batch API (50% off, ≤ 24 h turnaround, needs the two-phase job plumbing ADR-012 deferred) | $0.01 / 1M tokens | **≈ $3.70** |

- The sync path is throttled by the account's tokens-per-minute limit: hours, not minutes.
- Cost is not the blocker. The recall loss above is.

## Zero-downtime switch plan

### A. Binary quantization (no re-embed)

1. Add `Settings.ChunksVectorIndexName` (default `chunks_vector_index`), and `Settings.EmbeddingQuantization` (`none`/`scalar`/`binary`) for `CreateVectorIndexAsync`. Use the name setting in `SemanticSearchService`, and replace `numCandidates = limit × 20` with a `Settings.VectorNumCandidatesMultiplier` (40 for binary).
2. Create `chunks_vector_index_bq` next to the old index, with the same fields plus `"quantization": "binary"`.
   - Disk: about 5.2 GB more per database while both exist. RAM: the build is transient, and the new hot set is small.
   - Build dev first, then prod in a quiet window. Don't build both at once.
   - mongot's journal also has `stagedVectorIndexes`, so an in-place `updateSearchIndex` should keep the old index serving until the new one is READY. That is untested on Community; the side-by-side route is the safe one.
3. When the new index is READY, rerun this study's measurement on the full index: same 89 queries, both indexes, exact-search ground truth on a sampled subset. **Gate:** recall@10 ≥ 0.97 and p95 ≤ today's.
4. Flip `ChunksVectorIndexName` via config and restart the API/Admin. Watch the `SemanticSearch` logs and the golden-set eval (spec 046).
5. Drop the old `chunks_vector_index`. Optionally rename back later, using the same create, flip, drop steps.

### B. binData float32 storage (no re-embed)

1. **Code:** mark `ArticleChunk.Embedding` with the driver's binary-vector serialization (MongoDB.Driver 3.14.1 supports `BinaryVectorFloat32` / `[BinaryVector(BinaryVectorDataType.Float32)]`). Pass `queryVector` as a float array or a binData vector. Before switching, audit every full-document `ArticleChunk` read:
   - Runtime readers project `embedding` out (`SemanticSearchService`, the Holocron re-fetch). Only the writer and the integration tests touch it.
   - The deserializer must accept both shapes during the backfill, or the backfill must finish before readers deploy.
2. **Write path:** deploy so new chunks (Phase 4 / the 05:00 chunking job) are written as binData.
3. **Backfill:** convert existing docs client-side, throttled, `_id`-ranged, idempotent. Filter on `{embedding: {$type: "array"}}` and `$set` the binData of the same floats.
   - The values don't change, so the vector index stays valid and queryable. mongot re-ingests each updated doc via its change stream; the throttling keeps that cheap.
4. **Compact:** run `compact` on `search.chunks` to give the disk space back (prod's 25 GB on disk especially).

### C. If dims ever do change (not recommended)

1. Add an `embedding_{d}` field and a new index.
2. Backfill through the Batch API.
3. Send `dimensions` at query time. This means changing `HostingExtensions` to pass `EmbeddingGenerationOptions.Dimensions = Settings.EmbeddingDimensions`, which reverses ADR-012's "not sent" rule and needs an ADR amendment.
4. Flip the index-name setting, then drop the old field and index.

## Q5: Code touch-points (for the implementation issue)

| File | Change |
| --- | --- |
| `src/StarWarsData.Models/Settings.cs` | `EmbeddingQuantization`, `ChunksVectorIndexName`, `VectorNumCandidatesMultiplier`. `EmbeddingDimensions` stays 1536. |
| `src/StarWarsData.Services/Search/ArticleChunkingService.cs` (`CreateVectorIndexAsync`) | Add `quantization` to the vector field; use the name setting. |
| `src/StarWarsData.Services/Search/SemanticSearchService.cs` (`SearchByVectorAsync`) | Index name and numCandidates from settings. Every caller benefits: `/search`, `semantic_search`, `MapService`, and `HolocronAgent` (`HolocronVectorChunks` × 3 = limit 15). |
| `src/StarWarsData.Models/Search/ArticleChunk.cs` | binData vector serialization (plan B). |
| `src/StarWarsData.Services/HostingExtensions.cs` | No change unless dims change (plan C). |
| AppHost / Unraid compose | Bind `/mnt/cache/appdata/...` directly instead of `/mnt/user/appdata/...` (item 4). |
| ADR-012 | A one-line amendment noting quantization is a setting. ADR-012's "Embeddings" row stays "Unchanged". |

## Caveats

- **Sample size.** recall was measured on a 37.8k sample; HNSW recall at 808k is usually a little lower at the same `numCandidates`. That is why the switch plan has a full-index gate (A3) before the flip, and why we recommend `limit × 40`.
- **page-hit@10** uses only 28 queries and is noisy. For example, at 256 dims it ties 1536-binary even though recall@10 is far lower. Treat recall@10 and MRR as the primary metrics.
- **Latency** is LAN round-trip time measured from a WSL client, so absolute values include the network hop. Compare cells with each other, not with server-side timings.
- **The FUSE mount finding (item 4)** is from inspection only. Its latency effect was not measured.

## Cost and cleanup

- **OpenAI spend:** 284,625 embedding tokens (89 queries × 5 dimension settings, plus 150 chunks × 4 for the Matryoshka and drift checks) × $0.02/1M ≈ **$0.006**, against a $3 budget.
- **Writes:** only to `starwars-dev`, and only to `search.chunks_dimtest` and its 13 `dt_*` search indexes. Nothing was written to `starwars-prod`, and `search.chunks` and `chunks_vector_index` were not modified.
- **Cleanup (2026-11-29):** all 13 `dt_*` search indexes were dropped and `search.chunks_dimtest` was dropped.
  - `getCollectionNames()` shows no `*dimtest*` collection.
  - The mongot data dir and `configJournal.json` again list only the two original `chunks_vector_index` entries (prod and dev).
  - Container memory went back to 12.1 GiB.
