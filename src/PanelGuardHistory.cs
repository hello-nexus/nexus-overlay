using System;
using System.Collections.Generic;
using System.Text;

namespace Nexus.Overlay;

internal enum GuardEvent { Show, Foreground, MoveEnd, MinimizeEnd, Uncloaked }

internal enum WindowPlace { Elsewhere, Panel, Unknown }

/// <summary>Where a window was and why the guard would leave it alone; a null skip reason means it would be moved.</summary>
internal readonly record struct WindowState(WindowPlace Place, string? Skip)
{
    public override string ToString() => $"{Place.ToString().ToLowerInvariant()}/{Skip ?? "movable"}";
}

/// <summary>
/// What <see cref="PanelMonitorGuard"/> saw of each window, for the log only.
/// Keeps the most recently seen windows and nothing that identifies them beyond
/// the handle. No Win32 dependency, so unit-testable on any platform.
/// </summary>
internal sealed class PanelGuardHistory(int maxWindows)
{
    private sealed class Entry
    {
        public DateTime Seen;
        public readonly DateTime?[] Events = new DateTime?[Enum.GetValues<GuardEvent>().Length];
        public (GuardEvent Event, DateTime At, WindowState State)? LastEvent;
        public (string Trigger, DateTime At, WindowState State)? LastSweep;
    }

    private readonly Dictionary<long, Entry> _windows = new();

    public int Count => _windows.Count;

    public void NoteEvent(long window, GuardEvent ev, WindowState state, DateTime at)
    {
        var e = Get(window, at);
        e.Events[(int)ev] = at;
        e.LastEvent = (ev, at, state);
    }

    public void NoteSweep(long window, string trigger, WindowState state, DateTime at)
        => Get(window, at).LastSweep = (trigger, at, state);

    /// <summary>The window's last event and sweep, then the last time of each event kind.</summary>
    public string Describe(long window)
    {
        if (!_windows.TryGetValue(window, out var e)) return "lastEvent=none lastSweep=none";
        var s = new StringBuilder("lastEvent=");
        if (e.LastEvent is { } ev) s.Append($"{ev.Event}@{Stamp(ev.At)} was={ev.State}"); else s.Append("none");
        s.Append(" lastSweep=");
        if (e.LastSweep is { } sw) s.Append($"{sw.Trigger}@{Stamp(sw.At)} was={sw.State}"); else s.Append("none");
        foreach (var kind in Enum.GetValues<GuardEvent>())
            if (e.Events[(int)kind] is { } at) s.Append($" {kind}@{Stamp(at)}");
        return s.ToString();
    }

    public static string Stamp(DateTime at) => at.ToString("MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    private Entry Get(long window, DateTime at)
    {
        if (!_windows.TryGetValue(window, out var e))
        {
            if (_windows.Count >= maxWindows) DropOldest();
            _windows[window] = e = new Entry();
        }
        e.Seen = at;
        return e;
    }

    private void DropOldest()
    {
        long oldest = 0;
        var seen = DateTime.MaxValue;
        foreach (var kv in _windows)
            if (kv.Value.Seen < seen) (oldest, seen) = (kv.Key, kv.Value.Seen);
        _windows.Remove(oldest);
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
