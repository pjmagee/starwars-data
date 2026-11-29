---
name: charts
description: Counts, distributions, rankings, most-common and how-many-per questions answered with a chart: which aggregation to run, what to do when the grouping does not exist, chart type and arguments.
---
1. Get the numbers with ONE aggregation call:
   - share or ranking of a type by a property or a relationship: count_entities
   - "which X has the most Y" / most connected: top_connected_entities (label = the relationship that carries Y)
   - a trend over years: count_by_year_range
   - "among the members / inhabitants / participants of X": count_entities with scopeEntityId (X's pageId) and scopeLabel
2. An empty result is not the end: its `note` and `suggestions` list the properties, relationship labels and dated events that DO exist for that type. Make one corrected call with one of them. If nothing fits the wording exactly, chart the nearest breakdown the data has and say in the title what is actually counted. Never chart numbers you did not get from a tool.
3. Chart type — the user's choice if they named one, otherwise: Bar for rankings and comparisons; Pie, Donut or Rose for shares of a whole with few categories; Line for a series over years or buckets; StackedBar when every category splits into the same sub-groups; Radar for a few entities on shared axes.
4. Arguments: category names go in `xAxisLabels` for Bar / Line / StackedBar / Radar and in `labels` for Pie / Donut / Rose — one name per value, in the same order as `series[].data`. Use the row labels the tool returned; year buckets are valid categories.
5. Keep it readable: at most 15 categories — the largest, with the rest summed into one "Other" entry.
6. `references`: the pageIds that came with the rows (the linked entity, or the row's `sources`).
7. Under a Canon or Legends site filter the counts are already that continuity only; the title may say so, and must not claim anything wider.
