using System;
using System.Diagnostics;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// The live frame times behind the frame-time graph: each present placed on a monotonic clock (100 ns ticks) with its frame time.
/// The graph draws one column per pixel, aligned to absolute time so it scrolls in whole pixels: the longest frame presented in that column's slice.
/// </summary>
internal sealed class PerfFrameTrace
{
    /// <summary>Holds the widest graph's span at well over 1000 fps.</summary>
    public const int Capacity = 16384;
    /// <summary>Scroll speed at 100% scale.</summary>
    public const double PixelsPerSecond = 40;
    /// <summary>Presents this recent are not drawn yet: above the measured ETW delivery delay plus one poll, so frames never pop in behind the right edge.</summary>
    public static readonly long DisplayDelayTicks = TimeSpan.FromMilliseconds(150).Ticks;
    /// <summary>The service's live window, in ms.</summary>
    public const float MaxAgoMs = 10_000;
    private const float MaxAgoSlackMs = 50;

    private readonly long[] _at = new long[Capacity];
    private readonly float[] _ms = new float[Capacity];
    private int _next;
    private int _count;

    /// <summary>The service's cursor of the newest present held; 0 asks for the recent window.</summary>
    public long Cursor { get; private set; }
    public int Count => _count;

    public static long Now() => (long)(Stopwatch.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));

    /// <summary>Column width in ticks at <paramref name="scale"/>.</summary>
    public static long TicksPerColumn(double scale) => Math.Max(1, (long)(TimeSpan.TicksPerSecond / (PixelsPerSecond * Math.Max(0.1, scale))));

    public void Clear()
    {
        _next = 0;
        _count = 0;
        Cursor = 0;
    }

    /// <summary>Adds one poll's presents, oldest first, each <paramref name="agoMs"/> before <paramref name="now"/>; returns whether any was kept.</summary>
    public bool Add(long now, long cursor, ReadOnlySpan<float> agoMs, ReadOnlySpan<float> frameMs)
    {
        if (cursor > 0) Cursor = cursor;
        var n = Math.Min(agoMs.Length, frameMs.Length);
        var kept = false;
        for (var i = 0; i < n; i++)
        {
            if (!float.IsFinite(agoMs[i]) || !float.IsFinite(frameMs[i]) || frameMs[i] <= 0) continue;
            // An "ago" outside the service's live window is a clock jump; placing it would pin every later present to it.
            if (agoMs[i] < -MaxAgoSlackMs || agoMs[i] > MaxAgoMs) continue;
            kept = true;
            var at = now - (long)(agoMs[i] * TimeSpan.TicksPerMillisecond);
            // Two polls measure "ago" against slightly different clocks; order stays monotonic.
            if (_count > 0 && at < At(_count - 1)) at = At(_count - 1);
            _at[_next] = at;
            _ms[_next] = frameMs[i];
            _next = (_next + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
        return kept;
    }

    /// <summary>
    /// Fills <paramref name="columns"/>, oldest left, the last one holding <paramref name="right"/>, with the longest frame presented in each;
    /// NaN where none was.
    /// </summary>
    public void Columns(long right, long ticksPerColumn, Span<float> columns)
    {
        columns.Fill(float.NaN);
        if (columns.Length == 0 || ticksPerColumn <= 0) return;
        var rightCol = right / ticksPerColumn;
        var firstCol = rightCol - columns.Length + 1;
        for (var i = _count - 1; i >= 0; i--)
        {
            var col = At(i) / ticksPerColumn;
            if (col > rightCol) continue;
            if (col < firstCol) break;
            ref var c = ref columns[(int)(col - firstCol)];
            var ms = MsAt(i);
            if (!(c >= ms)) c = ms;
        }
    }

    private int Index(int i) => (_next - _count + i + Capacity * 2) % Capacity;
    private long At(int i) => _at[Index(i)];
    private float MsAt(int i) => _ms[Index(i)];
}
