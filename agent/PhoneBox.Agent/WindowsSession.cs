using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>Settings › Display › Kiosk › "Follow the computer lock, sleep and resume" (Windows).</summary>
public sealed class WindowsSessionConfig
{
    /// <summary>
    /// Off by default. On: when Windows locks, the phone chosen in "Phone to use" is put to sleep (over adb), and woken with
    /// the panel in front when the session unlocks; the same phone gets one sleep key when the computer suspends and is woken
    /// again when it resumes. A malformed value reads as off.
    /// </summary>
    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Follow { get; set; }
}

/// <summary>What happened to the Windows session, console display or computer power.</summary>
internal enum SessionSignal { Lock, Unlock, Suspend, Resume, DisplayOff, DisplayOn }

/// <summary>Where the signals come from: Windows' own events in the Windows build, nothing anywhere else (and in tests, a fake).</summary>
internal interface ISessionEventSource : IDisposable
{
    event Action<SessionSignal>? Signal;
}

/// <summary>The phone the user chose in "Phone to use" (over adb), as far as the session follower may touch it.</summary>
internal interface IChosenPhones
{
    /// <summary>
    /// Sends the sleep key to the chosen phones (only <paramref name="only"/> when given). Phones are named by the id that
    /// stays with them across connections (<see cref="AdbReverse.StableIdOf"/>). Returns the ids that took the key.
    /// </summary>
    Task<string[]> SleepAsync(IReadOnlyCollection<string>? only, CancellationToken ct);

    /// <summary>
    /// Wakes these phones where they are connected and still the chosen one: wake key, step over a swipe-only lock screen,
    /// panel in front. Returns the ids that need no further try (woken, or no phone is chosen any more); a phone that is not
    /// connected right now (a USB phone is often still re-enumerating after a resume) or did not answer stays pending.
    /// </summary>
    Task<string[]> WakeAsync(IReadOnlyCollection<string> serials, CancellationToken ct);
}

/// <summary>
/// The decisions of "follow the computer lock, sleep and resume" on Windows, free of the operating system so that they can
/// be tested. Lock sleeps the phone and unlock wakes it; suspend sends one best-effort sleep key and resume wakes it again
/// (after the unlock when the session is locked). Only a phone this follower put to sleep itself is ever woken, and the
/// wake never goes past a secure lock screen (that is the phone's own rule: PIN, pattern and password still ask). While
/// Windows ends the session nothing is started (#179: a process started then fails with 0xc0000142), so shutdown stays
/// with Standby `data`, which releases the screen when the agent stops answering.
/// </summary>
internal sealed class WindowsSessionPolicy(Func<bool> enabled, Func<bool> ending, IChosenPhones phones, ILogger log)
{
    private readonly object _state = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _slept = [];
    private bool _locked, _suspended, _displayOff;
    private int _retrying;

    /// <summary>How long a resume waits for a lock that Windows raises right after it, before waking the phone.</summary>
    public TimeSpan ResumeSettle { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>How long the suspend's sleep key may take: Windows goes to sleep without waiting for the agent.</summary>
    public TimeSpan SuspendBudget { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// When a wake did not reach every phone (a USB phone still re-enumerating after a resume, an adb call that failed), it is
    /// tried again after each of these waits, while the session stays unlocked and awake; the next unlock or resume tries
    /// again too. Without a signal nothing else wakes a phone that is still pending.
    /// </summary>
    public TimeSpan[] RetryDelays { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)];

    public bool Locked { get { lock (_state) return _locked; } }
    public bool DisplayOff { get { lock (_state) return _displayOff; } }
    /// <summary>The phones (ids, see <see cref="IChosenPhones"/>) this follower put to sleep and has not woken yet.</summary>
    public string[] Slept { get { lock (_state) return [.. _slept]; } }

    /// <summary>
    /// For the panel: the option is on and the session is locked or the PC display is off. With Standby on the panel
    /// then lets go of its screen hold (no key events are involved, so this also covers a phone that adb cannot reach)
    /// until the session unlocks and the display turns back on.
    /// </summary>
    public bool HoldsPanelDark => enabled() && (Locked || DisplayOff); // also while the session ends: the panel must not retake its hold then

    private bool Active => enabled() && !ending();

    public async Task HandleAsync(SessionSignal signal, CancellationToken ct = default)
    {
        // the state moves on at once; the phone calls below follow it, one at a time, and each one asks again what is
        // wanted by then: a sleep that was queued must not run after the unlock or display-on that came behind it
        bool darkChanged;
        lock (_state)
        {
            var wasDark = _locked || _displayOff;
            switch (signal)
            {
                case SessionSignal.Lock: _locked = true; break;
                case SessionSignal.Unlock: _locked = false; break;
                case SessionSignal.Suspend: _suspended = true; break;
                case SessionSignal.Resume: _suspended = false; break;
                case SessionSignal.DisplayOff: _displayOff = true; break;
                case SessionSignal.DisplayOn: _displayOff = false; break;
            }
            darkChanged = (_locked || _displayOff) != wasDark;
        }
        if (darkChanged) StateSignal.Poke();
        try
        {
            if (signal == SessionSignal.Resume && ResumeSettle > TimeSpan.Zero) await Task.Delay(ResumeSettle, ct);
            if (!Active) return;
            await _gate.WaitAsync(ct);
            try
            {
                if (!Active) return;
                switch (signal)
                {
                    case SessionSignal.Lock when Wants(locked: true, suspended: false):
                    case SessionSignal.Suspend when Wants(locked: null, suspended: true):
                    case SessionSignal.DisplayOff when Wants(locked: null, suspended: false, displayOff: true):
                        await SleepAsync(only: null, signal == SessionSignal.Suspend ? SuspendBudget : null, ct);
                        break;
                    case SessionSignal.Unlock or SessionSignal.Resume or SessionSignal.DisplayOn when Awake():
                        await WakeSleptAsync(ct);
                        break;
                }
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) { }  // the session is ending, or the follower stops: nothing more to do
    }

    /// <summary>A phone connected (or came back) while the session is locked or display is off: it goes to sleep too, and counts as one of ours.</summary>
    public async Task PhoneConnectedAsync(string serial, CancellationToken ct = default)
    {
        if (!Active || !HoldsPanelDark) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (Active && HoldsPanelDark) await SleepAsync([serial], null, ct);
        }
        catch (OperationCanceledException) { }
        finally { _gate.Release(); }
    }

    private bool Wants(bool? locked, bool suspended, bool? displayOff = null)
    {
        lock (_state) return (locked is null || _locked == locked) && _suspended == suspended
            && (displayOff is null || _displayOff == displayOff);
    }

    /// <summary>Neither locked, suspended nor display-off now (after an unlock that is not true while the computer sleeps again).</summary>
    private bool Awake() { lock (_state) return !_locked && !_suspended && !_displayOff; }

    private async Task SleepAsync(IReadOnlyCollection<string>? only, TimeSpan? budget, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (budget is { } b) limit.CancelAfter(b);
        try
        {
            var done = await phones.SleepAsync(only, limit.Token);
            lock (_state) foreach (var s in done) _slept.Add(s);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogInformation("The phone did not take the sleep key in time; the computer goes to sleep without it");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not put the phone to sleep with the computer's lock");
        }
    }

    private async Task WakeSleptAsync(CancellationToken ct)
    {
        await TryWakeAsync(ct);
        if (Slept.Length > 0) StartRetries(ct);
    }

    private async Task TryWakeAsync(CancellationToken ct)
    {
        string[] pending;
        lock (_state) pending = [.. _slept];
        if (pending.Length == 0) return;
        try
        {
            var done = await phones.WakeAsync(pending, ct);
            lock (_state) foreach (var s in done) _slept.Remove(s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not wake the phone after the computer's unlock");
        }
    }

    /// <summary>Tries the phones that are still pending again, a few times and then no more (the next signal starts over).</summary>
    private void StartRetries(CancellationToken ct)
    {
        if (RetryDelays.Length == 0 || Interlocked.CompareExchange(ref _retrying, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var delay in RetryDelays)
                {
                    await Task.Delay(delay, ct);
                    await _gate.WaitAsync(ct);
                    try
                    {
                        if (!Active || !Awake() || Slept.Length == 0) return;
                        await TryWakeAsync(ct);
                        if (Slept.Length == 0) return;
                    }
                    finally { _gate.Release(); }
                }
            }
            catch (OperationCanceledException) { }
            finally { Interlocked.Exchange(ref _retrying, 0); }
        }, CancellationToken.None);
    }
}

/// <summary>The session follower's state for the rest of the agent: the panel's state frame and the adb rounds read it.</summary>
internal static class WindowsSessionState
{
    private static volatile WindowsSessionPolicy? _active;
    internal static WindowsSessionPolicy? Active { get => _active; set => _active = value; }

    /// <summary>True while the option is on and the Windows session is locked or display is off (always false elsewhere).</summary>
    public static bool Locked => _active?.HoldsPanelDark == true;

    /// <summary>
    /// Converts a <c>GUID_CONSOLE_DISPLAY_STATE</c> DWORD (0=off, 1=on, 2=dimmed) into a transition signal.
    /// The initial notification seeds state without firing; dimmed (2) leaves the last on/off state alone so
    /// 1 -> 2 -> 0 fires <see cref="SessionSignal.DisplayOff"/> and 1 -> 2 -> 1 stays silent.
    /// </summary>
    internal static SessionSignal? ParseDisplayStateTransition(ref int? lastState, int nextState)
    {
        if (lastState is null)
        {
            lastState = nextState == 0 ? 0 : 1;
            return null;
        }
        if (nextState == 0 && lastState != 0)
        {
            lastState = 0;
            return SessionSignal.DisplayOff;
        }
        if (nextState == 1 && lastState == 0)
        {
            lastState = 1;
            return SessionSignal.DisplayOn;
        }
        return null;
    }
}

/// <summary>Runs <see cref="WindowsSessionPolicy"/> on the signals of <see cref="ISessionEventSource"/> for as long as the agent runs.</summary>
internal sealed class WindowsSessionFollower : IDisposable
{
    private readonly ISessionEventSource _source;
    private readonly WindowsSessionPolicy _policy;
    private readonly CancellationTokenSource _stop = new();

    public WindowsSessionFollower(ISessionEventSource source, WindowsSessionPolicy policy)
    {
        _source = source;
        _policy = policy;
        WindowsSessionState.Active = policy;
        _source.Signal += OnSignal;
    }

    private void OnSignal(SessionSignal signal)
    {
        var task = _policy.HandleAsync(signal, _stop.Token);
        // Windows does not wait for the agent when it goes to sleep: the sleep key gets a moment, then the handler returns
        if (signal == SessionSignal.Suspend) task.Wait(_policy.SuspendBudget + TimeSpan.FromMilliseconds(500));
    }

    public void Dispose()
    {
        _source.Signal -= OnSignal;
        if (ReferenceEquals(WindowsSessionState.Active, _policy)) WindowsSessionState.Active = null;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _source.Dispose();
    }
}

#if WINDOWS
/// <summary>Windows' own session, display power and sleep events (lock/unlock, monitor off/on, suspend/resume).</summary>
internal sealed class WindowsSessionEvents : ISessionEventSource
{
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly ILogger? _log;
    private readonly Thread _displayThread;
    private volatile System.Windows.Forms.Form? _window;
    private volatile System.Windows.Forms.ApplicationContext? _ctx;
    private volatile bool _disposed;
    private nint _notifyHandle;
    private int? _lastDisplayState;

    public event Action<SessionSignal>? Signal;

    public WindowsSessionEvents(ILogger? log = null)
    {
        _log = log;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
        _displayThread = new Thread(RunDisplayWatcher) { IsBackground = true, Name = "win-display-power" };
        _displayThread.SetApartmentState(ApartmentState.STA);
        _displayThread.Start();
    }

    private void RunDisplayWatcher()
    {
        try
        {
            var win = new PowerMessageWindow(OnDisplayPowerSetting);
            _ = win.Handle; // top-level hidden window (not HWND_MESSAGE) receives WM_POWERBROADCAST reliably
            var guid = GuidConsoleDisplayState;
            var handle = RegisterPowerSettingNotification(win.Handle, ref guid, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (handle == 0)
            {
                _log?.LogWarning("Could not register Windows display power notification (error {Error})",
                    System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                win.Dispose();
                return;
            }
            _notifyHandle = handle;
            var ctx = new System.Windows.Forms.ApplicationContext();
            _ctx = ctx;
            _window = win;
            if (_disposed)
            {
                UnregisterDisplayHandle();
                win.Dispose();
                return;
            }
            _log?.LogInformation("Listening for Windows display power changes (GUID_CONSOLE_DISPLAY_STATE)");
            System.Windows.Forms.Application.Run(ctx);
            UnregisterDisplayHandle();
            win.Dispose();
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Windows display power watcher stopped");
        }
    }

    private void OnDisplayPowerSetting(int nextState)
    {
        var sig = WindowsSessionState.ParseDisplayStateTransition(ref _lastDisplayState, nextState);
        if (sig is not { } s) return;
        _log?.LogInformation("Windows display power -> {Signal}", s);
        Signal?.Invoke(s);
    }

    private void UnregisterDisplayHandle()
    {
        var h = Interlocked.Exchange(ref _notifyHandle, 0);
        if (h != 0) UnregisterPowerSettingNotification(h);
    }

    // only the lock screen: a console or remote connect does not mean that the person has signed in again
    private void OnSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case Microsoft.Win32.SessionSwitchReason.SessionLock: Signal?.Invoke(SessionSignal.Lock); break;
            case Microsoft.Win32.SessionSwitchReason.SessionUnlock: Signal?.Invoke(SessionSignal.Unlock); break;
        }
    }

    private void OnPower(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case Microsoft.Win32.PowerModes.Suspend: Signal?.Invoke(SessionSignal.Suspend); break;
            case Microsoft.Win32.PowerModes.Resume: Signal?.Invoke(SessionSignal.Resume); break;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower;
        try { _window?.BeginInvoke(() => { UnregisterDisplayHandle(); _ctx?.ExitThread(); }); } catch { }
    }

    private sealed class PowerMessageWindow(Action<int> onState) : System.Windows.Forms.Form
    {
        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            if (m.Msg == WM_POWERBROADCAST && (int)m.WParam == PBT_POWERSETTINGCHANGE && m.LParam != 0)
            {
                var settingGuid = System.Runtime.InteropServices.Marshal.PtrToStructure<Guid>(m.LParam);
                var dataLen = System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 16);
                if (settingGuid == GuidConsoleDisplayState && dataLen >= 4)
                    onState(System.Runtime.InteropServices.Marshal.ReadInt32(m.LParam, 20));
            }
            base.WndProc(ref m);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
}
#endif
