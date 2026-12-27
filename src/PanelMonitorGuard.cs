using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nexus.Overlay.Win32;
using Trigger = Nexus.Overlay.PanelGuardTrigger;

namespace Nexus.Overlay;

/// <summary>
/// Keeps the HYTE panel monitor exclusive to the kiosk window. The panel
/// reports a normal EDID over DisplayPort, so Windows treats it as an ordinary
/// monitor and lets other apps open or be dragged there, behind the always-
/// topmost kiosk. While the kiosk is up, any foreign top-level window that
/// comes to rest on the panel monitor is relocated back onto a normal monitor.
///
/// Hooked via <c>SetWinEventHook</c> (OUTOFCONTEXT) on the overlay's
/// message-loop thread, so callbacks run single-threaded with the rest of the
/// overlay - no locking.
///
/// Watches only "window came to rest" events - foreground changes, move/size
/// drag-end, window show, restore from minimized and uncloak - never the
/// high-frequency
/// <c>EVENT_OBJECT_LOCATIONCHANGE</c>: acting on location-change would yank a
/// window out from under the cursor mid-drag and spin the CPU.
///
/// A window that was on the panel when the user switched to another virtual
/// desktop stays there when it comes back; see <see cref="PanelSwitchedAwayWindows"/>.
/// </summary>
internal sealed unsafe class PanelMonitorGuard : IDisposable
{
    // One guard per kiosk window (Y70 kiosk + each promoted-monitor kiosk).
    // The WinEvent and EnumWindows callbacks must be static
    // [UnmanagedCallersOnly] for AOT, so they iterate this registry rather
    // than a per-instance managed delegate (which NativeAOT cannot marshal).
    // Each guard owns a distinct monitor, so a window is relocated by at
    // most one of them; with N guards an event is evaluated N×N times, all
    // cheap monitor-membership checks (N is the panel count, single digits).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, PanelMonitorGuard> _active = new();
    private static int _nextGuardId;
    private readonly int _guardId;

    // While the session is locked, Windows parks lock-experience windows on
    // every monitor, the panel included; evicting one drops a panel-sized
    // band over the primary display's own lock screen. Written and read only
    // on the message-loop thread (WinEvent callbacks, the EnumWindows sweep,
    // and WM_WTSSESSION_CHANGE all arrive there).
    private static bool _sessionLocked;

    // Explorer classes already logged as left in place, so a surface that
    // opens again and again logs once per run.
    private static readonly HashSet<string> _loggedShellSurfaces = new(StringComparer.OrdinalIgnoreCase);

    // New-trigger windows skipped because they still counted as hidden: one line
    // per trigger and reason per run.
    private static readonly HashSet<(Trigger, string)> _loggedStillHidden = new();

    // Processes already logged as left on the panel after a desktop switch.
    private static readonly HashSet<string> _loggedDesktopSwitch = new(StringComparer.OrdinalIgnoreCase);

    private readonly PanelUnmaximizedWindows _leftUnmaximized = new();
    private readonly PanelSwitchedAwayWindows _switchedAway = new();
    private readonly VirtualDesktopQuery _desktops = new();
    private readonly SynchronizationContext? _loop = SynchronizationContext.Current;
    private readonly IntPtr _kioskHwnd;
    // Bounds, not the HMONITOR: Windows issues a new handle when displays sleep
    // or re-enumerate, and a stored one then silently matches nothing.
    // The id confirms that the monitor at those bounds is still the panel.
    private readonly PanelGuardGeometry.GuardedPanel _panel;
    private readonly uint _ownProcessId;
    private IntPtr _hookSystem;
    private IntPtr _hookObject;
    private IntPtr _hookMinimizeEnd;
    private IntPtr _hookCloak;
    private bool _disposed;

    private PanelMonitorGuard(IntPtr kioskHwnd, PanelGuardGeometry.GuardedPanel panel)
    {
        _guardId = Interlocked.Increment(ref _nextGuardId);
        _kioskHwnd = kioskHwnd;
        _panel = panel;
        _ownProcessId = (uint)Environment.ProcessId;
    }

    /// <summary>
    /// Begin guarding the monitor the kiosk window sits on. With no unguarded
    /// display to evict onto, windows stay put until one appears. Without a
    /// hardware id for the panel, nothing is ever moved.
    /// </summary>
    public static PanelMonitorGuard Start(IntPtr kioskHwnd, MonitorInfo panel, string stableDisplayId)
    {
        var guard = new PanelMonitorGuard(kioskHwnd, new(ToBox(panel.Bounds), stableDisplayId));
        _active[guard._guardId] = guard;
        guard.InstallHooks();
        Sweep(Trigger.Start);

        var b = panel.Bounds;
        var at = $"panel={b.Left},{b.Top} {b.Width}x{b.Height}";
        if (!DisplayIdentity.IsHardwareId(stableDisplayId))
            Log.Warn($"panel-guard started {at}; the panel has no hardware id, windows are left in place");
        else if (guard.FindTarget(guard._panel.Bounds) is { } f)
            Log.Info($"panel-guard started {at} fallbackWork={f.Left},{f.Top} {f.Width}x{f.Height}");
        else
            Log.Warn($"panel-guard started {at}; no eviction target yet");
        return guard;
    }

    /// <summary>Seed <see cref="_sessionLocked"/> at process start. WTS
    /// notifications deliver only transitions, so a guard created while the
    /// session is already locked (service respawn, kiosk watchdog recreate)
    /// would otherwise sweep lock windows off the panel.</summary>
    public static void InitializeSessionLockState()
    {
        _sessionLocked = QuerySessionLocked();
        if (_sessionLocked) Log.Info("panel-guard: session locked at startup; evictions suspended");
    }

    public static bool IsSessionLocked => _sessionLocked;

    /// <summary>Handles WM_WTSSESSION_CHANGE (forwarded by the marshaler
    /// window). Unlock re-sweeps every guard so a window that landed on a
    /// panel during the locked span is relocated once it matters.</summary>
    public static void OnSessionChange(IntPtr wParam)
    {
        switch ((int)wParam)
        {
            case Native.WTS_SESSION_LOCK:
                _sessionLocked = true;
                Log.Info("panel-guard: session locked; evictions suspended");
                break;
            case Native.WTS_SESSION_UNLOCK:
                _sessionLocked = false;
                Log.Info("panel-guard: session unlocked; evictions resumed");
                SweepAndLog(Trigger.Unlock);
                break;
        }
    }

    /// <summary>Re-sweeps after a display change. Call once the kiosks are
    /// reconciled with the new layout, so the guard of a connected panel holds
    /// its current bounds. An absent panel's guard can still hold the old ones;
    /// the identity check stops it. While locked this does nothing; the unlock
    /// sweep covers it.</summary>
    public static void OnDisplaysReconciled()
    {
        if (!_sessionLocked) SweepAndLog(Trigger.DisplayChange);
    }

    private static void SweepAndLog(Trigger trigger)
    {
        if (_active.IsEmpty) return;
        try { Log.Info($"panel-guard sweep trigger={trigger} relocated={Sweep(trigger)}"); }
        catch (Exception ex) { Log.Error($"panel-guard sweep trigger={trigger}: {ex.Message}"); }
    }

    private static bool QuerySessionLocked()
    {
        try
        {
            if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, Native.WTS_CURRENT_SESSION,
                    Native.WTSSessionInfoEx, out var buf, out var len) || buf == IntPtr.Zero)
                return false;
            try
            {
                if (len < (uint)sizeof(Native.WTSINFOEX_PREFIX)) return false;
                var info = *(Native.WTSINFOEX_PREFIX*)buf;
                // UNKNOWN (0xFFFFFFFF) is treated as unlocked so a failed
                // query cannot suspend evictions permanently.
                return info.Level == 1 && info.SessionFlags == Native.WTS_SESSIONSTATE_LOCK;
            }
            finally { Native.WTSFreeMemory(buf); }
        }
        catch (Exception ex)
        {
            Log.Error($"panel-guard lock-state query: {ex.Message}");
            return false;
        }
    }

    // Resolved per relocation: the layout, the work area, the primary and the
    // set of guarded monitors can all change while a guard is live.
    private Native.RECT? FindTarget(KioskBounds.Box? windowMonitor)
    {
        if (!DisplayIdentity.IsHardwareId(_panel.Id)) return null;
        var monitors = Monitors.Enumerate();
        var live = new List<PanelGuardGeometry.LiveMonitor>(monitors.Count);
        foreach (var m in monitors)
            live.Add(new(ToBox(m.Bounds), DisplayIdentity.ResolveStableId(m.DeviceName), m.Primary));
        var guarded = new List<PanelGuardGeometry.GuardedPanel>();
        foreach (var kv in _active)
            if (!kv.Value._disposed) guarded.Add(kv.Value._panel);
        var i = PanelGuardGeometry.EvictionTarget(windowMonitor, _panel, live, guarded);
        return i < 0 ? null : monitors[i].WorkArea;
    }

    private static KioskBounds.Box ToBox(Native.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);

    private static KioskBounds.Box? MonitorBoundsOf(IntPtr hwnd)
    {
        var info = new Native.MonitorInfoNative { cbSize = Marshal.SizeOf<Native.MonitorInfoNative>() };
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        return Native.GetMonitorInfoW(monitor, ref info) ? ToBox(info.rcMonitor) : null;
    }

    private void InstallHooks()
    {
        const uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
        // One hook spans the SYSTEM band (foreground .. move/size-end), a
        // second covers OBJECT_SHOW. The in-between IDs
        // (menu/capture/move-start) are delivered but ignored. MINIMIZEEND and
        // CLOAKED..UNCLOAKED get their own hooks, so no other IDs arrive with them.
        _hookSystem = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_MOVESIZEEND,
            IntPtr.Zero, &OnWinEvent, 0, 0, flags);
        _hookObject = Native.SetWinEventHook(
            Native.EVENT_OBJECT_SHOW, Native.EVENT_OBJECT_SHOW,
            IntPtr.Zero, &OnWinEvent, 0, 0, flags);
        Log.Info($"panel-guard hooks installed system=0x{_hookSystem:X} object=0x{_hookObject:X}");
        _hookMinimizeEnd = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, &OnWinEvent, 0, 0, flags);
        _hookCloak = Native.SetWinEventHook(
            Native.EVENT_OBJECT_CLOAKED, Native.EVENT_OBJECT_UNCLOAKED,
            IntPtr.Zero, &OnWinEvent, 0, 0, flags);
        if (_hookMinimizeEnd == IntPtr.Zero || _hookCloak == IntPtr.Zero)
            Log.Warn($"panel-guard hook missing minimizeEnd=0x{_hookMinimizeEnd:X} cloak=0x{_hookCloak:X}");
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (hwnd == IntPtr.Zero) return;
        // Whole-window events only - drop carets, cursors, scrollbars, and
        // child-control sub-objects that share the OBJECT event band.
        if (idObject != Native.OBJID_WINDOW || idChild != Native.CHILDID_SELF) return;
        // Act only on "window came to rest" events; ignore the other IDs in
        // the hooked SYSTEM band (move/size-start, menu, capture, …).
        Trigger trigger;
        switch (ev)
        {
            case Native.EVENT_SYSTEM_FOREGROUND: trigger = Trigger.Foreground; break;
            case Native.EVENT_SYSTEM_MOVESIZEEND: trigger = Trigger.MoveEnd; break;
            case Native.EVENT_OBJECT_SHOW: trigger = Trigger.Show; break;
            case Native.EVENT_SYSTEM_MINIMIZEEND: trigger = Trigger.MinimizeEnd; break;
            case Native.EVENT_OBJECT_UNCLOAKED: trigger = Trigger.Uncloaked; break;
            case Native.EVENT_OBJECT_CLOAKED: trigger = Trigger.Cloaked; break;
            default: return;
        }

        foreach (var kv in _active)
        {
            var g = kv.Value;
            if (g._disposed) continue;
            try
            {
                if (trigger == Trigger.Cloaked) g.AskIfSwitchedAway(hwnd);
                else g.EvaluateAndEvict(hwnd, trigger, g.StaysAfterSwitch(hwnd, trigger, eventTime));
            }
            catch (Exception ex) { Log.Error($"panel-guard OnWinEvent: {ex.Message}"); }
        }
    }

    /// <summary>Evict anything already sitting on a guarded monitor (e.g. an
    /// app the user left maximized there before the kiosk launched). One
    /// EnumWindows pass; the callback evaluates every active guard. Returns
    /// how many windows were relocated.</summary>
    private static int Sweep(Trigger trigger)
    {
        var pass = new SweepPass { Trigger = trigger };
        Native.EnumWindows(&OnEnumWindow, (IntPtr)(&pass));
        return pass.Relocated;
    }

    private struct SweepPass
    {
        public Trigger Trigger;
        public int Relocated;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int OnEnumWindow(IntPtr hwnd, IntPtr lParam)
    {
        var pass = (SweepPass*)lParam;
        foreach (var kv in _active)
        {
            var g = kv.Value;
            if (g._disposed) continue;
            try
            {
                if (pass->Trigger == Trigger.Start) g.AskIfSwitchedAway(hwnd);
                if (g.EvaluateAndEvict(hwnd, pass->Trigger)) pass->Relocated++;
            }
            catch (Exception ex) { Log.Error($"panel-guard sweep: {ex.Message}"); }
        }
        return 1; // TRUE - continue enumeration
    }

    // Only queues the question: a COM call inside a WinEvent callback lets the
    // next events in before this one is done.
    private void AskIfSwitchedAway(IntPtr hwnd)
    {
        if (_loop is null || hwnd == _kioskHwnd || Native.GetAncestor(hwnd, Native.GA_ROOT) != hwnd) return;
        if (!PanelGuardGeometry.IsOnPanel(MonitorBoundsOf(hwnd), _panel.Bounds)) return;
        if (!ShouldEvict(hwnd, Trigger.Cloaked, out var windowClass, out _)) return;
        if (!MayMove(hwnd, Trigger.Uncloaked, windowClass)) return;
        _switchedAway.Prune(OwnerOf);
        _switchedAway.Ask(hwnd, OwnerOf(hwnd));
        _loop.Post(static guard => ((PanelMonitorGuard)guard!).AnswerQuestions(), this);
    }

    private void AnswerQuestions()
    {
        while (!_disposed && _switchedAway.NextQuestion() is { } question)
        {
            var onCurrent = _desktops.IsOnCurrentDesktop(question.Hwnd);
            _switchedAway.Answer(question, onCurrent, OwnerOf(question.Hwnd));
        }
    }

    // Whether this event is part of a window's return from another desktop.
    // Bound to a window that sat on the panel before the switch, so it cannot
    // keep an opening app there: a window that is shown anew is forgotten.
    private bool StaysAfterSwitch(IntPtr hwnd, Trigger trigger, uint eventTime)
    {
        if (_switchedAway.Count == 0) return false;
        var root = Native.GetAncestor(hwnd, Native.GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        if (trigger == Trigger.Uncloaked)
            return root == hwnd && _switchedAway.TakeReturn(root, OwnerOf(root), eventTime);
        if (trigger == Trigger.Foreground || (trigger == Trigger.Show && root != hwnd))
            return _switchedAway.IsReturning(root, OwnerOf(root), eventTime);
        _switchedAway.Forget(root);
        return false;
    }

    // 0 for a window that no longer exists.
    private static uint OwnerOf(IntPtr hwnd)
        => Native.GetWindowThreadProcessId(hwnd, out var pid) == 0 ? 0 : pid;

    private bool EvaluateAndEvict(IntPtr hwnd, Trigger trigger, bool staysAfterSwitch = false)
    {
        if (_sessionLocked) return false;
        var root = Native.GetAncestor(hwnd, Native.GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        if (root == _kioskHwnd) return false;
        if (trigger == Trigger.Foreground) MaximizeIfLeftUnmaximized(root);
        else if (trigger == Trigger.MoveEnd) _leftUnmaximized.Forget(root);
        // Is the window actually on the panel? Use the same nearest-monitor
        // rule Windows uses to assign a window to a display, so we agree with
        // the OS about which monitor "owns" it. Checked before ShouldEvict:
        // that predicate ends in a process-image query only windows resting
        // on the panel should pay.
        var windowMonitor = MonitorBoundsOf(root);
        if (!PanelGuardGeometry.IsOnPanel(windowMonitor, _panel.Bounds)) return false;
        if (!ShouldEvict(root, trigger, out var windowClass, out var process)) return false;
        if (!MayMove(root, trigger, windowClass)) return false;
        if (staysAfterSwitch)
        {
            if (_loggedDesktopSwitch.Add(process ?? "?"))
                Log.Info($"panel-guard left in place after a desktop switch trigger={trigger} class={windowClass} proc={process ?? "?"}; further ones are not logged");
            return false;
        }
        // Last: this enumerates every display.
        if (FindTarget(windowMonitor) is not { } work) return false;
        Relocate(root, work, trigger, $"class={windowClass} proc={process ?? "?"}");
        return true;
    }

    private bool MayMove(IntPtr hwnd, Trigger trigger, string windowClass)
    {
        var style = (uint)Native.GetWindowLongW(hwnd, Native.GWL_STYLE);
        var hasFrame = (style & Native.WS_CAPTION) == Native.WS_CAPTION || (style & Native.WS_THICKFRAME) != 0;
        var isFullscreen = Native.GetWindowRect(hwnd, out var r)
            && PanelGuardRules.IsFullscreen(ToBox(r), _panel.Bounds, hasFrame);
        var noActivate = (Native.GetWindowLongW(hwnd, Native.GWL_EXSTYLE) & Native.WS_EX_NOACTIVATE) != 0;
        var hasOwner = Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero;
        return PanelGuardRules.MayMove(trigger, hasOwner, noActivate, isFullscreen, windowClass);
    }

    private void MaximizeIfLeftUnmaximized(IntPtr hwnd)
    {
        if (_leftUnmaximized.Count == 0) return;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        var state = new PanelUnmaximizedWindows.State(pid,
            IsActive: Native.GetForegroundWindow() == hwnd,
            IsMinimized: Native.IsIconic(hwnd),
            IsOnPanel: PanelGuardGeometry.IsOnPanel(MonitorBoundsOf(hwnd), _panel.Bounds),
            ButtonHeld: Native.GetAsyncKeyState(Native.VK_LBUTTON) < 0 || Native.GetAsyncKeyState(Native.VK_RBUTTON) < 0);
        if (!_leftUnmaximized.TakeForMaximize(hwnd, Environment.TickCount64, state, out var refused))
        {
            if (refused is not null) Log.Info($"panel-guard not maximized again hwnd=0x{hwnd:X} reason={refused}");
            return;
        }
        Native.ShowWindow(hwnd, Native.SW_SHOWMAXIMIZED);
        Log.Info($"panel-guard maximized again hwnd=0x{hwnd:X} trigger={Trigger.Foreground}");
    }

    private bool ShouldEvict(IntPtr hwnd, Trigger trigger, out string windowClass, out string? process)
    {
        windowClass = "";
        process = null;
        // Foreign windows only. The hooks set SKIPOWNPROCESS, but the
        // EnumWindows sweep does not filter by process, so re-check cheaply.
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == _ownProcessId) return false;

        if (!Native.IsWindow(hwnd) || !Native.IsWindowVisible(hwnd)) return false;
        // minimized: off-screen sentinel coords
        var stillHidden = Native.IsIconic(hwnd) ? "minimized" : null;

        var exStyle = (uint)Native.GetWindowLongW(hwnd, Native.GWL_EXSTYLE);
        if ((exStyle & (uint)Native.WS_EX_TOOLWINDOW) != 0) return false; // helper/tray windows

        // Skip windows DWM is cloaking (suspended UWP, or on another virtual
        // desktop) - relocating an invisible window is wrong and pointless.
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            stillHidden ??= "cloaked";
        // Asked about while cloaked; a minimized window keeps its own rule.
        if (trigger == Trigger.Cloaked)
        {
            if (stillHidden != "cloaked") return false;
        }
        else if (stillHidden is not null && !PanelGuardRules.IsReturn(trigger)) return false;

        Span<char> cls = stackalloc char[64];
        int n;
        fixed (char* p = cls) n = Native.GetClassNameW(hwnd, p, cls.Length);
        if (n > 0)
        {
            var name = cls.Slice(0, n);
            if (PanelGuardRules.IsShellClass(name)) return false;
            windowClass = name.ToString();
        }

        // The lock notification and the lock window's own SHOW event arrive
        // through the same message queue with no ordering guarantee, so
        // lock-experience processes are exempt regardless of _sessionLocked.
        process = ProcessName(pid);
        if (PanelGuardRules.IsLockScreenProcess(process)) return false;
        var shellSurface = PanelExplorerRule.IsShellSurface(process, windowClass);
        if (trigger == Trigger.Cloaked) return !shellSurface;
        if (stillHidden is not null)
        {
            if (!shellSurface && MayMove(hwnd, trigger, windowClass) && _loggedStillHidden.Add((trigger, stillHidden)))
                Log.Info($"panel-guard skipped trigger={trigger} still={stillHidden} class={windowClass} proc={process ?? "?"}; further ones are not logged");
            return false;
        }
        if (shellSurface)
        {
            if (_loggedShellSurfaces.Add(windowClass))
                Log.Info($"panel-guard left in place class={windowClass} proc={process}; further ones are not logged");
            return false;
        }
        return true;
    }

    /// <summary>File name of the process image, or null when it cannot be read.</summary>
    private static string? ProcessName(uint pid)
    {
        var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            Span<char> path = stackalloc char[512];
            uint len = (uint)path.Length;
            fixed (char* p = path)
            {
                if (!Native.QueryFullProcessImageNameW(h, 0, p, ref len)) return null;
            }
            var name = path.Slice(0, (int)len);
            int slash = name.LastIndexOf('\\');
            return name.Slice(slash + 1).ToString();
        }
        finally { Native.CloseHandle(h); }
    }

    private void Relocate(IntPtr hwnd, Native.RECT work, Trigger trigger, string source)
    {
        // SetWindowPlacement on an already-maximized window updates its stored
        // restore rect but does NOT move the maximized window to another
        // monitor - Windows only re-picks the maximize monitor across a
        // restore→maximize transition. So for a maximized window: restore it,
        // move the windowed frame onto the fallback, then re-maximize there.
        bool wasMaximized = Native.IsZoomed(hwnd);
        bool keepInactive = PanelGuardRules.KeepInactive(trigger, Native.GetForegroundWindow() == hwnd);
        if (wasMaximized) Native.ShowWindow(hwnd, keepInactive ? Native.SW_SHOWNOACTIVATE : Native.SW_RESTORE);

        Native.GetWindowRect(hwnd, out var r);
        var (left, top) = PanelGuardGeometry.ClampTopLeft(
            r.Left, r.Top, r.Width, r.Height,
            work.Left, work.Top, work.Right, work.Bottom);
        Native.SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

        if (wasMaximized && !keepInactive)
        {
            Native.ShowWindow(hwnd, Native.SW_SHOWMAXIMIZED);
            Log.Info($"panel-guard relocated maximized hwnd=0x{hwnd:X} -> {left},{top} trigger={trigger} {source}");
        }
        else
        {
            if (wasMaximized)
            {
                Native.GetWindowThreadProcessId(hwnd, out var pid);
                _leftUnmaximized.Remember(hwnd, pid, Environment.TickCount64);
            }
            Log.Info($"panel-guard relocated hwnd=0x{hwnd:X} -> {left},{top} trigger={trigger} {source}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // UnhookWinEvent must run on the thread that called SetWinEventHook -
        // both happen on the message-loop thread (kiosk ctor / kiosk dispose).
        if (_hookSystem != IntPtr.Zero) { Native.UnhookWinEvent(_hookSystem); _hookSystem = IntPtr.Zero; }
        if (_hookObject != IntPtr.Zero) { Native.UnhookWinEvent(_hookObject); _hookObject = IntPtr.Zero; }
        if (_hookMinimizeEnd != IntPtr.Zero) { Native.UnhookWinEvent(_hookMinimizeEnd); _hookMinimizeEnd = IntPtr.Zero; }
        if (_hookCloak != IntPtr.Zero) { Native.UnhookWinEvent(_hookCloak); _hookCloak = IntPtr.Zero; }
        _leftUnmaximized.Clear();
        _switchedAway.Clear();
        _desktops.Dispose();
        _active.TryRemove(_guardId, out _);
        Log.Info("panel-guard disposed");
    }
}
