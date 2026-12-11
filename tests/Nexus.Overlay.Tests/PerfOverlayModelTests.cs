using System.Text.Json;
using Nexus.Overlay;
using Nexus.Overlay.PerfOverlay;
using Xunit;

namespace Nexus.Overlay.Tests;

public class PerfOverlayModelTests
{
    private static PerfOverlayConfig Config(params (string Id, string Show)[] items) => PerfOverlayConfig.From(new PerfOverlayState
    {
        Mode = "always",
        Items = items.Select(i => PerfTestData.Item(i.Id + ":" + i.Show)).ToList(),
    });

    [Fact]
    public void State_block_parses_and_normalizes()
    {
        const string json = """
            {"perfOverlay":{"mode":"games","displayId":"MON-1","hideFromCapture":true,"corner":"bottom-center",
             "offsetX":900,"offsetY":12,"scalePercent":900,"layout":"strip","valueColor":"#112233","labelColor":"nope",
             "outline":false,"plateOpacity":70,"thresholdColors":false,"graphSize":"large",
             "items":[{"id":"gpu.load","label":"GPU","metric":"gpu.load","show":"bar","color":"#00FF00","unit":"%","subLabel":"LOAD","format":"percent","template":"100"},
                      {"id":"gpu.load","label":"GPU","metric":"gpu.load","show":"number"},
                      {"id":"pump","label":"PUMP","show":"number","unit":"RPM","subLabel":"FAN","prefix":"","format":"tenths","template":"99.9"}]}}
            """;
        var state = JsonSerializer.Deserialize(json, ApiJson.Default.OverlayState)!;
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.Equal(PerfOverlayMode.Games, c.Mode);
        Assert.True(c.Active);
        Assert.Equal(PerfCorner.BottomCenter, c.Corner);
        Assert.Equal("MON-1", c.DisplayId);
        Assert.True(c.HideFromCapture);
        Assert.Equal(PerfOverlayConfig.MaxOffsetPercent, c.OffsetX);
        Assert.Equal(12, c.OffsetY);
        Assert.Equal(PerfOverlayConfig.MaxScalePercent, c.ScalePercent);
        Assert.Equal(PerfLayoutKind.Strip, c.Layout);
        Assert.Equal(0xFF112233u, c.ValueColor);
        Assert.Equal(PerfOverlayConfig.DefaultLabelColor, c.LabelColor);
        Assert.False(c.Outline);
        Assert.True(c.Plate);
        Assert.Equal(70, c.PlateOpacity);
        Assert.False(c.ThresholdColors);
        Assert.Equal(PerfGraphSize.Large, c.GraphSize);
        Assert.Equal(2, c.Items.Length);
        Assert.Equal(PerfShow.Bar, c.Items[0].Show);
        Assert.Equal(0xFF00FF00u, c.Items[0].Color);
        var gpu = c.Items[0].Metric;
        Assert.Equal(("GPU", "%", "100", PerfValueFormat.Percent, "LOAD"), (gpu.Label, gpu.Unit, gpu.Template, gpu.Format, gpu.SubLabel));
        var pump = c.Items[1].Metric;
        Assert.Equal("", pump.Id);
        Assert.Equal(("PUMP", "RPM", PerfValueFormat.Tenths), (pump.Label, pump.Unit, pump.Format));
        Assert.False(pump.IsFrametime || pump.IsCores || pump.IsClock);
    }

    [Fact]
    public void A_zero_opacity_means_no_plate_and_the_plate_color_is_fixed()
    {
        var none = PerfOverlayConfig.From(new PerfOverlayState { PlateOpacity = 0 });
        Assert.False(none.Plate);
        Assert.True(PerfOverlayConfig.From(new PerfOverlayState { PlateOpacity = 1 }).Plate);
        Assert.Equal(0xFF000000u, PerfOverlayConfig.PlateColor);
        Assert.Equal(0, PerfOverlayConfig.From(new PerfOverlayState()).PlateOpacity);
    }

    [Fact]
    public void An_older_service_without_the_block_leaves_the_overlay_off()
    {
        var state = JsonSerializer.Deserialize("{}", ApiJson.Default.OverlayState)!;
        Assert.Null(state.PerfOverlay);
        var c = PerfOverlayConfig.From(state.PerfOverlay);
        Assert.Equal(PerfOverlayMode.Off, c.Mode);
        Assert.False(c.Active);
        Assert.Equal(PerfCorner.TopLeft, c.Corner);
        Assert.Empty(c.Items);
    }

    [Fact]
    public void Configs_compare_by_value_including_their_items()
    {
        Assert.Equal(Config(("fps", "number")), Config(("fps", "number")));
        Assert.NotEqual(Config(("fps", "number")), Config(("fps.avg", "number")));
        Assert.NotEqual(Config(("gpu.load", "number")), Config(("gpu.load", "bar")));
        Assert.True(Config(("fps", "number")).SameLook(Config(("fps", "number")) with { Corner = PerfCorner.BottomRight, OffsetX = 40, DisplayId = "x", HideFromCapture = true }));
        Assert.False(Config(("fps", "number")).SameLook(Config(("fps", "number")) with { PlateOpacity = 60 }));
    }

    [Fact]
    public void Feed_parses_and_finds_readings_by_id()
    {
        const string json = """
            {"game":true,"presenting":true,
             "items":[{"id":"gpu.temp","v":41,"level":"warn"},{"id":"cpu.cores","v":30,"cores":[10,50]},{"id":"frametime","v":7.1,"peak":22.4},{"id":"gpu.vram","v":6000,"total":16384}],
             "medianMs":5.8}
            """;
        var feed = JsonSerializer.Deserialize(json, ApiJson.Default.PerfFeed)!;
        Assert.True(feed.Game && feed.Presenting);
        Assert.Equal("warn", feed.Find("gpu.temp")!.Level);
        Assert.Equal(new[] { 10.0, 50.0 }, feed.Find("cpu.cores")!.Cores);
        Assert.Equal(16384, feed.Find("gpu.vram")!.Total);
        Assert.Null(feed.Find("fps"));
        Assert.Equal(5.8, feed.MedianMs);
    }

    [Theory]
    [InlineData(52.94, "52.9")]
    [InlineData(99.94, "99.9")]
    [InlineData(99.96, "100")]
    [InlineData(452.4, "452")]
    [InlineData(0, "0.0")]
    [InlineData(-3, "0.0")]
    public void Tenths_keep_four_glyphs(double value, string expected)
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Tenths(value, buffer)]));
    }

    [Theory]
    [InlineData(180.5, "181")]
    [InlineData(0.4, "0")]
    [InlineData(-5, "0")]
    [InlineData(9670, "9670")]
    public void Whole_rounds_away_from_zero_and_never_goes_negative(double value, string expected)
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Whole(value, buffer)]));
    }

    [Fact]
    public void Non_finite_readings_format_empty_and_percent_clamps()
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(0, PerfFormat.Whole(double.NaN, buffer));
        Assert.Equal(0, PerfFormat.Tenths(double.PositiveInfinity, buffer));
        Assert.Equal("100", new string(buffer[..PerfFormat.Write(PerfValueFormat.Percent, 104, buffer)]));
    }

    [Fact]
    public void Time_is_hours_and_minutes()
    {
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal("07:05", new string(buffer[..PerfFormat.FixedTime(new DateTime(2026, 1, 1, 7, 5, 59), buffer)]));
    }

    [Theory]
    [InlineData("hundredths", 1.256, "1.26")]
    [InlineData("hundredths", 12.34, "12.3")]
    [InlineData("hundredths", 123.4, "123")]
    [InlineData("hundredths", 0, "0.00")]
    [InlineData("percent", 63.4, "63")]
    public void Formats_write_the_expected_text(string name, double value, string expected)
    {
        var format = Enum.Parse<PerfValueFormat>(name, ignoreCase: true);
        Span<char> buffer = stackalloc char[PerfFormat.MaxChars];
        Assert.Equal(expected, new string(buffer[..PerfFormat.Write(format, value, buffer)]));
    }

    [Fact]
    public void Labels_and_units_are_read_from_the_config_not_a_built_in_table()
    {
        var c = PerfOverlayConfig.From(new PerfOverlayState
        {
            Items = new List<PerfItemState> { new() { Id = "x", Label = "ÄÖ→☃", Unit = "µV", SubLabel = "ΔT", Show = "graph", Format = "tenths", Template = "99.9" } },
        });
        var m = c.Items[0].Metric;
        Assert.Equal(("ÄÖ→☃", "µV", "ΔT"), (m.Label, m.Unit, m.SubLabel));
    }

    // ---- runtime

    private static PerfItemConfig Item(string id, PerfShow show = PerfShow.Number) =>
        PerfOverlayConfig.From(new PerfOverlayState { Items = new List<PerfItemState> { PerfTestData.Item(id + ":" + show.ToString().ToLowerInvariant()) } }).Items[0];

    private static PerfFeed Feed(params PerfReading[] readings) => new() { Items = readings.ToList() };

    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0);

    [Fact]
    public void An_unchanged_reading_does_not_ask_for_a_repaint()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.temp");
        var feed = Feed(new PerfReading { Id = "gpu.temp", V = 41.2 });
        Assert.True(rt.Apply(item, feed.Find("gpu.temp"), feed, Now));
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, feed.Find("gpu.temp"), feed, Now));
        Assert.False(rt.Changed);
        Assert.Equal("41", rt.Text.ToString());
    }

    [Fact]
    public void A_new_text_or_level_asks_for_a_repaint()
    {
        var rt = new PerfItemRuntime();
        var item = Item("cpu.temp");
        rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 70 }, null, Now);
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 70.4 }, null, Now));
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 71 }, null, Now));
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.temp", V = 71, Level = "critical" }, null, Now));
        Assert.Equal(PerfLevel.Critical, rt.Level);
    }

    [Fact]
    public void A_missing_reading_is_absent_and_flips_presence_once()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.fan");
        Assert.False(rt.Apply(item, null, null, Now));
        Assert.False(rt.Present);
        rt.Apply(item, new PerfReading { Id = "gpu.fan", V = 1400 }, null, Now);
        Assert.True(rt.Present);
        Assert.True(rt.Apply(item, null, null, Now));
        Assert.False(rt.Present);
    }

    [Fact]
    public void The_clock_is_always_present_and_changes_by_the_minute()
    {
        var rt = new PerfItemRuntime();
        var item = Item("system.time");
        Assert.True(rt.Apply(item, null, null, Now));
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, null, null, Now.AddSeconds(30)));
        Assert.True(rt.Apply(item, null, null, Now.AddMinutes(1)));
        Assert.Equal("12:01", rt.Text.ToString());
    }

    [Fact]
    public void The_clock_uses_the_installed_formatter_and_reformats_only_when_the_minute_changes()
    {
        var calls = 0;
        PerfFormat.SystemTime = (t, dest) => { calls++; "9:05 PM".AsSpan().CopyTo(dest); return 7; };
        try
        {
            var rt = new PerfItemRuntime();
            var item = Item("system.time");
            rt.Apply(item, null, null, Now);
            rt.Apply(item, null, null, Now.AddSeconds(20));
            rt.Apply(item, null, null, Now.AddSeconds(40));
            Assert.Equal(1, calls);
            Assert.Equal("9:05 PM", rt.Text.ToString());
            rt.Apply(item, null, null, Now.AddMinutes(1));
            Assert.Equal(2, calls);
        }
        finally
        {
            PerfFormat.SystemTime = null;
        }
    }

    [Fact]
    public void A_bar_fills_by_its_capacity_or_a_hundred()
    {
        var vram = new PerfItemRuntime();
        vram.Apply(Item("gpu.vram", PerfShow.Bar), new PerfReading { Id = "gpu.vram", V = 4096, Total = 16384 }, null, Now);
        Assert.Equal(0.25f, vram.Fill);
        var load = new PerfItemRuntime();
        load.Apply(Item("gpu.load", PerfShow.Bar), new PerfReading { Id = "gpu.load", V = 50 }, null, Now);
        Assert.Equal(0.5f, load.Fill);
    }

    [Fact]
    public void Core_loads_are_kept_and_a_count_change_repaints()
    {
        var rt = new PerfItemRuntime();
        var item = Item("cpu.cores", PerfShow.Bar);
        rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.0, 50.0 } }, null, Now);
        rt.MarkDrawn();
        Assert.Equal(2, rt.CoreCount);
        Assert.False(rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.2, 50.1 } }, null, Now));
        Assert.True(rt.Apply(item, new PerfReading { Id = "cpu.cores", V = 30, Cores = new[] { 10.0, 50.0, 5.0 } }, null, Now));
    }

    [Fact]
    public void A_history_graph_keeps_sixty_samples_and_repaints_every_tick()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.power", PerfShow.Graph);
        for (var i = 0; i < PerfItemRuntime.HistorySize + 5; i++)
        {
            rt.MarkDrawn();
            Assert.True(rt.Apply(item, new PerfReading { Id = "gpu.power", V = i }, null, Now));
        }
        Assert.Equal(PerfItemRuntime.HistorySize, rt.HistoryCount);
        Assert.Equal(5, rt.History(0));
        Assert.Equal(PerfItemRuntime.HistorySize + 4, rt.History(PerfItemRuntime.HistorySize - 1));
    }

    [Fact]
    public void The_frame_time_graph_keeps_no_per_second_history_and_repaints_when_the_median_moves()
    {
        var rt = new PerfItemRuntime();
        var item = Item("frametime", PerfShow.Graph);
        var feed = new PerfFeed { MedianMs = 5.5, Items = { new PerfReading { Id = "frametime", V = 6.9 } } };
        rt.Apply(item, feed.Find("frametime"), feed, Now);
        Assert.Equal(0, rt.HistoryCount);
        Assert.Equal("6.9", rt.Text.ToString());
        Assert.Equal(5.5f, rt.FrameMedian);
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, feed.Find("frametime"), feed, Now));
        feed.MedianMs = 7;
        Assert.True(rt.Apply(item, feed.Find("frametime"), feed, Now));
        Assert.Equal(7f, rt.FrameMedian);
    }

    private static readonly long Tpc = TimeSpan.FromMilliseconds(25).Ticks;

    [Fact]
    public void Each_column_holds_the_longest_frame_presented_in_its_slice()
    {
        var trace = new PerfFrameTrace();
        var now = 1000 * Tpc;
        // 60 ms ago lands three columns back; 20 and 10 ms ago share the column before the newest.
        trace.Add(now, 7, new[] { 60f, 20f, 10f }, new[] { 16f, 9f, 31f });
        var columns = new float[4];
        trace.Columns(now, Tpc, columns);
        Assert.Equal(16f, columns[0]);
        Assert.True(float.IsNaN(columns[1]));
        Assert.Equal(31f, columns[2]);
        Assert.True(float.IsNaN(columns[3]));
        Assert.Equal(7, trace.Cursor);
    }

    [Fact]
    public void Columns_move_in_whole_pixels_with_absolute_time()
    {
        var trace = new PerfFrameTrace();
        var start = 1000 * Tpc;
        trace.Add(start, 1, new[] { 0f }, new[] { 12f });
        var columns = new float[3];
        trace.Columns(start + Tpc / 2, Tpc, columns);
        Assert.Equal(12f, columns[2]);
        trace.Columns(start + Tpc, Tpc, columns);
        Assert.Equal(12f, columns[1]);
        Assert.True(float.IsNaN(columns[2]));
    }

    [Fact]
    public void Presents_newer_than_the_right_edge_wait_and_a_later_poll_never_goes_back_in_time()
    {
        var trace = new PerfFrameTrace();
        var now = 1000 * Tpc;
        trace.Add(now, 1, new[] { 0f }, new[] { 10f });
        trace.Add(now - Tpc * 5, 2, new[] { 0f }, new[] { 20f });
        var columns = new float[2];
        trace.Columns(now - Tpc, Tpc, columns);
        Assert.All(columns, c => Assert.True(float.IsNaN(c)));
        trace.Columns(now, Tpc, columns);
        Assert.Equal(20f, columns[1]);
    }

    [Fact]
    public void Presents_outside_the_live_window_are_dropped_and_do_not_pin_later_ones()
    {
        var trace = new PerfFrameTrace();
        const long now = 1_000_000_000;
        Assert.False(trace.Add(now, 1, new[] { -3_600_000f, 20_000f, float.NaN }, new[] { 16f, 16f, 16f }));
        Assert.Equal(0, trace.Count);
        Assert.True(trace.Add(now, 2, new[] { 100f }, new[] { 16f }));
        var columns = new float[4];
        trace.Columns(now, TimeSpan.FromMilliseconds(50).Ticks, columns);
        Assert.Equal(16f, columns[1]);
    }

    [Fact]
    public void A_full_trace_drops_the_oldest_and_clear_restarts_the_cursor()
    {
        var trace = new PerfFrameTrace();
        var n = PerfFrameTrace.Capacity + 10;
        var ago = new float[n];
        var ms = new float[n];
        // The ten oldest are the only long frames; a full ring must drop exactly those.
        for (var i = 0; i < n; i++) { ago[i] = (n - i) * 0.5f; ms[i] = i < 10 ? 99 : 5; }
        const long now = 1_000_000_000;
        trace.Add(now, 3, ago, ms);
        Assert.Equal(PerfFrameTrace.Capacity, trace.Count);
        var columns = new float[(int)(TimeSpan.FromSeconds(10).Ticks / 10_000)];
        trace.Columns(now, 10_000, columns);
        Assert.DoesNotContain(99f, columns);
        Assert.Contains(5f, columns);
        trace.Clear();
        Assert.Equal(0, trace.Count);
        Assert.Equal(0, trace.Cursor);
    }

    [Fact]
    public void While_editing_an_item_without_a_reading_is_a_placeholder_and_real_values_take_the_normal_dirty_path()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.fan");
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.Present);
        Assert.True(rt.IsPlaceholder);
        Assert.Equal("--", rt.Text.ToString());
        rt.MarkDrawn();
        Assert.False(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.Apply(item, new PerfReading { Id = "gpu.fan", V = 1400 }, null, Now, editing: true));
        Assert.False(rt.IsPlaceholder);
        Assert.Equal("1400", rt.Text.ToString());
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.IsPlaceholder);
    }

    [Fact]
    public void A_graph_whose_sensor_drops_out_while_editing_shows_an_empty_baseline_not_its_old_trace()
    {
        var rt = new PerfItemRuntime();
        var item = Item("gpu.power", PerfShow.Graph);
        for (var i = 0; i < 5; i++) rt.Apply(item, new PerfReading { Id = "gpu.power", V = 100 + i }, null, Now, editing: true);
        Assert.Equal(5, rt.HistoryCount);
        rt.MarkDrawn();
        Assert.True(rt.Apply(item, null, null, Now, editing: true));
        Assert.True(rt.IsPlaceholder);
        Assert.Equal(0, rt.HistoryCount);
        rt.Apply(item, new PerfReading { Id = "gpu.power", V = 50 }, null, Now, editing: true);
        Assert.Equal(1, rt.HistoryCount);

        var frames = new PerfItemRuntime();
        var frameItem = Item("frametime", PerfShow.Graph);
        var feed = new PerfFeed { Items = { new PerfReading { Id = "frametime", V = 6 } } };
        frames.Apply(frameItem, feed.Find("frametime"), feed, Now, editing: true);
        Assert.False(frames.IsPlaceholder);
        frames.Apply(frameItem, null, new PerfFeed(), Now, editing: true);
        Assert.True(frames.IsPlaceholder);
    }

    [Fact]
    public void Outside_editing_a_missing_reading_stays_absent()
    {
        var rt = new PerfItemRuntime();
        rt.Apply(Item("gpu.fan"), null, null, Now, editing: false);
        Assert.False(rt.Present);
        Assert.False(rt.IsPlaceholder);
    }

    [Fact]
    public void Placeholder_bars_are_empty_and_placeholder_cores_hold_a_fixed_count()
    {
        var bar = new PerfItemRuntime();
        bar.Apply(Item("gpu.load", PerfShow.Bar), null, null, Now, editing: true);
        Assert.Equal(0f, bar.Fill);
        var cores = new PerfItemRuntime();
        cores.Apply(Item("cpu.cores", PerfShow.Bar), null, null, Now, editing: true);
        Assert.Equal(PerfItemRuntime.PlaceholderCores, cores.CoreCount);
        Assert.True(cores.Cores.ToArray().All(c => c == 0));
    }

    [Fact]
    public void The_editing_flag_parses_changes_equality_but_not_the_compiled_look()
    {
        var on = JsonSerializer.Deserialize("""{"perfOverlay":{"mode":"always","editing":true,"items":[{"id":"fps","show":"number"}]}}""", ApiJson.Default.OverlayState)!;
        var editing = PerfOverlayConfig.From(on.PerfOverlay);
        Assert.True(editing.Editing);
        var plain = editing with { Editing = false };
        Assert.NotEqual(editing, plain);
        Assert.True(editing.SameLook(plain));
    }
}

public class PerfVisibilityTests
{
    private static readonly PerfOverlayConfig Off = new() { Mode = PerfOverlayMode.Off };
    private static readonly PerfOverlayConfig Always = new() { Mode = PerfOverlayMode.Always };
    private static readonly PerfOverlayConfig Games = new() { Mode = PerfOverlayMode.Games };
    private static readonly PerfFeed DesktopFeed = new() { Game = false, Presenting = false };
    private static readonly PerfFeed GameOnlyFeed = new() { Game = true, Presenting = false };
    private static readonly PerfFeed PresentingOnlyFeed = new() { Game = false, Presenting = true };
    private static readonly PerfFeed InGameFeed = new() { Game = true, Presenting = true };

    [Fact]
    public void Off_never_shows_outside_editing()
    {
        var vis = new PerfVisibility();
        Assert.False(vis.Visible(Off, InGameFeed, shown: true, feedMisses: 0, nowMs: 1000));
    }

    [Fact]
    public void Always_with_a_feed_shows_without_a_game_in_front()
    {
        var vis = new PerfVisibility();
        Assert.True(vis.Visible(Always, DesktopFeed, shown: false, feedMisses: 0, nowMs: 1000));
    }

    [Fact]
    public void A_missed_poll_keeps_the_last_frame_up()
    {
        var vis = new PerfVisibility();
        Assert.True(vis.Visible(Always, feed: null, shown: true, feedMisses: PerfVisibility.MaxFeedMisses - 1, nowMs: 1000));
    }

    [Fact]
    public void A_service_that_stays_gone_hides_it()
    {
        var vis = new PerfVisibility();
        Assert.False(vis.Visible(Always, feed: null, shown: true, feedMisses: PerfVisibility.MaxFeedMisses, nowMs: 1000));
    }

    [Fact]
    public void Nothing_to_draw_before_the_first_feed()
    {
        var vis = new PerfVisibility();
        Assert.False(vis.Visible(Always, feed: null, shown: false, feedMisses: 1, nowMs: 1000));
    }

    [Fact]
    public void Games_mode_requires_both_game_and_presenting_to_show()
    {
        var vis = new PerfVisibility();
        Assert.False(vis.Visible(Games, DesktopFeed, shown: false, feedMisses: 0, nowMs: 1000));
        Assert.False(vis.Visible(Games, GameOnlyFeed, shown: false, feedMisses: 0, nowMs: 2000));
        Assert.False(vis.Visible(Games, PresentingOnlyFeed, shown: false, feedMisses: 0, nowMs: 3000));
        Assert.True(vis.Visible(Games, InGameFeed, shown: false, feedMisses: 0, nowMs: 4000));
    }

    [Fact]
    public void Games_mode_holds_for_grace_before_hiding_and_re_shows_immediately()
    {
        var vis = new PerfVisibility();
        Assert.True(vis.Visible(Games, InGameFeed, shown: false, feedMisses: 0, nowMs: 10_000));

        // Alt-tab out: grace starts at t=11_000 and holds up to t=13_999.
        Assert.True(vis.Visible(Games, DesktopFeed, shown: true, feedMisses: 0, nowMs: 11_000));
        Assert.True(vis.Visible(Games, DesktopFeed, shown: true, feedMisses: 0, nowMs: 11_000 + PerfVisibility.GraceMs - 1));

        // Returning before grace expires cancels it without hiding.
        Assert.True(vis.Visible(Games, InGameFeed, shown: true, feedMisses: 0, nowMs: 11_000 + PerfVisibility.GraceMs));

        // Losing presenting starts a fresh grace window, then hides at GraceMs.
        Assert.True(vis.Visible(Games, GameOnlyFeed, shown: true, feedMisses: 0, nowMs: 20_000));
        Assert.True(vis.Visible(Games, GameOnlyFeed, shown: true, feedMisses: 0, nowMs: 20_000 + PerfVisibility.GraceMs - 1));
        Assert.False(vis.Visible(Games, GameOnlyFeed, shown: true, feedMisses: 0, nowMs: 20_000 + PerfVisibility.GraceMs));

        // Once hidden, returning to a presenting game shows immediately.
        Assert.True(vis.Visible(Games, InGameFeed, shown: false, feedMisses: 0, nowMs: 25_000));
    }

    [Fact]
    public void Editing_lease_shows_regardless_of_mode_and_hides_immediately_when_done_on_desktop()
    {
        var vis = new PerfVisibility();
        Assert.True(vis.Visible(Off with { Editing = true }, DesktopFeed, shown: false, feedMisses: 0, nowMs: 1000));
        Assert.False(vis.Visible(Off, DesktopFeed, shown: true, feedMisses: 0, nowMs: 2000));

        Assert.True(vis.Visible(Games with { Editing = true }, DesktopFeed, shown: false, feedMisses: 0, nowMs: 3000));
        // Closing Customize on desktop in games mode hides right away instead of waiting out the grace period.
        Assert.False(vis.Visible(Games, DesktopFeed, shown: true, feedMisses: 0, nowMs: 4000));
    }

    [Fact]
    public void Switching_from_always_to_games_on_desktop_hides_immediately()
    {
        var vis = new PerfVisibility();
        Assert.True(vis.Visible(Always, DesktopFeed, shown: false, feedMisses: 0, nowMs: 1000));
        Assert.False(vis.Visible(Games, DesktopFeed, shown: true, feedMisses: 0, nowMs: 2000));
    }
}
