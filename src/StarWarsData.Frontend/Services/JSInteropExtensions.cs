using Microsoft.JSInterop;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Result of a guarded JS interop call that returns a value. <see cref="Succeeded"/> is
/// <c>false</c> when the call could not complete because the circuit / JS module was torn
/// down — callers must decide explicitly what a missing value means for them.
/// </summary>
public readonly record struct JSInvokeResult<T>(bool Succeeded, T? Value)
{
    public static JSInvokeResult<T> Failed => new(false, default);
}

/// <summary>
/// Guarded JS interop helpers (satisfies the .NET 11 <c>BL0016</c> analyzer in one place
/// instead of a try/catch at every call site).
/// <para>
/// Only <em>teardown</em> failures are swallowed: <see cref="JSDisconnectedException"/>
/// (the SignalR circuit is gone), <see cref="OperationCanceledException"/> /
/// <see cref="TaskCanceledException"/> (the call was cancelled or timed out while the
/// circuit was shutting down) and <see cref="ObjectDisposedException"/> (the
/// <see cref="IJSObjectReference"/> was disposed mid-flight). None of these are actionable
/// — the UI that issued the call no longer exists.
/// </para>
/// <para>
/// <see cref="JSException"/> (a genuine bug in the JS side) is deliberately NOT swallowed:
/// it propagates exactly as it did before so it keeps surfacing through the component's
/// error boundary and the framework's circuit logging rather than being silently hidden.
/// </para>
/// </summary>
public static class JSInteropExtensions
{
    /// <summary>Invokes a void JS function; returns <c>false</c> if the circuit/module was torn down.</summary>
    public static async ValueTask<bool> TryInvokeVoidAsync(this IJSRuntime js, string identifier, params object?[]? args)
    {
        try
        {
            await js.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (IsTeardown(ex))
        {
            return false;
        }
    }

    /// <summary>Invokes a void JS module export; returns <c>false</c> if the circuit/module was torn down.</summary>
    public static async ValueTask<bool> TryInvokeVoidAsync(this IJSObjectReference module, string identifier, params object?[]? args)
    {
        try
        {
            await module.InvokeVoidAsync(identifier, args);
            return true;
        }
        catch (Exception ex) when (IsTeardown(ex))
        {
            return false;
        }
    }

    /// <summary>Invokes a JS function returning <typeparamref name="T"/>; check <see cref="JSInvokeResult{T}.Succeeded"/>.</summary>
    public static async ValueTask<JSInvokeResult<T>> TryInvokeAsync<T>(this IJSRuntime js, string identifier, params object?[]? args)
    {
        try
        {
            return new(true, await js.InvokeAsync<T>(identifier, args));
        }
        catch (Exception ex) when (IsTeardown(ex))
        {
            return JSInvokeResult<T>.Failed;
        }
    }

    /// <summary>Invokes a JS module export returning <typeparamref name="T"/>; check <see cref="JSInvokeResult{T}.Succeeded"/>.</summary>
    public static async ValueTask<JSInvokeResult<T>> TryInvokeAsync<T>(this IJSObjectReference module, string identifier, params object?[]? args)
    {
        try
        {
            return new(true, await module.InvokeAsync<T>(identifier, args));
        }
        catch (Exception ex) when (IsTeardown(ex))
        {
            return JSInvokeResult<T>.Failed;
        }
    }

    /// <summary>True for the exception types that mean "the circuit / JS object is gone".</summary>
    public static bool IsTeardown(Exception ex) => ex is JSDisconnectedException or OperationCanceledException or ObjectDisposedException;
}
