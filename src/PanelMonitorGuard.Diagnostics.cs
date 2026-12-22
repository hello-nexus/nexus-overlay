using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nexus.Overlay.Win32;

namespace Nexus.Overlay;

/// <summary>
/// Log-only half of the guard: records how windows reach a panel without an
/// event the guard acts on. Nothing here may move, show or activate a window.
/// Lines carry a process file name at most, never a title or path. Runs on the
/// message-loop thread like the rest of the guard.
/// </summary>
internal sealed unsafe partial class PanelMonitorGuard
{
    // Kept across guard restarts: switching the setting off and on is what
    // reveals a missed window, and its history is from the guard before.
    private static readonly PanelGuardHistory _history = new(512);
    private static readonly LineBudget _windowLines = new(perWindow: 12, total: 400);
    // Separate, so earlier lines cannot use up what a relocation needs.
    private static readonly LineBudget _relocationLines = new(perWindow: 12, total: 200);
    private static readonly LineBudget _summaryLines = new(perWindow: 500, total: 500);

    private static IntPtr _hookMinimizeEnd;
    private static IntPtr _hookUncloaked;
    private static (long Count, DateTime Last) _systemEvents, _showEvents, _diagnosticEvents;

    private static void InstallDiagnosticHooks()
    {
        if (_hookMinimizeEnd != IntPtr.Zero || _hookUncloaked != IntPtr.Zero) return;
        const uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
        _hookMinimizeEnd = Native.SetWinEventHook(
            Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, &OnDiagnosticEvent, 0, 0, flags);
        _hookUncloaked = Native.SetWinEventHook(
            Native.EVENT_OBJECT_UNCLOAKED, Native.EVENT_OBJECT_UNCLOAKED,
            IntPtr.Zero, &OnDiagnosticEvent, 0, 0, flags);
        Log.Info($"panel-diag hooks installed minimizeEnd=0x{_hookMinimizeEnd:X} uncloaked=0x{_hookUncloaked:X}");
    }

    private static void RemoveDiagnosticHooks()
    {
        if (_hookMinimizeEnd != IntPtr.Zero) { Native.UnhookWinEvent(_hookMinimizeEnd); _hookMinimizeEnd = IntPtr.Zero; }
        if (_hookUncloaked != IntPtr.Zero) { Native.UnhookWinEvent(_hookUncloaked); _hookUncloaked = IntPtr.Zero; }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static void OnDiagnosticEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        _diagnosticEvents = (_diagnosticEvents.Count + 1, DateTime.UtcNow);
        if (hwnd == IntPtr.Zero || idObject != Native.OBJID_WINDOW || idChild != Native.CHILDID_SELF) return;
        NoteEvent(hwnd, ev);
    }

    private static void NoteHookAlive(uint ev)
    {
        if (ev == Native.EVENT_OBJECT_SHOW) _showEvents = (_showEvents.Count + 1, DateTime.UtcNow);
        else _systemEvents = (_systemEvents.Count + 1, DateTime.UtcNow);
    }

    private static string HooksAlive()
    {
        static string One((long Count, DateTime Last) e)
            => e.Count == 0 ? "0" : $"{e.Count}@{PanelGuardHistory.Stamp(e.Last)}";
        return $"events system={One(_systemEvents)} show={One(_showEvents)} minimizeEnd+uncloaked={One(_diagnosticEvents)}";
    }

    private static void NoteEvent(IntPtr hwnd, uint ev)
    {
        try
        {
            if (Observe(hwnd) is not { } state) return;
            var kind = ev switch
            {
                Native.EVENT_SYSTEM_FOREGROUND => GuardEvent.Foreground,
                Native.EVENT_SYSTEM_MOVESIZEEND => GuardEvent.MoveEnd,
                Native.EVENT_SYSTEM_MINIMIZEEND => GuardEvent.MinimizeEnd,
                Native.EVENT_OBJECT_UNCLOAKED => GuardEvent.Uncloaked,
                _ => GuardEvent.Show,
            };
            _history.NoteEvent(hwnd, kind, state, DateTime.UtcNow);
            // Windows parks its own windows on the panel while locked; the
            // history has them, the log does not need them.
            if (kind is GuardEvent.MinimizeEnd or GuardEvent.Uncloaked && state.Place == WindowPlace.Panel && !_sessionLocked)
                Write(_windowLines, hwnd, $"panel-diag event={kind} hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state}");
        }
        catch (Exception ex) { Log.Error($"panel-diag event: {ex.Message}"); }
    }

    private static void NoteSwept(IntPtr hwnd, WindowState? before, bool moved, Trigger trigger)
    {
        // Most of what EnumWindows returns is hidden and says nothing.
        if (before is not { Skip: not ("own" or "hidden") } state) return;
        try
        {
            if (!moved && state.Place != WindowPlace.Elsewhere && !_sessionLocked)
                Write(_windowLines, hwnd,
                    $"panel-diag sweep trigger={trigger} skipped hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state}{(state.Skip is null ? " (panel id not confirmed, or no target)" : "")} {_history.Describe(hwnd)}");
            _history.NoteSweep(hwnd, trigger.ToString(), state, DateTime.UtcNow);
        }
        catch (Exception ex) { Log.Error($"panel-diag sweep: {ex.Message}"); }
    }

    private static void LogSweepEnd(Trigger trigger, int relocated)
        => Write(_summaryLines, IntPtr.Zero, $"panel-diag sweep trigger={trigger} relocated={relocated} locked={_sessionLocked} {HooksAlive()}");

    private static void LogDisposed()
        => Write(_summaryLines, IntPtr.Zero, $"panel-diag dispose {HooksAlive()}");

    private static void LogRelocated(IntPtr hwnd, bool wasMaximized, Trigger trigger)
    {
        try
        {
            Write(_relocationLines, hwnd,
                $"panel-diag relocated hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} trigger={trigger} state={(wasMaximized ? "maximized" : "normal")} {_history.Describe(hwnd)}");
        }
        catch (Exception ex) { Log.Error($"panel-diag relocated: {ex.Message}"); }
    }

    private static void Write(LineBudget budget, IntPtr hwnd, string line)
    {
        var verdict = budget.Take(hwnd);
        if (verdict == LineVerdict.Drop) return;
        Log.Info(verdict == LineVerdict.WriteLast ? line + " (line limit reached)" : line);
    }

    private static string ProcessOf(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return ProcessFileName(pid) ?? "?";
    }

    // Null for a child control. By bounds only: the hardware id check costs a
    // display enumeration, and this runs for every event.
    private static WindowState? Observe(IntPtr hwnd)
    {
        try
        {
            var root = Native.GetAncestor(hwnd, Native.GA_ROOT);
            if (root != IntPtr.Zero && root != hwnd) return null;
            var place = PlaceOf(hwnd);
            return new(place, SkipReason(hwnd, (uint)Environment.ProcessId, checkProcess: place == WindowPlace.Panel));
        }
        catch (Exception ex)
        {
            Log.Error($"panel-diag observe: {ex.Message}");
            return null;
        }
    }

    private static WindowPlace PlaceOf(IntPtr hwnd)
    {
        KioskBounds.Box? monitor;
        if (Native.IsIconic(hwnd))
        {
            // A minimized window reports a parked position, so use where it
            // would restore to. Those are workspace coordinates, off by at most
            // a taskbar docked left or top.
            var wp = new Native.WINDOWPLACEMENT { length = (uint)sizeof(Native.WINDOWPLACEMENT) };
            if (!Native.GetWindowPlacement(hwnd, ref wp)) return WindowPlace.Unknown;
            var restore = wp.rcNormalPosition;
            monitor = BoundsOf(Native.MonitorFromRect(ref restore, Native.MONITOR_DEFAULTTONEAREST));
        }
        else monitor = MonitorBoundsOf(hwnd);
        if (monitor is null) return WindowPlace.Unknown;
        foreach (var kv in _active)
            if (!kv.Value._disposed && PanelGuardGeometry.IsOnPanel(monitor, kv.Value._panel.Bounds)) return WindowPlace.Panel;
        return WindowPlace.Elsewhere;
    }
}
