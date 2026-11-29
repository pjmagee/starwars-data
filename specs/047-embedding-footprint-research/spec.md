# Spec 047: Embedding footprint research (semantic search RAM, disk, latency)

**Status:** Implemented on dev — research complete; implementation [#61](https://github.com/pjmagee/starwars-data/issues/61), [rollout.md](rollout.md) (prod pending)
**Created:** 2026-11-29
**Issue:** [#46](https://github.com/pjmagee/starwars-data/issues/46) (follow-up from #42, owner decision point 7)
**Related:** [ADR-012](../../eng/adr/012-per-surface-openai-model-and-reasoning-effort-policy.md) (`Settings.EmbeddingModel` / `Settings.EmbeddingDimensions`), [Design-020](../020-holocron-async-pipeline/spec.md) (Holocron vector chunks)

## Problem

`search.chunks` holds about 808k chunks, each with a 1536-dim `text-embedding-3-small` vector, indexed by `chunks_vector_index` on the self-hosted MongoDB Atlas Local (Community + mongot) on the Unraid server. The same container serves `starwars-prod` and `starwars-dev`. The cost we care about is RAM, disk and query latency on modest hardware, not OpenAI spend.

## Question

Which change gives the biggest cut in vector-search RAM, disk and latency for the least recall loss and work: Matryoshka dimension truncation (1024/768/512/256), index quantization (scalar/binary), or a change to how vectors are stored?

## Scope

- Research only. The findings, measurements and recommendation are in [research.md](research.md).
- Implementation goes in a separate issue. That issue needs its own spec, and an ADR if it changes a standing rule such as ADR-012's "dimensions are not sent".

## Success criteria

- Today's footprint is measured on the live server.
- One table covers dims × quantization × recall@10 × MRR × index size × p95 latency, measured on a sampled collection and extrapolated to full scale, with the method shown.
- A re-embed cost estimate based on Σ text length.
- A zero-downtime switch plan.
- A single recommendation.
- Every experimental collection and index is dropped afterwards.
