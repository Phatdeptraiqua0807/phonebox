using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// Lists visible top-level desktop applications on Windows for the compact quick app switcher (taskbar),
/// exposes opaque IDs so the phone never sends raw window handles or paths, and focuses a window on tap.
/// </summary>
public sealed class RunningAppsService
{
    public sealed record RunningAppItem(string Id, string Name, string Process, string Title, bool Active, bool HasIcon);

    private sealed record TrackedApp(string Id, string Name, string Process, string Title, nint Handle, int Pid, bool Active);
    private sealed record HiddenWindow(nint Handle, bool WasMaximized);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _order = new(StringComparer.OrdinalIgnoreCase);
    private int _nextOrder;
    private List<TrackedApp> _last = [];
    private long _lastAt;
    private const int CacheMs = 900;
    private List<HiddenWindow> _hiddenWindows = [];
    private nint _hiddenForeground;

    private static readonly HashSet<string> ExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PhoneBoxAgent",
        "DeskAgent",
        "TextInputHost",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "LockApp",
        "ApplicationFrameHost",
        "SystemSettingsBroker",
        "Progman",
        "NVIDIA Overlay",
        "NVIDIA Share",
        "GameBar",
        "Rainmeter",
    };

#if WINDOWS
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame",
        "TaskListThumbnailWnd",
        "ForegroundStaging",
        "DV2ControlHost",
        "TopLevelWindowForOverflowXamlIsland",
        "Xaml_WindowedPopupClass",
    };
#endif

#if WINDOWS
    private const int MaxCachedIcons = 32;
    private readonly ConcurrentDictionary<string, (byte[] Bytes, long LastUsed)> _hwndIcons = new(StringComparer.OrdinalIgnoreCase);
#endif

    public object Snapshot(ProcessMonitor procs)
    {
#if WINDOWS
        var items = CurrentApps();
        return new
        {
            supported = true,
            apps = items.Select(a => new RunningAppItem(
                a.Id,
                a.Name,
                a.Process,
                a.Title,
                a.Active,
                HasIcon: true)).ToList(),
        };
#else
        _ = procs;
        return new { supported = false, apps = Array.Empty<RunningAppItem>() };
#endif
    }

    internal static string? HotkeySpec(string? action) => action?.ToLowerInvariant() switch
    {
        "start" => "win",
        "taskbar" => "win+t",
        "search" => "alt+space",
        "printscreen" => "printscreen",
        "win-home" => "win+home",
        _ => null,
    };

    internal static bool ShouldMinimizeOnTaskbarClick(
        bool isMinimized,
        nint windowHandle,
        nint foregroundHandle,
        nint foregroundRootOwner,
        bool sameForegroundProcess)
    {
        if (isMinimized) return false;
        if (windowHandle != 0 && foregroundHandle != 0)
        {
            if (foregroundHandle == windowHandle || foregroundRootOwner == windowHandle)
                return true;
        }
        return sameForegroundProcess;
    }

    public bool Focus(string? id) => ToggleFocus(id).Ok;

    /// <summary>
    /// Windows taskbar toggle semantics: if the app's window is currently active/foreground (and not minimized),
    /// minimizes it; otherwise restores and focuses it.
    /// </summary>
    public (bool Ok, bool Minimized) ToggleFocus(string? id)
    {
#if WINDOWS
        if (string.IsNullOrWhiteSpace(id)) return (false, false);
        // Always refresh live foreground/minimized state so rapid tap-to-focus then tap-to-minimize never uses stale cache.
        var apps = CurrentApps(force: true);
        var match = apps.FirstOrDefault(a => a.Id.Equals(id, StringComparison.Ordinal));
        if (match is null) return (false, false);

        var fgHwnd = FrontWindow.GetForegroundWindow();
        var fgRootOwner = fgHwnd != 0 ? GetAncestor(fgHwnd, GA_ROOTOWNER) : 0;
        var fgApp = FrontWindow.CurrentApp();
        var sameFgProcess = fgApp is not null
            && fgApp.Process.Equals(match.Process, StringComparison.OrdinalIgnoreCase);

        var targetHwnd = match.Handle;
        var isMinimized = targetHwnd == 0 || !IsWindow(targetHwnd) || IsIconic(targetHwnd);
        if (ShouldMinimizeOnTaskbarClick(isMinimized, targetHwnd, fgHwnd, fgRootOwner, sameFgProcess))
        {
            var minimizeHwnd = targetHwnd;
            if (sameFgProcess && fgHwnd != 0)
            {
                var fgRoot = GetAncestor(fgHwnd, GA_ROOT);
                var candidateFg = fgRoot != 0 ? fgRoot : fgHwnd;
                if (IsWindow(candidateFg) && !IsIconic(candidateFg))
                    minimizeHwnd = candidateFg;
            }
            if (minimizeHwnd != 0 && IsWindow(minimizeHwnd))
            {
                ShowWindowAsync(minimizeHwnd, SW_MINIMIZE);
                lock (_gate) { _lastAt = 0; }
                return (true, true);
            }
        }

        var focused = (match.Handle != 0 && WindowsDeckNative.FocusWindow(match.Handle))
            || WindowsDeckNative.Focus(match.Process);
        if (focused)
        {
            lock (_gate) { _lastAt = 0; }
        }
        return (focused, false);
#else
        _ = id;
        return (false, false);
#endif
    }

    public bool FocusByMediaHint(string? sourceId, string? appName)
    {
#if WINDOWS
        var hints = new List<string>();
        void AddHint(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var s = raw.Trim();
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
            if (s.Length > 0 && !hints.Contains(s, StringComparer.OrdinalIgnoreCase)) hints.Add(s);
        }

        if (!string.IsNullOrWhiteSpace(sourceId))
        {
            var src = sourceId.Trim();
            AddHint(src);
            var bang = src.IndexOf('!');
            if (bang > 0)
            {
                AddHint(src[(bang + 1)..]);
                var pkg = src[..bang];
                var under = pkg.IndexOf('_');
                if (under > 0) pkg = pkg[..under];
                var dot = pkg.LastIndexOf('.');
                AddHint(dot >= 0 && dot + 1 < pkg.Length ? pkg[(dot + 1)..] : pkg);
            }
            var slash = src.LastIndexOfAny(['\\', '/']);
            if (slash >= 0 && slash + 1 < src.Length) AddHint(src[(slash + 1)..]);
            if (src.Equals("MSEdge", StringComparison.OrdinalIgnoreCase) || src.Contains("Edge", StringComparison.OrdinalIgnoreCase)) AddHint("msedge");
            if (src.Equals("308046B0AF4A39CB", StringComparison.OrdinalIgnoreCase)) AddHint("firefox");
            if (src.Contains("Brave", StringComparison.OrdinalIgnoreCase)) AddHint("brave");
            if (src.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) AddHint("chrome");
            if (src.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) AddHint("Spotify");
            if (src.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)) AddHint("AppleMusic");
        }
        if (!string.IsNullOrWhiteSpace(appName))
        {
            AddHint(appName);
            var lower = appName.Trim().ToLowerInvariant();
            if (lower.Contains("edge")) AddHint("msedge");
            else if (lower.Contains("chrome")) AddHint("chrome");
            else if (lower.Contains("brave")) AddHint("brave");
            else if (lower.Contains("firefox")) AddHint("firefox");
            else if (lower.Contains("opera")) AddHint("opera");
            else if (lower.Contains("vivaldi")) AddHint("vivaldi");
            else if (lower.Contains("coccoc") || lower.Contains("cốc cốc")) AddHint("browser");
            else if (lower.Contains("spotify")) AddHint("Spotify");
            else if (lower.Contains("vlc")) AddHint("vlc");
            else if (lower.Contains("musicbee")) AddHint("MusicBee");
            else if (lower.Contains("foobar")) AddHint("foobar2000");
        }

        if (hints.Count == 0) return false;

        var apps = CurrentApps(force: true);
        TrackedApp? match = null;
        foreach (var h in hints)
        {
            match = apps.FirstOrDefault(a =>
                a.Process.Equals(h, StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals(h, StringComparison.OrdinalIgnoreCase));
            if (match is not null) break;
        }
        if (match is null)
        {
            foreach (var h in hints)
            {
                if (h.Length < 3) continue;
                match = apps.FirstOrDefault(a =>
                    a.Process.Contains(h, StringComparison.OrdinalIgnoreCase) ||
                    a.Name.Contains(h, StringComparison.OrdinalIgnoreCase) ||
                    a.Title.Contains(h, StringComparison.OrdinalIgnoreCase));
                if (match is not null) break;
            }
        }
        if (match is not null)
        {
            if (match.Handle != 0 && WindowsDeckNative.FocusWindow(match.Handle)) return true;
            if (WindowsDeckNative.Focus(match.Process)) return true;
        }
        foreach (var h in hints)
        {
            if (WindowsDeckNative.Focus(h)) return true;
        }
        return false;
#else
        _ = sourceId;
        _ = appName;
        return false;
#endif
    }

    /// <summary>
    /// Minimizes all visible application windows except Rainmeter skins (and Windows shell/desktop windows),
    /// remembering their handles and Z-order so a second call restores them all back to their prior state.
    /// </summary>
    public (bool Hidden, int Count) ToggleDesktopExceptRainmeter()
    {
#if WINDOWS
        lock (_gate)
        {
            // If we previously hid windows and at least one of them is still alive & minimized, restore all of them.
            if (_hiddenWindows.Count > 0)
            {
                var stillMinimized = _hiddenWindows
                    .Where(w => IsWindow(w.Handle) && IsIconic(w.Handle))
                    .ToList();
                var prevFg = _hiddenForeground;
                _hiddenWindows = [];
                _hiddenForeground = 0;

                if (stillMinimized.Count > 0)
                {
                    // Restore bottom-most first so original Z-order stack is preserved.
                    for (var i = stillMinimized.Count - 1; i >= 0; i--)
                    {
                        var w = stillMinimized[i];
                        ShowWindowAsync(w.Handle, SW_RESTORE);
                    }
                    if (prevFg != 0 && IsWindow(prevFg))
                    {
                        WindowsDeckNative.FocusWindow(prevFg);
                    }
                    _lastAt = 0;
                    return (false, stillMinimized.Count);
                }
            }

            // Otherwise snapshot all currently visible, non-minimized user windows (excluding Rainmeter & shell).
            var selfPid = Environment.ProcessId;
            var currentSession = Process.GetCurrentProcess().SessionId;
            var fgHwnd = FrontWindow.GetForegroundWindow();
            var toHide = new List<HiddenWindow>();

            EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

                    var clsSb = new StringBuilder(128);
                    GetClassName(hwnd, clsSb, clsSb.Capacity);
                    var cls = clsSb.ToString();
                    if (ShellClasses.Contains(cls) || cls.StartsWith("Rainmeter", StringComparison.OrdinalIgnoreCase))
                        return true;

                    var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
                    var isAppWindow = (exStyle & WS_EX_APPWINDOW) != 0;
                    var isToolWindow = (exStyle & WS_EX_TOOLWINDOW) != 0;
                    if (isToolWindow && !isAppWindow) return true;
                    if (!isAppWindow && GetWindow(hwnd, GW_OWNER) != 0) return true;

                    if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;

                    if (GetWindowTextLength(hwnd) <= 0) return true;

                    if (GetWindowThreadProcessId(hwnd, out var rawPid) == 0 || rawPid == 0) return true;
                    var pid = (int)rawPid;
                    if (pid == selfPid) return true;

                    string procName;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        if (p.SessionId != currentSession) return true;
                        procName = p.ProcessName;
                        if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                        {
                            var childPid = FindCoreWindowPid(hwnd, rawPid);
                            if (childPid == 0) return true;
                            using var child = Process.GetProcessById((int)childPid);
                            procName = child.ProcessName;
                        }
                    }
                    catch
                    {
                        return true;
                    }

                    if (ExcludedProcesses.Contains(procName)
                        || procName.Contains("Rainmeter", StringComparison.OrdinalIgnoreCase)
                        || procName.Equals("Flow.Launcher", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    toHide.Add(new HiddenWindow(hwnd, IsZoomed(hwnd)));
                }
                catch { }
                return true;
            }, 0);

            foreach (var w in toHide)
            {
                ShowWindowAsync(w.Handle, SW_MINIMIZE);
            }

            _hiddenWindows = toHide;
            _hiddenForeground = fgHwnd;
            _lastAt = 0;
            return (true, toHide.Count);
        }
#else
        return (false, 0);
#endif
    }

    public byte[]? Icon(string? id, ProcessMonitor procs)
    {
#if WINDOWS
        if (string.IsNullOrWhiteSpace(id)) return null;
        var apps = CurrentApps(force: false);
        var match = apps.FirstOrDefault(a => a.Id.Equals(id, StringComparison.Ordinal));
        if (match is null) return null;

        if (procs.Icon(match.Process) is { Length: > 0 } fromProc) return fromProc;
        var now = Environment.TickCount64;
        if (_hwndIcons.TryGetValue(match.Process, out var cached))
        {
            _hwndIcons[match.Process] = (cached.Bytes, now);
            return cached.Bytes;
        }

        var png = ExtractWindowIconPng(match.Handle);
        if (png is { Length: > 0 })
        {
            _hwndIcons[match.Process] = (png, now);
            if (_hwndIcons.Count > MaxCachedIcons)
            {
                foreach (var old in _hwndIcons.OrderBy(kv => kv.Value.LastUsed).Take(_hwndIcons.Count - MaxCachedIcons))
                    _hwndIcons.TryRemove(old.Key, out _);
            }
        }
        return png;
#else
        _ = id;
        _ = procs;
        return null;
#endif
    }

    internal static string MakeOpaqueId(string processName)
    {
        var sb = new StringBuilder(processName.Length + 4);
        sb.Append("app:");
        foreach (var ch in processName)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ')
                sb.Append('-');
        }
        return sb.Length > 4 ? sb.ToString() : "app:unknown";
    }

#if WINDOWS
    private List<TrackedApp> CurrentApps(bool force = false)
    {
        lock (_gate)
        {
            if (!force && _lastAt > 0 && Environment.TickCount64 - _lastAt < CacheMs)
                return _last;

            var list = EnumerateTaskbarApps();
            _last = list;
            _lastAt = Environment.TickCount64;
            return list;
        }
    }

    private List<TrackedApp> EnumerateTaskbarApps()
    {
        var selfPid = Environment.ProcessId;
        var currentSession = Process.GetCurrentProcess().SessionId;
        var fgHwnd = FrontWindow.GetForegroundWindow();
        var fgApp = FrontWindow.CurrentApp();
        var byProcess = new Dictionary<string, TrackedApp>(StringComparer.OrdinalIgnoreCase);

        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd)) return true;

                var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
                var isAppWindow = (exStyle & WS_EX_APPWINDOW) != 0;
                var isToolWindow = (exStyle & WS_EX_TOOLWINDOW) != 0;
                if (isToolWindow && !isAppWindow) return true;
                if (!isAppWindow && GetWindow(hwnd, GW_OWNER) != 0) return true;

                if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                var titleLen = GetWindowTextLength(hwnd);
                if (titleLen <= 0) return true;
                var titleSb = new StringBuilder(Math.Min(titleLen + 1, 256));
                GetWindowText(hwnd, titleSb, titleSb.Capacity);
                var title = titleSb.ToString().Trim();
                if (string.IsNullOrEmpty(title)) return true;

                if (GetWindowThreadProcessId(hwnd, out var rawPid) == 0 || rawPid == 0) return true;
                var pid = (int)rawPid;
                if (pid == selfPid) return true;

                string procName;
                string displayName;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.SessionId != currentSession) return true;
                    procName = p.ProcessName;
                    displayName = procName;
                    if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        var childPid = FindCoreWindowPid(hwnd, rawPid);
                        if (childPid == 0) return true;
                        pid = (int)childPid;
                        using var child = Process.GetProcessById(pid);
                        procName = child.ProcessName;
                        displayName = FriendlyName(child, procName);
                    }
                    else
                    {
                        displayName = FriendlyName(p, procName);
                    }
                }
                catch
                {
                    return true;
                }

                if (ExcludedProcesses.Contains(procName)) return true;

                if (!_order.ContainsKey(procName))
                    _order[procName] = ++_nextOrder;

                var isMinimized = IsIconic(hwnd);
                var isExactFg = fgHwnd != 0 && (hwnd == fgHwnd || GetAncestor(fgHwnd, GA_ROOTOWNER) == hwnd);
                var isActive = !isMinimized && (isExactFg
                    || (fgApp is not null && fgApp.Process.Equals(procName, StringComparison.OrdinalIgnoreCase)));

                var id = MakeOpaqueId(procName);
                var candidate = new TrackedApp(id, displayName, procName, title, hwnd, pid, isActive);
                if (!byProcess.TryGetValue(procName, out var existing)
                    || isExactFg
                    || (candidate.Active && !existing.Active)
                    || (!candidate.Active && !existing.Active && !isMinimized && IsIconic(existing.Handle)))
                {
                    byProcess[procName] = candidate;
                }
            }
            catch
            {
                // Ignore individual windows that exit mid-enumeration.
            }
            return true;
        }, 0);

        // Prune exited processes from stable order map and icon cache so closed apps release RAM.
        var stale = _order.Keys.Where(k => !byProcess.ContainsKey(k)).ToList();
        foreach (var k in stale)
        {
            _order.Remove(k);
            _hwndIcons.TryRemove(k, out _);
        }

        return byProcess.Values
            .OrderBy(a => _order.TryGetValue(a.Process, out var idx) ? idx : int.MaxValue)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(24)
            .ToList();
    }

    private static string FriendlyName(Process p, string fallback)
    {
        try
        {
            var desc = p.MainModule?.FileVersionInfo.FileDescription?.Trim();
            if (!string.IsNullOrWhiteSpace(desc)) return desc;
        }
        catch { }
        return fallback;
    }

    private static uint FindCoreWindowPid(nint frameHwnd, uint hostPid)
    {
        uint found = 0;
        EnumChildWindows(frameHwnd, (child, _) =>
        {
            var cls = new StringBuilder(64);
            GetClassName(child, cls, cls.Capacity);
            if (cls.ToString() == "Windows.UI.Core.CoreWindow"
                && GetWindowThreadProcessId(child, out var pid) != 0
                && pid != hostPid)
            {
                found = pid;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static byte[]? ExtractWindowIconPng(nint hwnd)
    {
        if (hwnd == 0) return null;
        try
        {
            var hIcon = SendMessageTimeoutIcon(hwnd, ICON_BIG);
            if (hIcon == 0) hIcon = SendMessageTimeoutIcon(hwnd, ICON_SMALL2);
            if (hIcon == 0) hIcon = SendMessageTimeoutIcon(hwnd, ICON_SMALL);
            if (hIcon == 0) hIcon = GetClassLongPtr(hwnd, GCLP_HICON);
            if (hIcon == 0) hIcon = GetClassLongPtr(hwnd, GCLP_HICONSM);
            if (hIcon == 0) return null;

            using var ico = System.Drawing.Icon.FromHandle(hIcon);
            using var bmp = ico.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static nint SendMessageTimeoutIcon(nint hwnd, nint iconType)
    {
        return SendMessageTimeout(hwnd, WM_GETICON, iconType, 0, SMTO_ABORTIFHUNG, 120, out var result) != 0 ? result : 0;
    }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const uint GW_OWNER = 4;
    private const int DWMWA_CLOAKED = 14;
    private const uint WM_GETICON = 0x007F;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const uint GA_ROOT = 2;
    private const uint GA_ROOTOWNER = 3;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindowAsync(nint hwnd, int cmdShow);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern nint GetClassLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
#endif
}
