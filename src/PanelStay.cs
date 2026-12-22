using System;

namespace Nexus.Overlay;

/// <summary>
/// What the periodic panel check knows of one window, for the log only. A stay is
/// a run of checks that all found the window on a panel and free to be moved.
/// No Win32 dependency, so unit-testable on any platform.
/// </summary>
/// <param name="Was">What the last check outside a stay saw; null if the window was not there.</param>
internal readonly record struct PanelStay(uint ProcessId, WindowState? Was, DateTime? WasAt, DateTime? LastElsewhere, DateTime? Since, bool Logged)
{
    // Settings changes also trigger a poll. Two checks close together could catch
    // a window whose event the guard has yet to handle.
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(4);

    /// <summary>A clock set back counts as due, so it cannot stop the check.</summary>
    public static bool IsDue(DateTime? lastCheck, DateTime now)
        => lastCheck is not { } last || now < last || now - last >= MinGap;

    /// <summary>
    /// The window's record after one more check, and whether to log it: on the
    /// second check in a row of a stay, once. During a stay Was and WasAt keep
    /// what the check before it saw, which bounds when the window arrived.
    /// </summary>
    public static (PanelStay Next, bool Log) Step(PanelStay? known, WindowState seen, DateTime? lastCheck, DateTime now)
    {
        // A handle with another owner is another window.
        if (known is { } k && k.ProcessId != seen.ProcessId) known = null;
        if (!seen.WouldMove)
            return (new(seen.ProcessId, seen, now, seen.Place == WindowPlace.Elsewhere ? now : known?.LastElsewhere, null, false), false);
        if (known is { Since: not null } stay) return (stay with { Logged = true }, !stay.Logged);
        return (known is { } before
            ? before with { Since = now, Logged = false }
            : new(seen.ProcessId, null, lastCheck, null, now, false), false);
    }

    /// <summary>The guard moved the window off the panel between two checks.</summary>
    public PanelStay MovedAway(WindowState after, DateTime at) => new(ProcessId, after, at, at, null, false);

    public string Describe()
    {
        static string At(DateTime? t) => t is { } v ? PanelGuardHistory.Stamp(v) : "none";
        var was = Was is { } w ? $"{w.Place.ToString().ToLowerInvariant()}{(w.Skip is { } s ? "/" + s : "")} mon={WindowState.Text(w.Monitor)}" : "not-seen";
        return $"firstSeen={At(Since)} checkBefore={At(WasAt)} was={was} lastElsewhere={At(LastElsewhere)}";
    }
}
