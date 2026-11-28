using Microsoft.AspNetCore.Components;
using StarWarsData.Frontend.Services;

namespace StarWarsData.Frontend.Components.Shared;

/// <summary>
/// Base class for content pages: carries the Principle VII global-filter subscription and the
/// Principle VIII <c>PageContext.Clear()</c>-on-dispose scaffolding so pages don't copy-paste it.
/// Use with <c>@inherits FilterAwarePage</c>. See ADR-011.
/// <para>
/// Deliberately <see cref="IAsyncDisposable"/> only: when a component implements both
/// <see cref="IDisposable"/> and <see cref="IAsyncDisposable"/>, Blazor calls only
/// <c>DisposeAsync</c>, so an IDisposable base would silently skip a derived page's async cleanup
/// (or vice versa). Pages put their own teardown in <see cref="OnDisposeAsync"/> — never declare
/// <c>@implements IDisposable</c> on a derived page.
/// </para>
/// </summary>
public abstract class FilterAwarePage : ComponentBase, IAsyncDisposable
{
    [Inject]
    protected GlobalFilterService GlobalFilterService { get; set; } = null!;

    [Inject]
    protected PageContextService PageContext { get; set; } = null!;

    /// <summary>
    /// Whether disposal clears the copilot <see cref="PageContextService"/>. Pages that never
    /// publish a context (e.g. <c>/ask</c>) return <c>false</c> so their late disposal can't wipe
    /// the context the next page published during the same navigation render batch.
    /// </summary>
    protected virtual bool ClearsPageContextOnDispose => true;

    /// <summary>Subscribes to the global filter. Derived overrides MUST call <c>base.OnInitialized()</c>.</summary>
    protected override void OnInitialized() => GlobalFilterService.OnChange += HandleGlobalFilterChanged;

    /// <summary>
    /// Runs on the renderer's sync context whenever Continuity/Realm changes. Default re-renders;
    /// override to reload data. Exceptions are routed to the nearest error boundary.
    /// </summary>
    protected virtual Task OnGlobalFilterChangedAsync()
    {
        StateHasChanged();
        return Task.CompletedTask;
    }

    /// <summary>Page-specific teardown (timers, CTS, JS modules, other event subscriptions).</summary>
    protected virtual ValueTask OnDisposeAsync() => ValueTask.CompletedTask;

    private void HandleGlobalFilterChanged() =>
        _ = InvokeAsync(async () =>
        {
            try
            {
                await OnGlobalFilterChangedAsync();
            }
            catch (Exception ex)
            {
                await DispatchExceptionAsync(ex);
            }
        });

    public async ValueTask DisposeAsync()
    {
        GlobalFilterService.OnChange -= HandleGlobalFilterChanged;
        if (ClearsPageContextOnDispose)
            PageContext.Clear();
        await OnDisposeAsync();
        GC.SuppressFinalize(this);
    }
}
