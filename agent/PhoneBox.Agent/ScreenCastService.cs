using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Orchestrates 1-tap PC-to-phone screen casting via Sunshine (PC) + Moonlight/Artemis (Android):
/// - Toggle ON: starts Sunshine on Windows (service or executable), waits for its port, and launches Moonlight on the phone.
/// - Toggle OFF (or automatically when the user exits an active Moonlight stream back to PhoneBox):
///   stops Moonlight on the phone, brings PhoneBox back to front, and stops Sunshine on Windows.
/// </summary>
public sealed class ScreenCastService(ConfigStore config, AdbReverse adb, ILogger<ScreenCastService> log) : BackgroundService
{
    public static readonly string[] KnownMoonlightPackages =
    [
        "com.limelight",       // Official Moonlight Android
        "com.limelight.noir",  // Artemis (Moonlight Noir / Apollo client)
        "com.limelight.root",  // Moonlight Root build
    ];

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private Process? _spawnedSunshine;

    private volatile string _state = "off"; // off, starting, active, stopping, error
    private volatile bool _sunshineRunning;
    private volatile bool _active;
    private volatile bool _sessionStartedByUs;
    private volatile bool _streamActivitySeen;
    private volatile string? _moonlightPackage;
    private volatile string? _problem;
    private volatile bool _serviceAccessDenied;
    private long _startedAtMs;

    public object Snapshot() => new
    {
        active = _active || _sunshineRunning,
        state = _state,
        sunshineRunning = _sunshineRunning,
        moonlightPackage = _moonlightPackage,
        moonlightInstalled = !string.IsNullOrEmpty(_moonlightPackage),
        serviceAccessDenied = _serviceAccessDenied,
        problem = _problem,
    };

    /// <summary>Parses the best installed Moonlight/Artemis package from <c>pm list packages</c> output.</summary>
    internal static string? PickMoonlightPackage(string pmListOutput, string? preferred = null)
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in (pmListOutput ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                line = line["package:".Length..].Trim();
            if (line.Length > 0) installed.Add(line);
        }
        if (!string.IsNullOrWhiteSpace(preferred) && installed.Contains(preferred.Trim()))
            return preferred.Trim();
        foreach (var candidate in KnownMoonlightPackages)
            if (installed.Contains(candidate)) return candidate;
        return installed.FirstOrDefault(p =>
            p.Contains("limelight", StringComparison.OrdinalIgnoreCase)
            || p.Contains("moonlight", StringComparison.OrdinalIgnoreCase)
            || p.Contains("artemis", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Parses Sunshine's host uniqueid from sunshine_state.json for optional direct ShortcutTrampoline launch.</summary>
    internal static string? ParseSunshineUuid(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("root", out var root)
                && root.TryGetProperty("uniqueid", out var id)
                && id.ValueKind == JsonValueKind.String)
            {
                var v = id.GetString()?.Trim();
                return string.IsNullOrEmpty(v) ? null : v;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Detects whether Android's <c>mCurrentFocus</c> output shows Moonlight's active streaming Activity or PhoneBox.</summary>
    internal static (bool InMoonlight, bool InStream, bool InPhoneBox) ClassifyFocus(string? dumpsysLine, string? moonlightPkg)
    {
        if (string.IsNullOrWhiteSpace(dumpsysLine)) return (false, false, false);
        var inPhoneBox = dumpsysLine.Contains("net.oxog.phonebox.deskpanel", StringComparison.OrdinalIgnoreCase);
        var inMoonlight = (!string.IsNullOrEmpty(moonlightPkg) && dumpsysLine.Contains(moonlightPkg, StringComparison.OrdinalIgnoreCase))
            || dumpsysLine.Contains("com.limelight", StringComparison.OrdinalIgnoreCase);
        var inStream = inMoonlight && dumpsysLine.Contains(".Game", StringComparison.OrdinalIgnoreCase);
        return (inMoonlight, inStream, inPhoneBox);
    }

    public async Task<object> ToggleAsync(bool? on, CancellationToken ct)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var currentlyOn = _active || IsSunshineRunning(config.Get().ScreenCast);
            var target = on ?? !currentlyOn;
            if (target) await StartCoreAsync(ct);
            else await StopCoreAsync("toggled off", ct);
            return Snapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        var cfg = config.Get().ScreenCast;
        _state = "starting";
        _problem = null;
        _serviceAccessDenied = false;
        StateSignal.Poke();

        // 1. Start Sunshine on Windows (service first, then direct exe fallback)
        var (ok, err, denied) = await StartSunshineAsync(cfg, ct);
        _sunshineRunning = ok || IsSunshineRunning(cfg);
        _serviceAccessDenied = denied;
        if (!ok && !_sunshineRunning)
        {
            _state = "error";
            _active = false;
            _problem = err ?? "Không thể bật Sunshine trên máy tính.";
            log.LogWarning("screen cast: start Sunshine failed: {Err}", _problem);
            StateSignal.Poke();
            return;
        }

        // Wait briefly for Sunshine's HTTPS/RTSP port to become reachable
        await WaitForSunshineReadyAsync(cfg.Port, TimeSpan.FromSeconds(5), ct);

        // 2. Launch Moonlight on Galaxy A12 via ADB (USB or Wireless ADB)
        var (launched, pkg, phoneErr) = await LaunchMoonlightAsync(cfg, ct);
        if (!string.IsNullOrEmpty(pkg)) _moonlightPackage = pkg;

        _active = true;
        _sessionStartedByUs = true;
        _streamActivitySeen = false;
        _startedAtMs = Environment.TickCount64;
        _state = "active";
        _problem = launched ? null : phoneErr;
        if (launched) log.LogInformation("screen cast: Sunshine started & Moonlight ({Pkg}) launched on phone", pkg);
        else log.LogWarning("screen cast: Sunshine is running, but Moonlight launch reported: {Err}", phoneErr);
        StateSignal.Poke();
    }

    private async Task StopCoreAsync(string reason, CancellationToken ct)
    {
        var cfg = config.Get().ScreenCast;
        _state = "stopping";
        _problem = null;
        StateSignal.Poke();

        // 1. Stop Moonlight on phone & return PhoneBox to foreground
        await StopMoonlightAsync(cfg, ct);

        // 2. Stop Sunshine on Windows
        var (stopped, err, denied) = await StopSunshineAsync(cfg, ct);
        _sunshineRunning = IsSunshineRunning(cfg);
        _serviceAccessDenied = denied;
        _active = _sunshineRunning;
        _sessionStartedByUs = false;
        _streamActivitySeen = false;
        _state = _sunshineRunning ? "error" : "off";
        _problem = stopped || !_sunshineRunning ? null : (err ?? "Không đủ quyền tắt SunshineService.");
        if (!_sunshineRunning)
            log.LogInformation("screen cast: stopped Sunshine & Moonlight ({Reason})", reason);
        else
            log.LogWarning("screen cast: Sunshine still running after stop ({Reason}): {Err}", reason, _problem);
        StateSignal.Poke();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var exitConfirm = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = config.Get().ScreenCast;
                var running = IsSunshineRunning(cfg);
                if (running != _sunshineRunning)
                {
                    _sunshineRunning = running;
                    if (!running && _state is "active" or "error")
                    {
                        _active = false;
                        _sessionStartedByUs = false;
                        _streamActivitySeen = false;
                        _state = "off";
                        _problem = null;
                    }
                    else if (running && _state == "off")
                    {
                        _active = true;
                        _state = "active";
                    }
                    StateSignal.Poke();
                }

                // Auto-stop Sunshine when the user exits an active Moonlight stream (.Game) back to PhoneBox
                if (_sessionStartedByUs && cfg.AutoStopOnExit && _sunshineRunning && !AdbReverse.SessionEnding
                    && Environment.TickCount64 - _startedAtMs > 4000)
                {
                    var focus = await ReadPhoneFocusAsync(ct);
                    var (_, inStream, inPhoneBox) = ClassifyFocus(focus, _moonlightPackage);
                    if (inStream)
                    {
                        _streamActivitySeen = true;
                        exitConfirm = 0;
                    }
                    else if (_streamActivitySeen && inPhoneBox)
                    {
                        if (++exitConfirm >= 2)
                        {
                            exitConfirm = 0;
                            await ToggleAsync(false, ct);
                        }
                    }
                    else
                    {
                        exitConfirm = 0;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogDebug("screen cast watch: {Msg}", ex.Message); }

            try { await Task.Delay(_sessionStartedByUs ? 1500 : 2500, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ------------------------------------------------------------ Windows Sunshine control
    private bool IsSunshineRunning(ScreenCastConfig cfg)
    {
#if WINDOWS
        if (QueryWindowsServiceState(cfg.SunshineServiceName) is SERVICE_RUNNING or SERVICE_START_PENDING)
            return true;
#endif
        try
        {
            foreach (var p in Process.GetProcessesByName("sunshine"))
            using (p) { if (!p.HasExited) return true; }
        }
        catch { }
        return false;
    }

    private async Task<(bool Ok, string? Error, bool AccessDenied)> StartSunshineAsync(ScreenCastConfig cfg, CancellationToken ct)
    {
        if (IsSunshineRunning(cfg)) return (true, null, false);
#if WINDOWS
        var svcErr = StartWindowsService(cfg.SunshineServiceName);
        if (svcErr is 0 or ERROR_SERVICE_ALREADY_RUNNING)
        {
            await WaitForServiceStateAsync(cfg.SunshineServiceName, SERVICE_RUNNING, TimeSpan.FromSeconds(6), ct);
            return (IsSunshineRunning(cfg), null, false);
        }
        var denied = svcErr == ERROR_ACCESS_DENIED;
        // Fallback: if SunshineService is stopped and we lack service ACL, start sunshine.exe directly as user process
        if (File.Exists(cfg.SunshineExePath))
        {
            try
            {
                var psi = new ProcessStartInfo(cfg.SunshineExePath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(cfg.SunshineExePath) ?? "",
                };
                _spawnedSunshine = Process.Start(psi);
                await Task.Delay(1000, ct);
                if (IsSunshineRunning(cfg)) return (true, null, false);
            }
            catch (Exception ex) { return (false, ex.Message, denied); }
        }
        return (false, denied ? "Cần chạy setup-sunshine-control.ps1 (1 lần quyền Admin) để PhoneBox bật/tắt SunshineService." : $"Không bật được Sunshine (err={svcErr}).", denied);
#else
        await Task.CompletedTask;
        return (false, "Sunshine control is supported on Windows.", false);
#endif
    }

    private async Task<(bool Ok, string? Error, bool AccessDenied)> StopSunshineAsync(ScreenCastConfig cfg, CancellationToken ct)
    {
        var denied = false;
#if WINDOWS
        var st = QueryWindowsServiceState(cfg.SunshineServiceName);
        if (st is SERVICE_RUNNING or SERVICE_START_PENDING or SERVICE_STOP_PENDING)
        {
            var err = StopWindowsService(cfg.SunshineServiceName);
            if (err is 0 or ERROR_SERVICE_NOT_ACTIVE)
            {
                await WaitForServiceStateAsync(cfg.SunshineServiceName, SERVICE_STOPPED, TimeSpan.FromSeconds(6), ct);
            }
            else if (err == ERROR_ACCESS_DENIED)
            {
                denied = true;
            }
        }
#endif
        if (_spawnedSunshine is { } sp)
        {
            try { if (!sp.HasExited) sp.Kill(entireProcessTree: true); } catch { }
            try { sp.Dispose(); } catch { }
            _spawnedSunshine = null;
        }
        // Clean up any user-owned sunshine.exe processes we have permission to stop
        try
        {
            foreach (var p in Process.GetProcessesByName("sunshine"))
            using (p)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch { }

        await Task.Delay(400, ct);
        var stillRunning = IsSunshineRunning(cfg);
        if (!stillRunning) return (true, null, false);
        return (false,
            denied ? "SunshineService đang chạy quyền hệ thống — hãy chạy setup-sunshine-control.ps1 (1 lần Admin) để cho phép bật/tắt tự động."
                   : "Không thể dừng tiến trình Sunshine.",
            denied);
    }

    private static async Task WaitForSunshineReadyAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(400);
                await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
                return;
            }
            catch { }
            try { await Task.Delay(250, ct); } catch (OperationCanceledException) { return; }
        }
    }

    // ------------------------------------------------------------ Android Moonlight control
    private async Task<(string? AdbExe, string? Serial)> ResolvePhoneAsync(CancellationToken ct)
    {
        var adbExe = AdbReverse.FindAdb(config.Get().AdbPath);
        if (adbExe is null) return (null, null);
        var serial = adb.DeviceList.FirstOrDefault();
        if (serial is not null) return (adbExe, serial);
        try
        {
            var outText = await AdbReverse.Adb(adbExe, "devices", ct, anyExit: true);
            string? fallback = null;
            foreach (var raw in outText.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("List of", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1] == "device")
                {
                    if (!parts[0].Contains("._adb-tls-", StringComparison.Ordinal)) return (adbExe, parts[0]);
                    fallback ??= parts[0];
                }
            }
            return (adbExe, fallback);
        }
        catch { return (adbExe, null); }
    }

    private async Task<string?> DetectMoonlightPackageAsync(string adbExe, string serial, ScreenCastConfig cfg, CancellationToken ct)
    {
        var outText = await AdbReverse.Adb(adbExe, $"-s {serial} shell pm list packages", ct, anyExit: true);
        return PickMoonlightPackage(outText, cfg.MoonlightPackage);
    }

    private async Task<(bool Ok, string? Package, string? Error)> LaunchMoonlightAsync(ScreenCastConfig cfg, CancellationToken ct)
    {
        var (adbExe, serial) = await ResolvePhoneAsync(ct);
        if (adbExe is null || serial is null) return (false, null, "Chưa kết nối ADB tới điện thoại.");

        var pkg = await DetectMoonlightPackageAsync(adbExe, serial, cfg, ct);
        if (string.IsNullOrEmpty(pkg))
            return (false, null, "Chưa cài Moonlight trên điện thoại (cài Moonlight / Artemis trên Galaxy A12).");

        // Wake screen if needed before launching Moonlight
        try { await AdbReverse.Adb(adbExe, $"-s {serial} shell input keyevent KEYCODE_WAKEUP", ct, anyExit: true); } catch { }

        // Optional direct launch into a specific Sunshine app once paired (requires DirectLaunch + AppId)
        if (cfg.DirectLaunch && !string.IsNullOrWhiteSpace(cfg.AppId))
        {
            var statePath = Path.Combine(Path.GetDirectoryName(cfg.SunshineExePath) ?? @"C:\Program Files\Sunshine", "config", "sunshine_state.json");
            var uuid = File.Exists(statePath) ? ParseSunshineUuid(await File.ReadAllTextAsync(statePath, ct)) : null;
            if (!string.IsNullOrEmpty(uuid))
            {
                var args = new[]
                {
                    "-s", serial, "shell", "am", "start",
                    "-n", $"{pkg}/com.limelight.ShortcutTrampoline",
                    "--es", "UUID", uuid,
                    "--es", "AppId", cfg.AppId.Trim(),
                    "--es", "AppName", string.IsNullOrWhiteSpace(cfg.AppName) ? "Desktop" : cfg.AppName.Trim(),
                };
                var res = await AdbReverse.Adb(adbExe, args, ct, anyExit: true);
                if (!res.Contains("Error", StringComparison.OrdinalIgnoreCase))
                    return (true, pkg, null);
            }
        }

        // Standard launcher launch (always works for both pairing & streaming)
        await AdbReverse.Adb(adbExe, $"-s {serial} shell monkey -p {pkg} -c android.intent.category.LAUNCHER 1", ct, anyExit: true);
        return (true, pkg, null);
    }

    private async Task StopMoonlightAsync(ScreenCastConfig cfg, CancellationToken ct)
    {
        var (adbExe, serial) = await ResolvePhoneAsync(ct);
        if (adbExe is null || serial is null) return;
        var pkg = _moonlightPackage ?? await DetectMoonlightPackageAsync(adbExe, serial, cfg, ct);
        if (!string.IsNullOrEmpty(pkg))
        {
            try { await AdbReverse.Adb(adbExe, $"-s {serial} shell am force-stop {pkg}", ct, anyExit: true); } catch { }
        }
        try { await AdbReverse.Adb(adbExe, $"-s {serial} shell am start -n net.oxog.phonebox.deskpanel/.MainActivity", ct, anyExit: true); } catch { }
    }

    private async Task<string?> ReadPhoneFocusAsync(CancellationToken ct)
    {
        var (adbExe, serial) = await ResolvePhoneAsync(ct);
        if (adbExe is null || serial is null) return null;
        try { return await AdbReverse.Adb(adbExe, $"-s {serial} shell dumpsys window | grep mCurrentFocus", ct, anyExit: true); }
        catch { return null; }
    }

#if WINDOWS
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_STOPPED = 1;
    private const uint SERVICE_START_PENDING = 2;
    private const uint SERVICE_STOP_PENDING = 3;
    private const uint SERVICE_RUNNING = 4;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;
    private const int ERROR_SERVICE_NOT_ACTIVE = 1062;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    private static uint QueryWindowsServiceState(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return 0;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return 0;
            try { return QueryServiceStatus(svc, out var st) ? st.dwCurrentState : 0; }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static int StartWindowsService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return -1;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
        try
        {
            var svc = OpenServiceW(scm, serviceName, SERVICE_START | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return Marshal.GetLastWin32Error();
            try { return StartServiceW(svc, 0, IntPtr.Zero) ? 0 : Marshal.GetLastWin32Error(); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static int StopWindowsService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return -1;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return Marshal.GetLastWin32Error();
        try
        {
            var svc = OpenServiceW(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return Marshal.GetLastWin32Error();
            try { return ControlService(svc, SERVICE_CONTROL_STOP, out _) ? 0 : Marshal.GetLastWin32Error(); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static async Task WaitForServiceStateAsync(string serviceName, uint targetState, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
        {
            if (QueryWindowsServiceState(serviceName) == targetState) return;
            try { await Task.Delay(200, ct); } catch (OperationCanceledException) { return; }
        }
    }
#endif
}
