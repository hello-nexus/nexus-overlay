using Xunit;

namespace Nexus.Overlay.Tests;

/// <summary>
/// Stable-id extraction vectors. Must produce ids byte-identical to
/// nexus-service's WindowsDisplayIdentity (the assignment key) - these
/// vectors mirror that algorithm's behavior.
/// </summary>
public class DisplayIdentityTests
{
    [Fact]
    public void Extracts_edid_segment_between_first_and_last_hash()
    {
        var id = DisplayIdentity.ExtractStableId(
            @"\\?\DISPLAY#DEL41B7#5&abc&0&UID12345#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            @"\\.\DISPLAY1");
        Assert.Equal("DEL41B7-5-abc-0-UID12345", id);
    }

    [Fact]
    public void Y70_controller_id_round_trips()
    {
        var id = DisplayIdentity.ExtractStableId(
            @"\\?\DISPLAY#RTK0004#5&def&0&UID67890#{guid}",
            @"\\.\DISPLAY2");
        Assert.Equal("RTK0004-5-def-0-UID67890", id);
    }

    [Fact]
    public void Empty_device_id_falls_back_to_adapter_tail()
    {
        Assert.Equal("display3", DisplayIdentity.ExtractStableId("", @"\\.\DISPLAY3"));
    }

    [Fact]
    public void Sanitizes_url_hostile_characters()
    {
        var id = DisplayIdentity.ExtractStableId(@"\\?\DISPLAY#AB C/1#x#{g}", @"\\.\DISPLAY1");
        Assert.DoesNotContain('/', id);
        Assert.DoesNotContain(' ', id);
        Assert.DoesNotContain('#', id);
    }

    [Theory]
    [InlineData("RTK409A-5-3e35ac4-0-UID4353", true)]
    [InlineData("MONITOR-RTK409A--4d36e96e-e325-11ce-bfc1-08002be10318--0001", true)]
    [InlineData("Default_Monitor-5-abc-0-UID1", true)]
    [InlineData("", false)]
    [InlineData(@"\\.\DISPLAY1", false)]
    [InlineData("display1", false)]
    [InlineData("display-unknown", false)]
    public void IsHardwareId_rejects_adapter_name_fallbacks(string id, bool expected)
        => Assert.Equal(expected, DisplayIdentity.IsHardwareId(id));

    private const uint Active = DisplayIdentity.DISPLAY_DEVICE_ACTIVE;
    private const uint Attached = 0x2; // DISPLAY_DEVICE_ATTACHED, not sufficient on its own

    [Fact]
    public void Idle_sibling_at_child_zero_yields_the_active_child()
    {
        Assert.Equal(1, DisplayIdentity.PickDrivenChild(new uint[] { Attached, Active | Attached }));
    }

    [Fact]
    public void Active_at_child_zero_keeps_child_zero()
    {
        Assert.Equal(0, DisplayIdentity.PickDrivenChild(new uint[] { Active | Attached, Attached }));
    }

    [Fact]
    public void No_active_flag_anywhere_falls_back_to_child_zero()
    {
        Assert.Equal(0, DisplayIdentity.PickDrivenChild(new uint[] { 0, Attached }));
    }

    [Fact]
    public void Several_active_takes_the_first()
    {
        Assert.Equal(1, DisplayIdentity.PickDrivenChild(new uint[] { 0, Active, Active }));
    }

    [Fact]
    public void No_children_reports_none()
    {
        Assert.Equal(-1, DisplayIdentity.PickDrivenChild(new uint[0]));
    }
}
