using System;
using System.Threading;

namespace PokeTray.Interop;

/// <summary>
/// Keeps PokéTray to one instance per Windows session.
///
/// The first instance owns a named mutex and listens on a named event. A second launch sees the
/// mutex already exists, sets the event (the running instance then opens its tray) and exits before
/// it touches the session folders, tray.json or the keyboard/mouse hooks.
/// Test/tool runs (--full-test, --generate-icon) do not use this, so they can run beside the app.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private RegisteredWaitHandle? _wait;
    private bool _disposed;

    /// <summary>True when this process is the first (and therefore the only) instance.</summary>
    public bool IsFirst { get; }

    public SingleInstance(string id = "PokeTray")
    {
        // "Local\" = per Windows logon session, so other users on the same PC are unaffected.
        _mutex = new Mutex(initiallyOwned: true, $@"Local\{id}.instance", out bool createdNew);
        IsFirst = createdNew;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{id}.activate");
    }

    /// <summary>First instance: run <paramref name="onActivate"/> (on a thread-pool thread) each time another launch asks.</summary>
    public void ListenForActivation(Action onActivate)
    {
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>Second launch: ask the running instance to show itself.</summary>
    public void SignalFirstInstance() => _activate.Set();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wait?.Unregister(null);
        if (IsFirst)
        {
            try { _mutex.ReleaseMutex(); } catch { /* released by the OS on exit anyway */ }
        }
        _mutex.Dispose();
        _activate.Dispose();
    }
}
