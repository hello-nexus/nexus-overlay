using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    // Separate, so windows Windows parks on the panel while locked use up nothing else.
    private static readonly LineBudget _lockedLines = new(perWindow: 3, total: 100);
    // Separate, so a window's other lines cannot use up the one that says it was missed.
    private static readonly LineBudget _leftLines = new(perWindow: 12, total: 200);
    private static readonly LineBudget _summaryLines = new(perWindow: 500, total: 500);

    private static IntPtr _hookMinimizeEnd;
    private static IntPtr _hookUncloaked;
    private static (long Count, DateTime Last) _systemEvents, _showEvents, _minimizeEndEvents, _uncloakedEvents;

    // Every top-level window at the last check, replaced by each check.
    private static Dictionary<IntPtr, PanelStay> _stays = new();
    private static Dictionary<IntPtr, PanelStay> _nextStays = new();
    private static (long Count, DateTime? Last, double MaxMs) _checks;

    /// <summary>
    /// Logs a window that stays on a panel although the guard could move it.
    /// Called from the state poll, so it stops while the service is unreachable;
    /// the check time on the other panel-diag lines then falls behind. Reads the
    /// event and sweep history but never writes to it.
    /// </summary>
    public static void CheckLeftOnPanel()
    {
        var now = DateTime.UtcNow;
        if (_sessionLocked || _active.IsEmpty || !PanelStay.IsDue(_checks.Last, now)) return;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var pass = new CheckPass { Now = now, Previous = _checks.Last };
            _checks = (_checks.Count + 1, now, _checks.MaxMs);
            _nextStays.Clear();
            Native.EnumWindows(&OnCheckWindow, (IntPtr)(&pass));
            (_stays, _nextStays) = (_nextStays, _stays);
            _checks.MaxMs = Math.Max(_checks.MaxMs, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) { Log.Error($"panel-diag check: {ex.Message}"); }
    }

    private struct CheckPass
    {
        public DateTime Now;
        public DateTime? Previous;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int OnCheckWindow(IntPtr hwnd, IntPtr lParam)
    {
        try
        {
            var pass = (CheckPass*)lParam;
            var seen = ObserveForCheck(hwnd);
            PanelStay? known = _stays.TryGetValue(hwnd, out var k) ? k : null;
            var (next, log) = PanelStay.Step(known, seen, pass->Previous, pass->Now);
            _nextStays[hwnd] = next;
            if (log) LogLeft(hwnd, seen, next);
        }
        catch (Exception ex) { Log.Error($"panel-diag check: {ex.Message}"); }
        return 1; // TRUE - continue enumeration
    }

    private static void LogLeft(IntPtr hwnd, WindowState seen, PanelStay stay)
        => Write(_leftLines, hwnd,
            () => $"panel-diag left on panel hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={(Native.IsZoomed(hwnd) ? "maximized" : "normal")} mon={WindowState.Text(seen.Monitor)} {stay.Describe()} target={NoTargetReason(seen) ?? "ok"} {_history.Describe(hwnd, seen.ProcessId)} {HooksAlive()}");

    // Cheapest first: hidden windows stop at one call, windows off the panel at
    // their monitor. Only a window on a panel gets the full filter, whose
    // process query comes last.
    private static WindowState ObserveForCheck(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (!Native.IsWindowVisible(hwnd)) return new(WindowPlace.Unknown, "hidden", null, pid);
        var monitor = MonitorNowOrRestored(hwnd);
        var place = PlaceOf(monitor);
        return new(place, place == WindowPlace.Panel ? SkipReason(hwnd, (uint)Environment.ProcessId) : null, monitor, pid);
    }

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
        if (ev == Native.EVENT_OBJECT_UNCLOAKED) _uncloakedEvents = (_uncloakedEvents.Count + 1, DateTime.UtcNow);
        else _minimizeEndEvents = (_minimizeEndEvents.Count + 1, DateTime.UtcNow);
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
        return $"events system={One(_systemEvents)} show={One(_showEvents)} minimizeEnd={One(_minimizeEndEvents)} uncloaked={One(_uncloakedEvents)} checks={(_checks.Last is { } at ? $"{_checks.Count}@{PanelGuardHistory.Stamp(at)}" : "0")} checkMaxMs={_checks.MaxMs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static WindowState? NoteEvent(IntPtr hwnd, uint ev)
    {
        try
        {
            if (Observe(hwnd) is not { } state) return null;
            var kind = ev switch
            {
                Native.EVENT_SYSTEM_FOREGROUND => GuardEvent.Foreground,
                Native.EVENT_SYSTEM_MOVESIZEEND => GuardEvent.MoveEnd,
                Native.EVENT_SYSTEM_MINIMIZEEND => GuardEvent.MinimizeEnd,
                Native.EVENT_OBJECT_UNCLOAKED => GuardEvent.Uncloaked,
                _ => GuardEvent.Show,
            };
            _history.NoteEvent(hwnd, kind, state, DateTime.UtcNow);
            if (kind is GuardEvent.MinimizeEnd or GuardEvent.Uncloaked && state.Place == WindowPlace.Panel)
            {
                if (!_sessionLocked)
                    Write(_windowLines, hwnd, () => $"panel-diag event={kind} hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state}{(state.WouldMove ? " notMoved=log-only-event" : "")}");
                else if (state.WouldMove)
                    Write(_lockedLines, hwnd, () => $"panel-diag event={kind} hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state} notMoved=locked");
            }
            return state;
        }
        catch (Exception ex)
        {
            Log.Error($"panel-diag event: {ex.Message}");
            return null;
        }
    }

    private static void LogNotMoved(IntPtr hwnd, WindowState? seen, string ev)
    {
        if (seen is not { WouldMove: true } state) return;
        try
        {
            Write(_sessionLocked ? _lockedLines : _windowLines, hwnd,
                () => $"panel-diag event={ev} hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state} notMoved={WhyNotMoved(state)}");
        }
        catch (Exception ex) { Log.Error($"panel-diag not moved: {ex.Message}"); }
    }

    private static string WhyNotMoved(WindowState state)
    {
        if (_sessionLocked) return "locked";
        return NoTargetReason(state) ?? "changed-meanwhile";
    }

    private static string? NoTargetReason(WindowState state)
    {
        var live = new List<PanelGuardGeometry.LiveMonitor>();
        foreach (var m in Monitors.Enumerate())
            live.Add(new(ToBox(m.Bounds), DisplayIdentity.ResolveStableId(m.DeviceName), m.Primary));
        var guarded = new List<PanelGuardGeometry.GuardedPanel>();
        foreach (var kv in _active)
            if (!kv.Value._disposed) guarded.Add(kv.Value._panel);
        foreach (var panel in guarded)
            if (PanelGuardGeometry.IsOnPanel(state.Monitor, panel.Bounds)
                && PanelGuardGeometry.WhyNoTarget(panel, live, guarded) is { } why) return why;
        return null;
    }

    private static void NoteSwept(IntPtr hwnd, WindowState? before, bool moved, Trigger trigger)
    {
        if (before is not { Skip: not "own" } state) return;
        try
        {
            // Most of what EnumWindows returns is hidden and not worth a line.
            if (!moved && state.Place != WindowPlace.Elsewhere && state.Skip != "hidden" && !_sessionLocked)
                Write(_windowLines, hwnd,
                    () => $"panel-diag sweep trigger={trigger} skipped hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} state={state}{(state.WouldMove ? $" notMoved={WhyNotMoved(state)}" : "")} {_history.Describe(hwnd, state.ProcessId)}");
            _history.NoteSweep(hwnd, trigger.ToString(), state, moved, DateTime.UtcNow);
        }
        catch (Exception ex) { Log.Error($"panel-diag sweep: {ex.Message}"); }
    }

    private static void LogSweepEnd(Trigger trigger, int relocated)
        => Write(_summaryLines, IntPtr.Zero, () => $"panel-diag sweep trigger={trigger} relocated={relocated} locked={_sessionLocked} guarded={GuardedBounds()} {HooksAlive()}");

    private static string GuardedBounds()
    {
        var all = new List<string>();
        foreach (var kv in _active)
            if (!kv.Value._disposed) all.Add(WindowState.Text(kv.Value._panel.Bounds));
        return string.Join(";", all);
    }

    private static void LogDisposed()
        => Write(_summaryLines, IntPtr.Zero, () => $"panel-diag dispose {HooksAlive()}");

    // Never throws: it runs before the move and must not stop it.
    private static string HistoryOf(IntPtr hwnd)
    {
        try
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            return _history.Describe(hwnd, pid);
        }
        catch (Exception ex) { return $"history failed: {ex.Message}"; }
    }

    private static void LogRelocated(IntPtr hwnd, bool wasMaximized, Trigger trigger, string history, int? error)
    {
        try
        {
            var after = Observe(hwnd);
            if (after is { } a) _history.NoteMove(hwnd, trigger.ToString(), a, DateTime.UtcNow);
            if (after is { Place: WindowPlace.Elsewhere } away && _stays.TryGetValue(hwnd, out var stay))
                _stays[hwnd] = stay.MovedAway(away, DateTime.UtcNow);
            Write(_relocationLines, hwnd,
                () => $"panel-diag relocated hwnd=0x{hwnd:X} proc={ProcessOf(hwnd)} trigger={trigger} state={(wasMaximized ? "maximized" : "normal")} setPos={(error is { } e ? $"failed:{e}" : "ok")} after={after?.ToString() ?? "?"} {history}");
        }
        catch (Exception ex) { Log.Error($"panel-diag relocated: {ex.Message}"); }
    }

    // The text is built only for a line that is written.
    private static void Write(LineBudget budget, IntPtr hwnd, Func<string> line)
    {
        var verdict = budget.Take(hwnd);
        if (verdict == LineVerdict.Drop) return;
        Log.Info(verdict == LineVerdict.WriteLast ? line() + " (line limit reached)" : line());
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
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            var monitor = MonitorNowOrRestored(hwnd);
            var place = PlaceOf(monitor);
            return new WindowState(place, SkipReason(hwnd, (uint)Environment.ProcessId, checkProcess: place == WindowPlace.Panel), monitor, pid);
        }
        catch (Exception ex)
        {
            Log.Error($"panel-diag observe: {ex.Message}");
            return null;
        }
    }

    private static KioskBounds.Box? MonitorNowOrRestored(IntPtr hwnd)
    {
        if (!Native.IsIconic(hwnd)) return MonitorBoundsOf(hwnd);
        // A minimized window reports a parked position, so use where it would
        // restore to. Those are workspace coordinates, off by at most a taskbar
        // docked left or top.
        var wp = new Native.WINDOWPLACEMENT { length = (uint)sizeof(Native.WINDOWPLACEMENT) };
        if (!Native.GetWindowPlacement(hwnd, ref wp)) return null;
        var restore = wp.rcNormalPosition;
        return BoundsOf(Native.MonitorFromRect(ref restore, Native.MONITOR_DEFAULTTONEAREST));
    }

    private static WindowPlace PlaceOf(KioskBounds.Box? monitor)
    {
        if (monitor is null) return WindowPlace.Unknown;
        foreach (var kv in _active)
            if (!kv.Value._disposed && PanelGuardGeometry.IsOnPanel(monitor, kv.Value._panel.Bounds)) return WindowPlace.Panel;
        return WindowPlace.Elsewhere;
    }
}
