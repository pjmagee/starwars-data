using Microsoft.JSInterop;
using StarWarsData.Frontend.Services;
using StarWarsData.Models.Entities;

namespace StarWarsData.Tests.Unit.Frontend;

/// <summary>
/// Issue #56: the stored sessionStorage filter must be restored on a full reload, including the
/// empty value ("both"), and must raise <see cref="GlobalFilterService.OnChange"/> exactly once.
/// </summary>
[TestClass]
[TestCategory(TestTiers.Unit)]
public class GlobalFilterServiceTests
{
    [TestMethod]
    public async Task Load_EmptyContinuity_MeansBoth()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: "", realm: "Starwars"));
        var changes = 0;
        svc.OnChange += () => changes++;

        await svc.LoadFromStorageAsync();

        Assert.IsNull(svc.SelectedContinuity);
        Assert.AreEqual(Realm.Starwars, svc.SelectedRealm);
        Assert.AreEqual(1, changes);
    }

    [TestMethod]
    public async Task Load_LegendsAndReal_Restored()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: "Legends", realm: "Real"));

        await svc.LoadFromStorageAsync();

        Assert.AreEqual(Continuity.Legends, svc.SelectedContinuity);
        Assert.AreEqual(Realm.Real, svc.SelectedRealm);
    }

    [TestMethod]
    public async Task Load_BothRealms_Restored()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: "Canon", realm: ""));

        await svc.LoadFromStorageAsync();

        Assert.AreEqual(Continuity.Canon, svc.SelectedContinuity);
        Assert.IsNull(svc.SelectedRealm);
    }

    [TestMethod]
    public async Task Load_NothingStored_KeepsDefaultsWithoutOnChange()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: null, realm: null));
        var changes = 0;
        svc.OnChange += () => changes++;

        await svc.LoadFromStorageAsync();

        Assert.AreEqual(Continuity.Canon, svc.SelectedContinuity);
        Assert.AreEqual(Realm.Starwars, svc.SelectedRealm);
        Assert.AreEqual(0, changes);
    }

    [TestMethod]
    public async Task Load_UnrecognisedValue_KeepsDefaultRatherThanWidening()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: "Bogus", realm: "42"));

        await svc.LoadFromStorageAsync();

        Assert.AreEqual(Continuity.Canon, svc.SelectedContinuity);
        Assert.AreEqual(Realm.Starwars, svc.SelectedRealm);
    }

    [TestMethod]
    public async Task Load_RunsOncePerCircuit_ConcurrentCallersShareIt()
    {
        var js = new FakeSessionStorage(continuity: "Legends", realm: "Starwars");
        var svc = new GlobalFilterService(js);

        await Task.WhenAll(svc.LoadFromStorageAsync(), svc.LoadFromStorageAsync());
        await svc.LoadFromStorageAsync();

        Assert.AreEqual(2, js.GetItemCalls, "one getItem per key, once");
    }

    [TestMethod]
    public async Task Load_JsInteropThrows_KeepsDefaults()
    {
        var svc = new GlobalFilterService(new FakeSessionStorage(continuity: "Legends", realm: "Real") { Throw = true });

        await svc.LoadFromStorageAsync();

        Assert.AreEqual(Continuity.Canon, svc.SelectedContinuity);
        Assert.AreEqual(Realm.Starwars, svc.SelectedRealm);
    }

    [TestMethod]
    public void TryParseStored_CaseInsensitive()
    {
        Assert.IsTrue(GlobalFilterService.TryParseStored<Continuity>("legends", out var c));
        Assert.AreEqual(Continuity.Legends, c);
    }

    // BL0016 targets callers of JS interop; this is the fake JS runtime itself, not a caller.
#pragma warning disable BL0016
    private sealed class FakeSessionStorage(string? continuity, string? realm) : IJSRuntime
    {
        public int GetItemCalls { get; private set; }
        public bool Throw { get; init; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => Answer<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => Answer<TValue>(identifier, args);

        private async ValueTask<TValue> Answer<TValue>(string identifier, object?[]? args)
        {
            await Task.Yield();
            if (Throw)
                throw new JSException("boom");
            if (identifier != "sessionStorage.getItem")
                return default!;
            GetItemCalls++;
            var key = (string)args![0]!;
            var value =
                key == GlobalFilterService.ContinuityKey ? continuity
                : key == GlobalFilterService.RealmKey ? realm
                : null;
            return (TValue)(object?)value!;
        }
    }
#pragma warning restore BL0016
}
