---
name: comparisons
description: Comparing two or more entities (X vs Y, Canon vs Legends versions): gathering both sides in two calls and choosing the render.
---
- Resolve every entity in ONE search_entities call, then read them in ONE get_entity_details call with all the ids.
- Two or three entities side by side with no particular angle: render_infobox with their pageIds — the cards show the infobox fields. Nothing else is needed.
- A comparison on specific points (who was older, which war lasted longer, what they have in common): render_data_table with one column per entity and one row per point, or render_markdown when it needs explaining. Use only fields present in the results and write "not recorded" for gaps.
- Comparing amounts (relationships, battles, members): `relationshipCounts` per entity, or one count_entities call per scope; then render_chart (Bar, or Radar for several shared axes).
- Canon and Legends versions of the same thing: a search_entities call with continuity "Both" returns both pages. Label every value with its continuity.
