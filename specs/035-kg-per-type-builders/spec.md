# Design-035: Knowledge Graph — Per-Type Node Builders

> Renumbered from Design-007 on 2026-05-18 (resolved a duplicate-number collision).

**Status:** Implemented (2026-04-26); verified still in place 2026-05-18. Every `KgNodeTypes` constant has its own `INodeBuilder` under `NodeBuilders/Types/` (70 builder files as of 2026-05-18 — grown from the 45 listed below as new node types were added). `InfoboxGraphService` remains the coordinator with an explicit registry (`RegisterAllBuilders`, `_builders.GetValueOrDefault(...)`) — no monolithic generic loop, no reflection. Type-specific extraction logic (per-type-specific behaviour beyond the shared field loop) lands incrementally per builder.
**Date:** 2026-04-06 (proposal); 2026-04-26 (full decomposition landed)
**Companion docs:** [002-ai-agent-toolkits.md](../../eng/adr/002-ai-agent-toolkits.md)

## Problem

`InfoboxGraphService` is a single monolithic class (~500 LOC) that processes every infobox template type through one generic extraction loop. The loop classifies each field as temporal, scalar property, or relationship edge using `FieldSemantics` and `TemplateFields` — but applies the same logic regardless of node type.

This breaks down when different node types need **type-specific extraction behaviour**:

- **TradeRoute** nodes need ordered waypoint sequences preserved as `pageId` lists (the generic loop loses ordering when creating edges).
- **System** nodes have orbital body relationships (`orbited_by`) where the infobox distinguishes planets, moons, asteroids, and space stations — but the generic loop collapses them into edges without preserving the hierarchical structure.
- **Character** nodes have complex lifecycle chains (born → trained → fought → died) that could benefit from type-specific temporal facet assembly.
- **Government** nodes have institutional lifecycle transitions (established → reorganized → fragmented → restored → dissolved) that require careful facet ordering — currently handled generically by `AssignFacetOrder`.
- **Battle** nodes have belligerent/commander relationships that are side-specific (attacker vs defender) — the generic loop loses the grouping.

Each time we need type-specific behaviour, we add `if (type == KgNodeTypes.X)` branches inside the generic loop. This is unsustainable — the service grows, the branches interact, and the generic path becomes increasingly polluted with special cases.

## Current special cases (as of 2026-04-06)

| Type | Special case | Location |
| --- | --- | --- |
| TradeRoute | Store ordered `{field}Ids` properties alongside edges | `InfoboxGraphService.cs` — `type == KgNodeTypes.TradeRoute` block |

This list will grow as more type-specific requirements emerge (e.g. the temporal galaxy map work in `006-galaxy-map-timeline-mode.md` which needs destruction events on CelestialBody nodes).

## Proposal

Replace the monolithic extraction loop with a **per-type builder pattern**:

```
INodeBuilder
  ├── DefaultNodeBuilder        (current generic logic — fallback for types without a custom builder)
  ├── TradeRouteNodeBuilder     (ordered waypoint sequences, junction resolution)
  ├── SystemNodeBuilder         (orbital hierarchy, star classification)
  ├── GovernmentNodeBuilder     (institutional lifecycle assembly)
  ├── BattleNodeBuilder         (belligerent grouping, outcome parsing)
  ├── CharacterNodeBuilder      (lifecycle chain, title/rank progression)
  └── ...
```

Each builder:
1. Receives the raw infobox data, page metadata, and the `InfoboxDefinitionRegistry` definition for its template
2. Produces a `GraphNode` (with properties and temporal facets) and a `List<RelationshipEdge>`
3. Has full control over how fields are classified and what properties/edges are emitted
4. Can add type-specific properties (like `TradeRoute.Other objectsIds`) without polluting the generic path

`InfoboxGraphService` becomes a coordinator:
1. Iterates pages
2. Resolves the template type
3. Dispatches to the appropriate builder (or `DefaultNodeBuilder` if none registered)
4. Collects nodes + edges
5. Runs the existing post-processing (edge dedup, target type resolution, reverse labels, lineage computation)

### Registration

Builders register via a dictionary keyed by node type:

```csharp
Dictionary<string, INodeBuilder> _builders = new()
{
    [KgNodeTypes.TradeRoute] = new TradeRouteNodeBuilder(),
    [KgNodeTypes.Government] = new GovernmentNodeBuilder(),
    // ...
};

INodeBuilder _default = new DefaultNodeBuilder();
```

`DefaultNodeBuilder` contains the current generic loop logic — existing behaviour for all types that don't have a custom builder. No existing behaviour changes unless a custom builder is explicitly added.

### Migration path

1. Extract the current generic loop into `DefaultNodeBuilder` — pure move, no behaviour change
2. Extract `TradeRouteNodeBuilder` from the current `if (type == KgNodeTypes.TradeRoute)` patch
3. Add new builders incrementally as type-specific requirements arise
4. Each builder is independently testable

## Complexity

Medium. The generic loop is self-contained and well-understood. The refactor is mostly a structural move — the classification logic (`FieldSemantics`, `TemplateFields`, `InfoboxDefinitionRegistry`) stays unchanged. The builders consume the same inputs and produce the same outputs.

The risk is in edge cases where the generic loop's ordering matters (e.g. temporal facet assignment happening after all fields are processed). Each builder needs to replicate or call the shared temporal assembly. A `NodeBuilderBase` base class with `AssignFacetOrder`, `ComputeEnvelope`, etc. as protected methods would handle this.

## Not in scope

- Changing the ETL pipeline phases or their ordering
- Changing the `GraphNode` or `RelationshipEdge` models
- Changing `FieldSemantics` or `TemplateFields` — these remain the field-level metadata, consumed by builders
- Adding new node types or template mappings

## Implementation (2026-04-26)

Landed on branch `refactor/kg-per-type-node-builders`. Pure structural move — no behaviour change. The brittle monolithic generic loop in the original `InfoboxGraphService.BuildGraphAsync` is gone; per-page extraction is now dispatched through an explicit per-type registry.

### Layout

| File | Role |
| --- | --- |
| `NodeBuilders/INodeBuilder.cs` | Builder contract: `NodeType` + `Build(NodeBuilderContext)` |
| `NodeBuilders/NodeBuilderContext.cs` | Per-page input record (PageId, infobox data items, definition, lookups) |
| `NodeBuilders/NodeBuilderResult.cs` | `(GraphNode, IReadOnlyList<RelationshipEdge>)` output |
| `NodeBuilders/NodeBuilderBase.cs` | Default `Build()` (shared field loop) + protected helpers (temporal parsing, link resolution, primary-link extraction, facet ordering, label normalisation) + `OnRelationshipExtracted` and `OnFinalize` virtual hooks |
| `NodeBuilders/Types/<X>NodeBuilder.cs` | One file per `KgNodeTypes` constant — 44 type-specific builders + `UnknownNodeBuilder` (fallback) |
| `KnowledgeGraph/InfoboxGraphService.cs` | Coordinator: page iteration, builder dispatch, post-processing (edge filtering, dedup, lineage closures, indexes, bidir view, label registry). 0 monolithic logic remaining |

### Registered builders (45 total)

```text
People         Character, Person, Family, Species
Geography      CelestialBody, Location, City, Structure, System, Sector, Region, Nebula
Politics       Government, Organization, Military
Events         Battle, War, Campaign, Mission, Duel, Election, Event, Treaty, Era, Year
Vehicles       Starship, StarshipClass, SpaceStation, Vehicle, AirVehicle, GroundVehicle, TradeRoute
Things         Weapon, Lightsaber, Device, Artifact, Droid
Qualifier      TitleOrPosition, ForcePower, LightsaberForm
Media          Book, Movie, Comic, Game
Fallback       Unknown
```

### Dispatch

`InfoboxGraphService` constructor calls `RegisterAllBuilders()` which hand-lists every builder — explicit, no reflection. Per-page dispatch is one line:

```csharp
var builder = _builders.GetValueOrDefault(context.Type, _unknownBuilder);
var result = builder.Build(context);
```

Pages whose template type isn't a recognised `KgNodeTypes` constant fall back to `UnknownNodeBuilder`, which behaves identically to the generic field loop in the base.

### Type-specific behaviour today

Only `TradeRouteNodeBuilder` overrides `OnRelationshipExtracted` to emit ordered `{label}Ids` waypoint sequences. Every other type currently inherits the base `Build()` unchanged. Specific behaviour for the design's identified types (Battle belligerent grouping, Government institutional lifecycle, System orbital hierarchy, CelestialBody destruction events, Character lifecycle chain) lands incrementally — the per-type files give each one a stable home for that work without disturbing siblings.

### How to add type-specific behaviour to a builder

1. Pick the `<Type>NodeBuilder.cs` file.
2. Override one of the protected virtual hooks:
   - `OnRelationshipExtracted` — runs after primary-link extraction for each relationship field. Use this to emit additional type-specific properties (the TradeRoute waypoint pattern).
   - `OnFinalize` — runs after the node + edges are fully assembled. Use this to mutate either before they're handed to the coordinator.
   - Override `Build` outright if the generic field loop is wrong for this type. Rare.
3. No registration change needed — the constructor already wires every type.

### Link resolution and continuity (issue #51, 2026-11-29)

Every relationship edge resolves its target through `NodeBuilderBase.ResolveLinkTarget(href, content, ctx)`. Builders that resolve links themselves (e.g. `TradeRouteNodeBuilder` waypoint ids) MUST call the same overload so they get the same rule.

1. **Lookup order:** the exact href, then the page title decoded from the href (`TitleFromWikiHref`), then the link text as a title. The link text drops the `/Legends` suffix (`[[Luke Skywalker/Legends|Luke Skywalker]]`), so trying it before the href resolved every Legends link to the Canon page.
2. **URL encoding:** `raw.pages.wikiUrl` stores sub-page slashes as `%2F`, while infobox hrefs keep them literal. The coordinator registers the decoded URL as well as the stored one.
3. **Continuity twins:** `ContinuityTwins` pairs each Legends page `X/Legends` with the Canon page `X`. A Legends source that still resolves to a Canon page is re-targeted to its `/Legends` twin, and a Canon source pointing at a `/Legends` page goes to the Canon twin. A target with no twin is a genuine cross-continuity link and is kept.

Measured on starwars-dev after the fix: Legends→Canon edges went from 27.46% to 0.04% (163,284 to 226, none of which has a twin).

### Shared link rule outside Phase 5 (issue #57, 2026-11-29)

The lookup order and URL-decoding rule above live in `NodeBuilders/WikiLinkLookup.cs` (`Register`, `Resolve`, `TitleFromHref`, `UrlForms`, `HrefPattern`). `NodeBuilderBase.ResolveLinkTarget` and `InfoboxGraphService.BuildLookupsAsync` delegate to it, and every other href → page lookup MUST use it rather than matching `wikiUrl` directly:

- **Phase 6 character timelines** (`CharacterTimelines/Workflows/CharacterLinkDiscovery.cs`, called by `PageDiscoveryExecutor`). Outgoing infobox links load the candidate pages (by stored URL, by the title decoded from the href, by link text), resolve each link with `WikiLinkLookup.Resolve`, then `ContinuityTwins.Align` to the character's continuity. Incoming links match the character's URL in both forms with an anchored regex (`HrefPattern`), so `Luke_Skywalker` no longer also matches `Luke_Skywalker/Legends` or `Luke_Skywalker_and_the_Shadows_of_Mindor`.
- **Holocron backlinks** (`HolocronContextDiscoveryExecutor`): `search.chunks.links` keep the slash literal, so the backlink query matches both `UrlForms`.

Measured on starwars-dev (read-only, discovery queries only, no LLM calls), before → after, uncapped counts:

| Character | Incoming infobox links | Outgoing infobox links |
| --- | --- | --- |
| Luke Skywalker/Legends | 0 → 426 | 48 → 79 |
| Anakin Skywalker/Legends | 0 → 539 | 16 → 57 |
| Han Solo/Legends | 0 → 242 | 12 → 29 |
| Luke Skywalker (Canon) | 177 → 161 (16 false prefix matches dropped) | 41 → 42 |
| 200 random `X/Legends` characters | 0 → 1,775 (200 → 91 with none) | 149 → 1,529 (138 → 1 with none) |
| 100 random Canon characters | 447 → 232 (every dropped match was a false prefix hit: `Nub` ← `Nubia`, `Jesse` ← `Jesse_Decker`, `Harr` ← `Harrison_Ford`) | 466 → 471 |

All outgoing pages stay in the character's continuity (Legends characters: 100% Legends after the fix). Holocron backlink chunks for Luke Skywalker/Legends: 0 → 1,744. Phase 6 caps each source at 20 pages, so the existing `timeline.characters` documents change only when Phase 6 next regenerates them.

### Place labels whose target is a vessel (issue #67, 2026-11-29)

Some fields that normally name a place name a ship or a ship class instead. 46 Yuuzhan Vong characters list the worldship class `Koros-Strohna` as their `Homeworld`. Objects have a `Location` on the Millennium Falcon, organisations have their `Headquarters` on the Lodestar, missions take `Place` on the Absolution, and food is `Found` on the Halcyon. These links resolve correctly. The problem was that one label meant both "on this planet" and "aboard this ship", so the ontology's range check flagged them, and spatial consumers (the galaxy map, citations) treated a ship as a place.

`NodeBuilders/VesselTargetRelabel.cs` is a shared rule. `NodeBuilderBase.Build` applies it to every node type, before the per-type `OnFinalize`. When the target's node type is under the ontology's `Craft` class (`OntologyCuration.AbstractClasses["Craft"]`), the rule replaces the label as follows (Design-024 Pattern A: a clean replacement that keeps `SourceFieldLabel`):

| Place label | Vessel label (reverse) |
| --- | --- |
| `homeworld` | `home_vessel` (`home_vessel_of`) |
| `located_at` | `located_aboard` (`has_aboard`) |
| `headquartered_at` | `headquartered_aboard` (`hosts_headquarters`) |
| `took_place_at` | `took_place_aboard` (`hosted_battle`) |
| `found_at` | `found_aboard` (`has_aboard`) |

A named `SpaceStation` is still a Place, so it keeps the place label. `home_vessel` was chosen over `born_aboard` because the `Homeworld` field means origin, not birthplace: birth is the separate temporal `Born` field, and its links are deliberately not turned into edges. The new labels are seeded in `FieldSemantics` (`__home_vessel`, …), with the Craft types as their declared range. `VesselTargetRelabelTests` (Unit tier) cover the rule and guard that range against drift.

Measured on starwars-dev, KG rebuild 2026-11-29: 1,183 edges were relabelled (`located_aboard` 494, `headquartered_aboard` 300, `took_place_aboard` 198, `found_aboard` 142, `home_vessel` 49). Ontology issues went from 239 to 233. Range violations went from 112 (20,525 edges) to 106 (19,402 edges). The `homeworld → StarshipClass` violation is gone, and so are `located_at`/`headquartered_at`/`took_place_at`/`found_at → IndividualShip` and `located_at → StarshipClass`. The rebuild added no new issues.

### Range-violation fixes from the ontology issue list (issues #74–#76, 2026-11-29)

These follow the same pattern as `VesselTargetRelabel`: a shared Phase 5 rule that branches on the target's (and sometimes the source's) ontology class, does a clean replacement (Design-024 Pattern A), and keeps `SourceFieldLabel`. `OntologyCuration.TypesUnder(class)` returns a class's node types, subclasses included. Every new label is seeded in `FieldSemantics` with a reverse, a category and a declared range.

**#74: ranges that were too narrow for correct data** (`FieldSemantics` only): `part_of_series` += TelevisionSeries, `belligerent` += Species, `used_by` += Species, `concurrent_with` += Event, `built_by` += Species. The Year `has_event` → Character violation was not caused by a narrow range. The Year `Events` field is a list of sentences ("Chewbacca is born"), and the multi-link fallback emitted one `has_event` per link inside them. `YearEventRelabel` (the Year builder's `OnFinalize`) keeps `has_event` only for typed Occurrence targets. Every other link becomes `event_involves`, including links to pages that are not nodes ("born", "planet").

**#75: the generic `Affiliation` field** (`AffiliationRelabel`, which runs in `NodeBuilderBase.Build` after `OnFinalize`, so the Character / Droid / StarshipClass / IndividualShip refinements still win). It covers `Affiliation` / `Affiliation(s)` edges still labelled `affiliated_with`:

| Source → target | Label | Why |
| --- | --- | --- |
| Object / Craft → Agent or Species | `used_by` | Objects and ships have a separate `Owner(s)` field (`owned_by`), so `Affiliation` on them is the wielder, pilot or user |
| Place → Agent | `owned_by` | Yoda's hut, Sturg Ganna's estate, Brotwu's |
| any → Occurrence | `involved_in_event` (`involves`) | 893 of the 955 → Event edges are *Star Wars: Hunters* cosmetics and characters affiliated with the in-universe show *Hunters of the Outer Rim*. That page is correctly typed Event: these are not mistyped game pages |
| Food → non-astronomical Place | `served_at` (`serves`) | dishes at Oga's Cantina and Dex's Diner |
| other → non-astronomical Place | `based_at` (`base_of`) | academies, cantinas and casinos people work from or attend |

The `affiliated_with` range is widened with Character, Species and CelestialBody. These are genuine allegiances: to a person (Jabba's enforcers), to a species acting politically, and to a planet, system or sector standing for its polity. The galaxy map reads planet → faction `affiliated_with`, and that edge is kept.

**#76: conflict sides and equipment.**

- **Mission `ppl1..4`:** these fields list the forces on each side. `ConflictSideEncoder` relabels targets under Craft, Group, Object or Lifeform to `forces_involved` (`deployed_in`), and keeps the side index. Links to pages that are not nodes also become `forces_involved`, because a generic article ("mercenaries", "battle droids", "starship") is a kind of force, never a specific person. Typed people and droids stay `participants`.
- **Possessive side names:** a side such as "Darth Revan's Sith Empire" or "Gault Rennow's crew" links the person. `ConflictSideEncoder.IsPossessive` detects this, and the `belligerent` edge becomes `commanded_by` with the same side index (86 edges). A person listed plainly as a side, such as a duellist, is a real belligerent, so the range declares Character/Person.
- **Equipment manufacturers:** values like "ArMek SW-7 ion cannons" hit the multi-link fallback, which linked the manufacturer. `EquipmentMakerRelabel` turns Company targets of `armed_with`, `has_engine`, `has_shielding`, `has_sensors` and `has_hyperdrive` into `component_made_by` (`made_components_for`). `SourceFieldLabel` says which part.

**Title qualifiers on labels that also accept groups.** A label whose range includes Character/Person drops TitleOrPosition, ForcePower and LightsaberForm targets as qualifier noise ("Admiral" in "Admiral Gaen Drommel"). Widening `affiliated_with` and `belligerent` to people would also have dropped group-like titles that are the whole value ("Dark Jedi", "Bounty hunters", "Emperor's Hand" as a side or affiliation). `InfoboxDefinitionRegistry.IsTitleQualifier` therefore drops a title on a label that also accepts groups only when the title sits inside a longer value (`EdgeMeta.RawValue` set). Person-only labels behave as before.

Measured on starwars-dev with one KG rebuild per commit (2026-11-29). Ontology issues went from 233 to 217 (#74), then 206 (#75), then 190 (#76). Range violations went from 106 (19,402 edges) to 90 (15,746), then 79 (9,176), then 63 (3,811). No step added an issue. `affiliated_with` → TitleOrPosition went from 102 to 71 and `belligerent` → TitleOrPosition from 101 to 47: both now hold only the whole-value group titles. Total edges went from 600,588 to 600,463 (98 more qualifiers dropped, 27 more duplicates merged). Phase 5 took 50–66 s, against 55 s on `main`. New label counts: `forces_involved` 5,504, `based_at` 1,613, `event_involves` 1,007, `involved_in_event` 977, `component_made_by` 665, `served_at` 596; `used_by` from `Affiliation` 635; `owned_by` from place affiliations 734. Tests: `KgDeclaredRangeTests`, `AffiliationRelabelTests`, `ConflictForcesAndEquipmentTests` (Unit tier).

### Remaining small range violations (2026-11-29)

Follow-up to #74–#76 for the next five entries on the prod ontology issue list (221 issues, 71 range violations). Each fix uses the same tools as the earlier ones: a widened declared range where the data is correct, and a class-based relabel or a dropped edge where it is not.

| Violation (dev edges) | Source field | Cause | Fix |
| --- | --- | --- | --- |
| `affiliated_with` → IndividualShip (168) | Character `Affiliation(s)` (133), Droid / Food / ship / weapon `Affiliation` | Crew affiliations: the FarStar's crew and droids, a diner ship's menu, a mounted cannon | `AffiliationRelabel` gets a Craft-target rule. A person or droid becomes `serves_aboard` (new label, reverse `has_crew_member`, range = the Craft types). Food becomes `served_at`, whose range now includes the Craft types. Anything else (weapon, auxiliary craft, band, droid model) becomes `located_aboard` |
| `manufactured_by` → Species (205) | `Manufacturer` on ships, weapons, droids, vehicles | Correct data: Arkanian pistols, Colicoid droidekas, Yuuzhan Vong bioships | Range += Species, as `built_by` (#74) |
| `belligerent` → CelestialBody (114) | `side1..4` on wars, battles, missions, treaties | A planet standing for its polity (Alsakan and Coruscant in the Alsakan Conflicts, "Romin tyrant government") | Range += CelestialBody, as `affiliated_with` (#75). It also clears `belligerent` → Sector (26), which is under the same AstronomicalPlace class |
| `has_participant` → Organization (57) / Species (41) | Event `Participants` | Correct data: an event's participants are often groups ("Stormtroopers", the Jedi) or a species ("Two Neimoidians") | Range += Organization, Species. It also clears `has_participant` → Religion (30), which is under Group. Because the label now accepts groups, a title that is the whole value is kept (see `IsTitleQualifier`) |

**`forces_involved` unresolved share (19.6 %).** This is not a link-resolution miss. All 390 untyped targets are real `raw.pages` entries without an infobox: generic articles such as "mercenaries", "droid", "starship" and "pirates". By the #76 rule these are generic forces. However, 111 of the 1,077 untyped edges came from a `ppl` value that also links a typed person: "Captain" in "Captain Bolvan", "youngling" in "Jedi youngling Kildo", "majordomo" in "Ogomoor, majordomo for Soergg the Hutt". In those values the untyped link is a title or role of the named person, not a force. `ConflictSideEncoder` now drops them; the person keeps `participants`. The remaining share is generic articles, which will never be nodes.

Measured on starwars-dev, one KG rebuild of `origin/main` then one of this branch (2026-11-29). Ontology issues went from 190 to 183. Range violations went from 63 (3,811 edges) to 56 (3,170 edges). No issue was added. Total edges went from 600,463 to 600,365. `forces_involved` went from 5,504 to 5,391 edges (unresolved share 19.6 % → 17.9 %). New `serves_aboard` has 165 edges; `located_aboard` went from 494 to 505 and `served_at` from 596 to 602. Tests: `AffiliationRelabelTests`, `KgDeclaredRangeTests`, `ConflictForcesAndEquipmentTests` (Unit tier).

### How to add a new node type

1. Add the constant to `KgNodeTypes`.
2. Create `NodeBuilders/Types/<X>NodeBuilder.cs` (5 lines: namespace + class + `NodeType` override).
3. Add a single `RegisterBuilder(new XNodeBuilder())` line to `RegisterAllBuilders()` in `InfoboxGraphService`.
4. No DI changes needed — builders are stateless and constructed inline.

### Verification

- Solution builds clean: `dotnet build src/StarWarsData.slnx` — 0 warnings, 0 errors.
- Unit tests pass: 67/67 (`dotnet test --project src/StarWarsData.Tests --filter "TestCategory=Unit"`).
- Integration tests pass: 62/62 (`dotnet test --project src/StarWarsData.Tests --filter "TestCategory=Integration"`).
