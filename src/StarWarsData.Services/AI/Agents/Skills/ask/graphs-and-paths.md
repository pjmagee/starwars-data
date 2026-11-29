---
name: graphs-and-paths
description: Relationship graphs, networks and hierarchies, and how two entities are connected — including constrained paths (only through characters, not via a government).
---
Graph around one entity ("network of …", "hierarchy of …", "who is connected to …"):
1. search_entities for the root. Any entity type can be a root.
2. get_relationships(entityId = rootId): `labelCounts` are the labels that exist on the root, and the neighbours it returns are the names the graph will show.
3. render_graph with only the labels from that list the question is about (usually two to five; each extra label widens the graph at every hop). layoutMode Tree for hierarchies and successions, Force for networks. Write `mobileSummary` from the neighbours you read — real names and counts — because on a phone the summary is shown instead of the graph.

How two entities connect ("path", "connection", "link between A and B"):
1. search_entities with both names in one call.
2. get_relationships(entityId = A, mode = "path", targetEntityId = B).
3. render_path with the returned `path` steps unchanged.

A constrained path ("through characters only", "by family ties", "not via a government"):
- Put the constraint in the same path call: `viaType` (for example "Character") and / or `labels`.
- `constraintMet: false` means no such path exists within four hops, and `path` is the unconstrained one. Still render it with render_path, and say in the title and summary that no path meeting the constraint was found and which entity it passes through instead. Never present it as meeting the constraint, and do not swap the visual for prose.

A chain along one relationship (masters of X, successors of Y): get_relationships with mode "lineage" and that one label.

The graph loads its own nodes and edges from what you pass: after the render call the answer is complete. Do not add a markdown recap of it.
