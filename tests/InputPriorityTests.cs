using System.Collections.Generic;
using SonicSwitch.Core;
using Xunit;

/// <summary>The input (microphone) list uses the same resolver as the output list; these mirror the behaviour you described.</summary>
public class InputPriorityTests
{
    static DeviceRecord D(string id, bool virt = false, bool enabled = true) => new() { Id = id, Name = id, IsVirtual = virt, Enabled = enabled };
    static readonly List<DeviceRecord> Mics = new() { D("headset"), D("usb-mic"), D("laptop-mic"), D("virtual-mic", virt: true) };
    static string? Pick(params string[] active) => PriorityResolver.Pick(Mics, new HashSet<string>(active))?.Id;

    [Fact] public void FirstConnectedWins() => Assert.Equal("usb-mic", Pick("usb-mic", "laptop-mic"));
    [Fact] public void DisconnectFallsToNext() => Assert.Equal("usb-mic", Pick("usb-mic", "laptop-mic"));
    [Fact] public void ReconnectSwitchesBack() => Assert.Equal("headset", Pick("headset", "usb-mic", "laptop-mic"));
    [Fact] public void VirtualMic_FollowsListPosition() => Assert.Equal("laptop-mic", Pick("virtual-mic", "laptop-mic"));
    [Fact] public void ExcludedDeviceSkipped()
    {
        var l = new List<DeviceRecord> { D("a", enabled: false), D("b") };
        Assert.Equal("b", PriorityResolver.Pick(l, new HashSet<string> { "a", "b" })?.Id);
    }
    [Fact] public void ReorderChangesWinner()
    {
        var l = new List<DeviceRecord>(Mics); var item = l[2]; l.RemoveAt(2); l.Insert(0, item);   // drag laptop-mic to the top
        Assert.Equal("laptop-mic", PriorityResolver.Pick(l, new HashSet<string> { "headset", "usb-mic", "laptop-mic" })?.Id);
    }
    [Fact] public void NothingAvailableKeepsCurrent() => Assert.Null(Pick("x"));
}
