using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Overlay;

internal enum GuardEvent { Show, Foreground, MoveEnd, MinimizeEnd, Uncloaked }

internal enum WindowPlace { Elsewhere, Panel, Unknown }

/// <summary>
/// Where a window was and why the guard would leave it alone; a null skip
/// reason means it would be moved. The monitor is in the text because
/// "elsewhere" only means no guard's bounds matched, and those can be old.
/// </summary>
internal readonly record struct WindowState(WindowPlace Place, string? Skip, KioskBounds.Box? Monitor, uint ProcessId)
{
    /// <summary>Off the panel, these are menus, tooltips and helpers, not app windows.</summary>
    public bool IsTransientOffPanel
        => Place != WindowPlace.Panel && Skip is { } s && (s is "hidden" or "own" || s.StartsWith("filtered:", StringComparison.Ordinal));

    public bool WouldMove => Place == WindowPlace.Panel && Skip is null;

    public override string ToString() => $"{Place.ToString().ToLowerInvariant()}/{Skip ?? "movable"} mon={Text(Monitor)}";

    public static string Text(KioskBounds.Box? b)
        => b is { } m ? $"{m.Left},{m.Top},{m.Right - m.Left}x{m.Bottom - m.Top}" : "?";
}

/// <summary>
/// What <see cref="PanelMonitorGuard"/> saw of each window, for the log only.
/// Keeps the most recently seen windows and nothing that identifies them beyond
/// the handle and process id. No Win32 dependency, so unit-testable on any platform.
/// </summary>
internal sealed class PanelGuardHistory(int maxWindows)
{
    private sealed class Entry(uint processId, bool mayHaveLostEarlier)
    {
        public readonly uint ProcessId = processId;
        public readonly bool MayHaveLostEarlier = mayHaveLostEarlier;
        public DateTime Seen;
        public readonly DateTime?[] Events = new DateTime?[Enum.GetValues<GuardEvent>().Length];
        public (GuardEvent Event, DateTime At, WindowState State)? LastEvent;
        public (string Trigger, DateTime At, WindowState State, bool Moved)? LastSweep;
        public (string Trigger, DateTime At, WindowState After)? LastMove;
    }

    private readonly Dictionary<long, Entry> _windows = new();
    private long _dropped;

    public int Count => _windows.Count;

    public void NoteEvent(long window, GuardEvent ev, WindowState state, DateTime at)
    {
        if (Get(window, state, at) is not { } e) return;
        e.Events[(int)ev] = at;
        e.LastEvent = (ev, at, state);
    }

    public void NoteSweep(long window, string trigger, WindowState state, bool moved, DateTime at)
    {
        if (Get(window, state, at) is { } e) e.LastSweep = (trigger, at, state, moved);
    }

    public void NoteMove(long window, string trigger, WindowState after, DateTime at)
    {
        if (Get(window, after, at) is { } e) e.LastMove = (trigger, at, after);
    }

    /// <summary>
    /// The window's last event, sweep and move, then the last time of each event
    /// kind. "none" means none was recorded; "lost" means there may have been one
    /// in an entry dropped to stay within the window limit.
    /// </summary>
    public string Describe(long window, uint processId)
    {
        var e = _windows.GetValueOrDefault(window);
        if (e is not null && IsReused(e, processId)) e = null;
        var missing = (e?.MayHaveLostEarlier ?? _dropped > 0) ? "lost" : "none";
        var s = new StringBuilder("lastEvent=");
        if (e?.LastEvent is { } ev) s.Append($"{ev.Event}@{Stamp(ev.At)} was={ev.State}"); else s.Append(missing);
        s.Append(" lastSweep=");
        if (e?.LastSweep is { } sw) s.Append($"{sw.Trigger}@{Stamp(sw.At)} was={sw.State}{(sw.Moved ? " moved" : "")}"); else s.Append(missing);
        if (e?.LastMove is { } mv) s.Append($" lastMove={mv.Trigger}@{Stamp(mv.At)} after={mv.After}");
        if (e is not null)
            foreach (var kind in Enum.GetValues<GuardEvent>())
                if (e.Events[(int)kind] is { } at) s.Append($" {kind}@{Stamp(at)}");
        if (_dropped > 0) s.Append($" windowsDropped={_dropped}");
        return s.ToString();
    }

    public static string Stamp(DateTime at) => at.ToString("MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    // Null for a transient window that is not already tracked.
    private Entry? Get(long window, WindowState state, DateTime at)
    {
        if (_windows.TryGetValue(window, out var e) && IsReused(e, state.ProcessId))
        {
            _windows.Remove(window);
            e = null;
        }
        if (e is null)
        {
            if (state.IsTransientOffPanel) return null;
            if (_windows.Count >= maxWindows) DropOldest();
            _windows[window] = e = new Entry(state.ProcessId, _dropped > 0);
        }
        e.Seen = at;
        return e;
    }

    // Zero is a window that is already gone, not a new owner.
    private static bool IsReused(Entry e, uint processId)
        => processId != 0 && e.ProcessId != 0 && e.ProcessId != processId;

    private void DropOldest()
    {
        long oldest = 0;
        var seen = DateTime.MaxValue;
        foreach (var kv in _windows)
            if (kv.Value.Seen < seen) (oldest, seen) = (kv.Key, kv.Value.Seen);
        _windows.Remove(oldest);
        _dropped++;
    }
}

internal enum LineVerdict { Write, WriteLast, Drop }

/// <summary>Caps log lines per window and in total. Only windows that got a line are remembered, so the total cap bounds it.</summary>
internal sealed class LineBudget(int perWindow, int total)
{
    private readonly Dictionary<long, int> _used = new();
    private int _total;

    /// <summary>WriteLast marks the final line for this window or for the whole run.</summary>
    public LineVerdict Take(long window)
    {
        var used = _used.GetValueOrDefault(window);
        if (_total >= total || used >= perWindow) return LineVerdict.Drop;
        _used[window] = ++used;
        _total++;
        return used == perWindow || _total == total ? LineVerdict.WriteLast : LineVerdict.Write;
    }
}
