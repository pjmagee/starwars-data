using Microsoft.JSInterop;
using StarWarsData.Models.Entities;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Service for managing application-wide content filters: continuity (Canon/Legends) and realm (Star Wars/Real world).
/// Filter state is persisted in sessionStorage so it survives page refreshes within the same browser tab.
/// </summary>
/// <remarks>
/// <see cref="LoadFromStorageAsync"/> is awaited by <c>Routes.razor</c> before the router renders, so
/// the header switches and every page initialise with the stored selection (issue #56). The app
/// renders with <c>prerender: false</c>, so JS interop is available in <c>OnInitializedAsync</c>.
/// </remarks>
public class GlobalFilterService(IJSRuntime js)
{
    internal const string ContinuityKey = "sw-filter-continuity";
    internal const string RealmKey = "sw-filter-realm";

    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(3);

    private Continuity? _selectedContinuity = Continuity.Canon; // default Canon only (Legends OFF)
    private Realm? _selectedRealm = Realm.Starwars;
    private Task? _loadTask;

    public Continuity? SelectedContinuity => _selectedContinuity;
    public Realm? SelectedRealm => _selectedRealm;

    public event Action? OnChange;

    /// <summary>
    /// Load persisted filter state from sessionStorage once per circuit. Concurrent and repeated
    /// callers share the same load. Raises <see cref="OnChange"/> if the stored state differs
    /// from the defaults. Never throws: on any interop failure the defaults are kept.
    /// </summary>
    public Task LoadFromStorageAsync() => _loadTask ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(LoadTimeout);
            var continuity = await js.InvokeAsync<string?>("sessionStorage.getItem", cts.Token, ContinuityKey);
            var realm = await js.InvokeAsync<string?>("sessionStorage.getItem", cts.Token, RealmKey);

            var changed = false;

            if (TryParseStored<Continuity>(continuity, out var c) && c != _selectedContinuity)
            {
                _selectedContinuity = c;
                changed = true;
            }

            if (TryParseStored<Realm>(realm, out var r) && r != _selectedRealm)
            {
                _selectedRealm = r;
                changed = true;
            }

            if (changed)
                OnChange?.Invoke();
        }
        catch
        {
            // JS unavailable, circuit gone or timed out: keep the defaults.
        }
    }

    /// <summary>
    /// Parses a value written by <see cref="PersistAsync"/>: an enum name, or <c>""</c> for "both"
    /// (<c>null</c>). Returns <c>false</c> when nothing is stored or the value is not recognised,
    /// so the caller keeps its default instead of silently widening to "both".
    /// </summary>
    internal static bool TryParseStored<TEnum>(string? stored, out TEnum? value)
        where TEnum : struct, Enum
    {
        value = null;
        if (stored is null)
            return false;
        if (stored.Length == 0)
            return true;
        if (Enum.TryParse<TEnum>(stored, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    public void SetContinuity(Continuity? continuity)
    {
        if (_selectedContinuity != continuity)
        {
            _selectedContinuity = continuity;
            PersistAsync();
            OnChange?.Invoke();
        }
    }

    public void SetRealm(Realm? realm)
    {
        if (_selectedRealm != realm)
        {
            _selectedRealm = realm;
            PersistAsync();
            OnChange?.Invoke();
        }
    }

    public string? GetContinuityQueryParam() => _selectedContinuity?.ToString();

    public string? GetRealmQueryParam() => _selectedRealm?.ToString();

    private async void PersistAsync()
    {
        try
        {
            await js.InvokeVoidAsync("sessionStorage.setItem", ContinuityKey, _selectedContinuity?.ToString() ?? "");
            await js.InvokeVoidAsync("sessionStorage.setItem", RealmKey, _selectedRealm?.ToString() ?? "");
        }
        catch { }
    }
}
