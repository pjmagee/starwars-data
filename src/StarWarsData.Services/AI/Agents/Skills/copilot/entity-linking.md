---
name: entity-linking
description: An answer naming many entities (an overview, a battle with its factions and commanders, a list of relatives): pairing every link with the right pageId.
---
- A link is [Name](/graph-explorer/{pageId}), where the pageId is the one the tool returned in the same object as that name.
- One pageId belongs to one entity. Never reuse the subject's pageId for a related entity, and never put an event's pageId on a faction, place or person mentioned in that event.
- A name that has no pageId of its own in the results stays plain text. If it matters, resolve it with search_entities (several names in one call) before answering.
- A tool may return the canonical name for the name the user used; link the canonical entry's pageId and keep whichever wording reads better.
- Wookieepedia links: only a wikiUrl a tool returned, and only as a secondary source.
- Link each entity once, at its first mention.
