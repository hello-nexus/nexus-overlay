using System;

namespace Nexus.Overlay.PerfOverlay;

/// <summary>
/// Draws a compiled layout into a premultiplied BGRA surface. Free of any window handle, so the same code
/// renders on screen and in the offline render harness.
/// </summary>
internal sealed unsafe class PerfPainter
{
    private bool[] _changed = Array.Empty<bool>();
    private bool[] _dirty = Array.Empty<bool>();
    private uint[] _base = Array.Empty<uint>();
    private float[] _columns = Array.Empty<float>();
    private float[] _scratch = Array.Empty<float>();

    public PerfOverlayConfig Config { get; set; } = new();
    public PerfGlyphAtlas Atlas { get; set; } = null!;
    public PerfItemRuntime[] Items { get; set; } = Array.Empty<PerfItemRuntime>();
    /// <summary>The frame-time graph's presents; none draws an empty graph.</summary>
    public PerfFrameTrace? Frames { get; set; }
    /// <summary>The trace time at the frame-time graph's right edge.</summary>
    public long FrameRight { get; set; }

    /// <summary>Repaints the items whose content changed (all of them after a compile); returns the union of what was touched, empty when nothing was.</summary>
    public PerfRect Render(PerfCompiledLayout layout, uint* surface, bool full)
    {
        var slots = layout.Slots;
        var pixels = new Span<uint>(surface, layout.Width * layout.Height);
        if (full)
        {
            _changed = new bool[slots.Length];
            _dirty = new bool[slots.Length];
            _base = new uint[layout.Width * layout.Height];
            BuildBase(layout);
            _base.AsSpan().CopyTo(pixels);
            for (var i = 0; i < slots.Length; i++) _dirty[i] = true;
        }
        else
        {
            for (var i = 0; i < slots.Length; i++)
            {
                _changed[i] = Items[slots[i].ItemIndex].Changed;
                _dirty[i] = false;
            }
            for (var i = 0; i < slots.Length; i++)
            {
                if (!_changed[i]) continue;
                _dirty[i] = true;
                foreach (var n in slots[i].Neighbors) _dirty[n] = true;
            }
        }

        var union = default(PerfRect);
        var any = false;
        for (var i = 0; i < slots.Length; i++)
        {
            if (!_dirty[i]) continue;
            var ink = slots[i].Ink;
            for (var y = ink.Top; y < ink.Bottom; y++)
                _base.AsSpan(y * layout.Width + ink.Left, ink.Width).CopyTo(pixels.Slice(y * layout.Width + ink.Left, ink.Width));
            union = any ? union.Union(ink) : ink;
            any = true;
        }
        if (!any) return default;
        // Two passes: every outline first, then every fill, so one glyph's outline never covers its neighbor.
        if (Config.Outline)
        {
            for (var i = 0; i < slots.Length; i++)
                if (_dirty[i]) DrawSlot(pixels, layout, slots[i], outline: true);
        }
        for (var i = 0; i < slots.Length; i++)
        {
            if (!_dirty[i]) continue;
            DrawSlot(pixels, layout, slots[i], outline: false);
            Items[slots[i].ItemIndex].MarkDrawn();
        }
        return union;
    }

    // Plate, group tags, separators and bar tracks: nothing that changes between ticks.
    private void BuildBase(PerfCompiledLayout layout)
    {
        var w = layout.Width;
        var whole = new PerfRect(0, 0, w, layout.Height);
        if (Config.Plate)
        {
            var radius = (int)Math.Round(6 * Atlas.Scale);
            PerfRaster.FillRoundRect(_base, w, whole, radius, PerfRaster.WithOpacity(PerfOverlayConfig.PlateColor, Config.PlateOpacity));
        }
        var r = layout.OutlineRadius;
        var trackColor = PerfRaster.WithOpacity(Config.LabelColor, 30);
        var separatorColor = PerfRaster.WithOpacity(Config.LabelColor, 45);
        if (Config.Outline)
        {
            foreach (var s in layout.Statics)
            {
                if (s.Kind == PerfStaticKind.Text) DrawText(_base, w, whole, s.Font, s.Text, s.X, s.Y, 0, outline: true);
                else if (s.Kind == PerfStaticKind.Track) PerfRaster.FillRect(_base, w, whole, new PerfRect(s.Rect.Left - r, s.Rect.Top - r, s.Rect.Right + r, s.Rect.Bottom + r), PerfRaster.Outline);
            }
        }
        foreach (var s in layout.Statics)
        {
            switch (s.Kind)
            {
                case PerfStaticKind.Text: DrawText(_base, w, whole, s.Font, s.Text, s.X, s.Y, Config.LabelColor, outline: false); break;
                case PerfStaticKind.Track: PerfRaster.FillRect(_base, w, whole, s.Rect, trackColor); break;
                case PerfStaticKind.Separator: PerfRaster.FillRect(_base, w, whole, s.Rect, separatorColor); break;
            }
        }
    }

    private void DrawSlot(Span<uint> px, PerfCompiledLayout layout, PerfSlot slot, bool outline)
    {
        var rt = Items[slot.ItemIndex];
        var w = layout.Width;
        var clip = slot.Ink;
        var baseColor = slot.Item.Color ?? Config.ValueColor;
        var color = rt.IsPlaceholder ? PerfRaster.WithOpacity(Config.LabelColor, 80) : PerfRaster.LevelColor(rt.Level, baseColor, Config.ThresholdColors);
        if (slot.HasText && rt.Text.Length > 0)
        {
            var text = rt.Text;
            var textW = Atlas.Measure(PerfFont.Value, text);
            var valueX = slot.LeftAligned ? slot.ValueRight : slot.ValueRight - textW;
            DrawText(px, w, clip, PerfFont.Value, text, valueX, slot.ValueTop, color, outline);
            var unitX = slot.LeftAligned ? valueX + textW + slot.UnitGap : slot.UnitLeft;
            if (slot.Unit.Length > 0) DrawText(px, w, clip, PerfFont.Unit, slot.Unit, unitX, slot.UnitTop, color, outline);
        }
        switch (slot.Shape)
        {
            case PerfShape.Bar when !outline:
                var fill = (int)Math.Round(rt.Fill * slot.ShapeRect.Width);
                PerfRaster.FillRect(px, w, clip, new PerfRect(slot.ShapeRect.Left, slot.ShapeRect.Top, slot.ShapeRect.Left + fill, slot.ShapeRect.Bottom), color);
                break;
            case PerfShape.Cores when !outline:
                DrawCores(px, w, clip, slot, rt, baseColor);
                break;
            case PerfShape.FrameGraph:
                var graph = slot.ShapeRect;
                if (_columns.Length != graph.Width)
                {
                    _columns = new float[graph.Width];
                    _scratch = new float[graph.Width];
                }
                if (Frames is { } frames && !rt.IsPlaceholder) frames.Columns(FrameRight, PerfFrameTrace.TicksPerColumn(Atlas.Scale), _columns);
                else _columns.AsSpan().Fill(float.NaN);
                var median = rt.FrameMedian > 0 ? rt.FrameMedian : ColumnMedian();
                DrawFrameColumns(px, w, clip, graph, layout, _columns, median, Config.ThresholdColors, baseColor, outline);
                break;
            case PerfShape.Sparkline:
                DrawHistory(px, w, clip, slot, rt, layout, baseColor, outline);
                break;
        }
    }

    private void DrawCores(Span<uint> px, int stride, PerfRect clip, PerfSlot slot, PerfItemRuntime rt, uint color)
    {
        var rect = slot.ShapeRect;
        var cw = Math.Max(2, (int)Math.Round(3 * Atlas.Scale));
        var gap = Math.Max(1, (int)Math.Round(Atlas.Scale));
        var cores = rt.Cores;
        var x = rect.Left;
        for (var i = 0; i < cores.Length; i++)
        {
            var h = (int)Math.Round(cores[i] / 100f * rect.Height);
            if (h > 0) PerfRaster.FillRect(px, stride, clip, new PerfRect(x, rect.Bottom - h, x + cw, rect.Bottom), color);
            x += cw + gap;
        }
    }

    private void DrawHistory(Span<uint> px, int stride, PerfRect clip, PerfSlot slot, PerfItemRuntime rt, PerfCompiledLayout layout, uint color, bool outline)
    {
        var count = rt.HistoryCount;
        float peak = 0;
        for (var i = 0; i < count; i++) peak = Math.Max(peak, rt.History(i));
        var percent = slot.Item.Metric!.Unit == "%";
        var top = PerfGraph.HistoryTop(percent, peak);
        var graph = slot.ShapeRect;
        var r = layout.OutlineRadius;
        var t = layout.LineThickness;
        var baseY = graph.Bottom - 1;
        if (outline)
        {
            PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left - r, baseY - r, graph.Right + r, baseY + 1 + r), PerfRaster.Outline);
            for (var i = 1; i < count; i++) HistorySegment(px, stride, clip, graph, rt, i, count, top, t + 2 * r, PerfRaster.Outline);
            return;
        }
        PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left, baseY, graph.Right, baseY + 1), PerfRaster.Baseline);
        for (var i = 1; i < count; i++) HistorySegment(px, stride, clip, graph, rt, i, count, top, t, color);
    }

    private static void HistorySegment(Span<uint> px, int stride, PerfRect clip, PerfRect graph, PerfItemRuntime rt, int i, int count, float top, int thickness, uint color)
    {
        const int capacity = PerfItemRuntime.HistorySize;
        PerfRaster.Line(px, stride, clip, PerfGraph.X(i - 1, count, capacity, graph), PerfGraph.Y(rt.History(i - 1), top, graph),
            PerfGraph.X(i, count, capacity, graph), PerfGraph.Y(rt.History(i), top, graph), thickness, color);
    }

    private void DrawText(Span<uint> px, int stride, PerfRect clip, PerfFont font, ReadOnlySpan<char> text, int x, int top, uint color, bool outline)
    {
        foreach (var c in text)
        {
            var g = Atlas.Glyph(font, c);
            if (g.FillW > 0)
            {
                if (outline) PerfRaster.BlendMask(px, stride, clip, x + g.LineX, top + g.LineY, g.Outline, g.LineW, g.LineH, PerfRaster.Outline);
                else PerfRaster.BlendMask(px, stride, clip, x + g.FillX, top + g.FillY, g.Fill, g.FillW, g.FillH, color);
            }
            x += g.Advance;
        }
    }

    private double ColumnMedian()
    {
        var n = 0;
        foreach (var v in _columns)
            if (!float.IsNaN(v)) _scratch[n++] = v;
        return PerfGraph.Median(_scratch.AsSpan(0, n), _scratch);
    }

    // One point per pixel column; a column with no present is bridged by the line between its neighbors.
    private static void DrawFrameColumns(Span<uint> px, int stride, PerfRect clip, PerfRect graph, PerfCompiledLayout layout,
        ReadOnlySpan<float> columns, double median, bool spikes, uint color, bool outline)
    {
        var r = layout.OutlineRadius;
        var t = layout.LineThickness;
        var baseY = graph.Bottom - 1;
        var top = PerfGraph.TopMs(median);
        if (outline) PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left - r, baseY - r, graph.Right + r, baseY + 1 + r), PerfRaster.Outline);
        else PerfRaster.FillRect(px, stride, clip, new PerfRect(graph.Left, baseY, graph.Right, baseY + 1), PerfRaster.Baseline);
        // Spikes draw last so a steady segment never covers one.
        for (var pass = 0; pass < (outline ? 1 : 2); pass++)
        {
            var prev = -1;
            for (var i = 0; i < columns.Length; i++)
            {
                var v = columns[i];
                if (float.IsNaN(v)) continue;
                var from = prev < 0 ? i : prev;
                prev = i;
                if (outline)
                {
                    Segment(px, stride, clip, graph, columns, from, i, top, t + 2 * r, PerfRaster.Outline);
                    continue;
                }
                var spike = spikes && PerfGraph.IsSpike(v, median);
                if (spike == (pass == 1)) Segment(px, stride, clip, graph, columns, from, i, top, t, spike ? PerfRaster.Spike : color);
            }
        }
    }

    private static void Segment(Span<uint> px, int stride, PerfRect clip, PerfRect graph, ReadOnlySpan<float> columns, int from, int to,
        float top, int thickness, uint color) =>
        PerfRaster.Line(px, stride, clip, graph.Left + from, PerfGraph.Y(columns[from], top, graph), graph.Left + to, PerfGraph.Y(columns[to], top, graph), thickness, color);
}
