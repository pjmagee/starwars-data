---
name: raw-pages-fallback
description: The knowledge-graph tools returned nothing for a fact an article infobox would plausibly state: using search_pages / get_page as the fallback.
---
- Use this only after a knowledge-graph tool came back empty or without the field. It is never the first call.
- search_pages finds raw infobox pages by title, by a field value, or by a link they contain; get_page returns the infobox rows of one page.
- Take the infobox type from the entity's type when you know it. An empty search returns the infobox types and field labels that exist — pick from those rather than guessing again.
- Treat the result like any other tool result: cite its pageIds and wikiUrl.
- The page adds its own notice that raw infobox text was used. Do not write one yourself.
- If raw pages have nothing either, say plainly that the site does not hold that information.
