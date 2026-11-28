# ADR-011: Filter-Aware Page Base Class

**Status:** Implemented — 2026-11-28; `src/StarWarsData.Frontend/Components/Shared/FilterAwarePage.cs`, adopted by nine pages (issue #20).
**Date:** 2026-11-28
**Decision maker:** Patrick Magee + Claude
**Related:** [ADR-009 Public Read-Only Corpus Stats Surface](009-public-readonly-corpus-stats-surface.md), [Design-041 SP-4 Page Control](../../specs/041-sp-4-page-control-agui-frontend-tools/spec.md)

## Context

Constitution Principle VII requires every content page to subscribe to `GlobalFilterService.OnChange`
and refresh when Continuity/Realm changes; Principle VIII requires Explore pages to publish a
`PageContext` and call `PageContext.Clear()` on dispose. Nine Frontend pages (Tables, Search,
GraphExplorer, KnowledgeGraph, KnowledgeGraphNodeDetail, CharacterTimelines, FamilyTrees,
GalaxyMapUnified, Ask) each copy-pasted the same scaffolding: two `@inject`s, a `+=` in
`OnInitialized`, an `async void` handler wrapping `InvokeAsync`, and a `Dispose` that clears the
context and unsubscribes.

One page (`GalaxyMapUnified`) needs async teardown (JS module disposal) and implements
`IAsyncDisposable`. When a Blazor component implements both `IDisposable` and `IAsyncDisposable`,
the renderer calls **only** `DisposeAsync`, so a base class choosing the wrong interface would
silently skip cleanup on one side.

## Decision

New content pages satisfy the filter/dispose half of Principles VII and VIII by declaring
`@inherits FilterAwarePage` instead of hand-writing the scaffolding.

`FilterAwarePage : ComponentBase, IAsyncDisposable`:

- Injects `GlobalFilterService GlobalFilterService` and `PageContextService PageContext` as
  protected properties (pages drop their own `@inject` lines for these two).
- Subscribes in `OnInitialized()`. Pages that override `OnInitialized` MUST call
  `base.OnInitialized()`; pages that override only `OnInitializedAsync` need nothing.
- Exposes `protected virtual Task OnGlobalFilterChangedAsync()` — already marshalled onto the
  renderer via `InvokeAsync`; default re-renders. Exceptions go to `DispatchExceptionAsync`
  (nearest error boundary) instead of an `async void` crash.
- `DisposeAsync` unsubscribes, calls `PageContext.Clear()` (unless the page overrides
  `ClearsPageContextOnDispose => false`), then awaits the virtual `OnDisposeAsync()` hook for
  page-specific teardown (timers, CTS, JS modules, other service subscriptions).
- Derived pages MUST NOT declare `@implements IDisposable`/`IAsyncDisposable`; put teardown in
  `OnDisposeAsync`.

The base does not handle `PageContext.Set` or `PageControl.Register` — those remain per-page
because their content is page-specific.

## Alternatives considered

- **IDisposable base** — rejected: `GalaxyMapUnified`'s `DisposeAsync` would shadow it and the
  base cleanup would never run.
- **A `<FilterSubscription OnChange=…/>` child component** — rejected: still needs per-page
  `PageContext.Clear()` and doesn't give pages a dispose hook; inheritance matches Blazor's
  `OwningComponentBase` precedent.
- **Keep copy-paste** — rejected: nine copies had already drifted (`async void` without error
  handling, conditional `_subscribed` flags, inconsistent ordering).

## Consequences

- New pages are a few lines shorter and can't forget the unsubscribe or the `Clear()`.
- Pages that never publish a context (`/ask`) must opt out of `Clear()`: Blazor disposes the old
  page after the new page's synchronous `OnInitialized` in the same render batch, so an
  unconditional clear could wipe the next page's freshly published context.
- A page can only inherit one base; a page needing another base (e.g. `OwningComponentBase`)
  would have to fall back to manual scaffolding.

## Revisit when

- A content page needs a different component base class (`OwningComponentBase`, `LayoutComponentBase`).
- `PageContextService.Clear` gains ownership semantics (clear-only-if-mine), making `ClearsPageContextOnDispose` redundant.
- Principle VII or VIII is amended so the subscription/clear behaviour changes.
