using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Monstray.Interop;

/// <summary>
/// Keeps the background footprint small (Task Manager's "Memory" = private working set) without touching what the user
/// sees. Measured on a probe with the real Gengar animation: .NET's default gen0 budget (10+ MB) lets every allocation
/// land on a fresh page until the next GC, so an idle WPF app creeps to ~27 MB; with a GC every ~1 MB of allocation it
/// stays at ~8 MB, each GC taking at most ~2 ms (a frame is 50 ms).
///
/// <list type="bullet">
/// <item><see cref="PaceGen0"/>: called from Gengar's existing animation tick (no extra timer). When ~1 MB has been
/// allocated since the last check, a tiny gen0 GC runs. Skipped while the tray is open so it never lands in a genie frame.</item>
/// <item><see cref="ScheduleTrim"/>: event-driven, one-shot. After the tray closes, at start-up and when Gengar is
/// hidden, the pages that were only needed for that moment (thumbnails, Quick Look, converters) are handed back to
/// Windows. They stay in RAM on the standby list, so using them again is a cheap soft fault, not a disk read.</item>
/// </list>
/// </summary>
internal static class MemoryTrim
{
    private const long Gen0PaceBytes = 1 << 20;
    private static long _lastAllocated;
    private static DispatcherTimer? _pending;

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>A small gen0 GC once ~1 MB has been allocated on the UI thread since the last one.</summary>
    public static void PaceGen0()
    {
        long now = GC.GetAllocatedBytesForCurrentThread();
        if (now - _lastAllocated < Gen0PaceBytes) return;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        _lastAllocated = GC.GetAllocatedBytesForCurrentThread();
    }

    /// <summary>Trims once after <paramref name="delay"/> of quiet; a newer request replaces an older one.</summary>
    public static void ScheduleTrim(TimeSpan delay)
    {
        _pending?.Stop();
        var t = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = delay };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (ReferenceEquals(_pending, t)) _pending = null;
            TrimNow();
        };
        _pending = t;
        t.Start();
    }

    /// <summary>Something is about to be used again (the tray opens): don't trim under it.</summary>
    public static void CancelTrim()
    {
        _pending?.Stop();
        _pending = null;
    }

    public static void TrimNow()
    {
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        _lastAllocated = GC.GetAllocatedBytesForCurrentThread();
        try { EmptyWorkingSet(GetCurrentProcess()); } catch { }
    }
}
