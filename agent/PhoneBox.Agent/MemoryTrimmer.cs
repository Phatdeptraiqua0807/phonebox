using System.Runtime;
using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Coordinates aggressive LOH-compacting GC and OS Working Set trimming when media streaming is idle.
/// Never runs while the phone camera or microphone is actively streaming so live video/audio never stutters.
/// </summary>
public static class MemoryTrimmer
{
    private static readonly Lock Gate = new();
    private static System.Threading.Timer? _debounceTimer;
    private static System.Threading.Timer? _periodicTimer;
    private static Func<bool>? _isBusy;
    private static long _lastTrimAt;
    private const int MinTrimGapMs = 10_000;
    private const int PeriodicIdleIntervalMs = 3 * 60_000;

    /// <summary>Registers the busy-state predicate and starts the low-overhead idle trim schedule.</summary>
    public static void Start(Func<bool> isBusy)
    {
        lock (Gate)
        {
            _isBusy = isBusy;
            // One initial settle trim ~12s after startup once DI/Kestrel/initial polls finish, then every 3 min when idle.
            _periodicTimer?.Dispose();
            _periodicTimer = new System.Threading.Timer(_ => TryTrimIfIdle(force: false), null, 12_000, PeriodicIdleIntervalMs);
        }
    }

    /// <summary>Schedules a debounced GC + working-set trim after a heavy resource (camera, mic, popup, monitor) releases.</summary>
    public static void RequestTrim(int delayMs = 1500)
    {
        lock (Gate)
        {
            if (_debounceTimer is null)
                _debounceTimer = new System.Threading.Timer(_ => TryTrimIfIdle(force: true), null, delayMs, Timeout.Infinite);
            else
                _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _periodicTimer?.Dispose();
            _periodicTimer = null;
        }
    }

    private static void TryTrimIfIdle(bool force)
    {
        try
        {
            if (_isBusy?.Invoke() == true) return;
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastTrimAt);
            if (!force && last > 0 && now - last < MinTrimGapMs) return;
            if (Interlocked.CompareExchange(ref _lastTrimAt, now, last) != last) return;

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                try { SetProcessWorkingSetSizeEx(GetCurrentProcess(), (nint)(-1), (nint)(-1), 0); }
                catch { }
            }
#endif
        }
        catch { }
    }

#if WINDOWS
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);
#endif
}
