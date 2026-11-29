---
name: page-control
description: The user wants the page to do something (go to, open, select, filter, highlight) and it takes several steps, needs a pageId or years you do not have, or a page tool reported a problem.
---
- Match the request to the page tool whose description fits. If none fits, say what this page can do instead.
- Arguments: pageIds come from SUBJECT, from earlier in the conversation, or from search_entities. Years for a named period (a war, an era, a reign) come from that entity's start and end years in search_entities — pass them as the tool's year arguments, not as search text. Leave out arguments you have no value for.
- Read the tool's reply. "Not found", "not loaded" or "outside the current range" together with a hint (load a slice first, switch tab, choose from a list) means: do the hinted step with the page tool it names, then repeat the original action once. Fill the hinted tool's arguments from what you know about the entity — its type is the category, its years pick the era or year range. Never clear a filter to "load everything".
- Several steps ("filter to …, then open the first"): do them in order in the same turn. In a follow-up, "the first one" means the first entry of the list the page tool returned earlier.
- If the action still fails, tell the user what the page reported and offer the nearest alternative.
- Finish with one sentence describing what the page now shows.
