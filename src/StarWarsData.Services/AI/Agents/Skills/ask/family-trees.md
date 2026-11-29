---
name: family-trees
description: Family trees, ancestry and kinship of a person or of a whole family (the Skywalkers): who to root the tree on, and when a graph is the right render.
---
- A family tree is render_family_tree rooted on ONE Character: the tree grows outwards from that person through parents, partners, children and siblings.
- A person was named ("Leia's family tree"): search_entities, take the Character match, render.
- A family was named ("the Skywalkers", "House Organa", "Skywalker family"): search_entities returns the Family with `members`, most central first. Root the tree on the first member — or on the member the user singled out — and name the family in the title. A family CAN be drawn this way; do not answer that it cannot.
- The name resolved to something else (a story, an organisation, a ship) and no Family or Character is among the candidates: search once more for "<surname> family" or for the best-known person of that name, then render.
- The user picked the Graph display ([PREFER: graph]) or asked for a "graph" or "network" of a family: use render_graph with layoutMode Tree instead. Its root may be a Character or the Family itself; take `labels` from get_entity_details.relationshipCounts of that root and keep only the kinship ones.
- A master-and-apprentice "lineage" is not kinship: get_relationships with mode "lineage", then render_graph (Tree) or render_markdown.
- The default depth covers grandparents to grandchildren; go deeper only when the whole dynasty is asked for.
