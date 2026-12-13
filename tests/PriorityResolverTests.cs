using System.Collections.Generic;
using SonicSwitch.Core;
using Xunit;

public class PriorityResolverTests
{
    static DeviceRecord D(string id, bool virt = false, bool enabled = true) => new() { Id = id, Name = id, IsVirtual = virt, Enabled = enabled };

    static readonly List<DeviceRecord> List = new() { D("buds"), D("ab13x"), D("speakers"), D("virtual-mixer", virt: true) };

    static string? Pick(params string[] active) => PriorityResolver.Pick(List, new HashSet<string>(active))?.Id;

    [Fact] public void AllConnected_UsesTop() => Assert.Equal("buds", Pick("buds", "ab13x", "speakers", "virtual-mixer"));
    [Fact] public void BudsGone_FallsToUsb() => Assert.Equal("ab13x", Pick("ab13x", "speakers"));
    [Fact] public void UsbGone_FallsToSpeakers() => Assert.Equal("speakers", Pick("speakers"));
    [Fact] public void BudsReturn_AlwaysSwitchesBack() => Assert.Equal("buds", Pick("buds", "ab13x", "speakers"));

    // Virtual devices are ordinary devices: the list position decides.
    [Fact] public void VirtualDevice_IsUsed_WhenItIsTheOnlyOneAvailable() => Assert.Equal("virtual-mixer", Pick("virtual-mixer"));
    [Fact] public void VirtualDevice_OnTop_Wins()
    {
        var l = new List<DeviceRecord> { D("virtual-mixer", virt: true), D("speakers") };
        Assert.Equal("virtual-mixer", PriorityResolver.Pick(l, new HashSet<string> { "virtual-mixer", "speakers" })?.Id);
    }
    [Fact] public void PhysicalAbove_Virtual_Wins() => Assert.Equal("buds", Pick("buds", "virtual-mixer"));

    [Fact] public void Defaults_SkipBluetoothMic_IsOn() => Assert.True(new Settings().SkipBluetoothMic);

    [Fact] public void DisabledDevice_IsSkipped()
    {
        var l = new List<DeviceRecord> { D("a", enabled: false), D("b") };
        Assert.Equal("b", PriorityResolver.Pick(l, new HashSet<string> { "a", "b" })?.Id);
    }

    [Fact] public void NothingAvailable_ReturnsNull() => Assert.Null(Pick("x"));
}
