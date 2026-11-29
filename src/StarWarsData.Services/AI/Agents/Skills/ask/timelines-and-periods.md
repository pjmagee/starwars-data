---
name: timelines-and-periods
description: Questions about time: a timeline, what or who existed in a year or era, the rise and fall of something, counts per year; turning a named period into years.
---
- A browsable chronology ("timeline of the Clone Wars", "show me battles between X and Y"): render_timeline with categories (entity types) and the year range. It loads the events itself.
- What or who existed, lived, was fought or was released in a year or period: find_entities_by_year, with `semantic` saying what the date means; then render_data_table (many rows) or render_markdown.
- A period given by name (a war, an era, a reign) instead of years: resolve it with search_entities — the match carries its start and end years. Use those; do not rely on remembered dates.
- "Rise and fall", "history" or "lifecycle" of one entity: search_entities, then get_entity_details and present its `timeline` (the dated lifecycle) in order. Add semantic_search only for the why.
- "How many per year / decade": count_by_year_range, plus `semantic` for deaths, births, releases; then render_chart (Line or Bar). If the first attempt is empty, the result lists the dated events that exist for that type.
- State of the galaxy in one year (who controlled what): get_galaxy_year.
