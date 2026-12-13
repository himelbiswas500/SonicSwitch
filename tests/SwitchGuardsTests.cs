using System;
using SonicSwitch.Core;
using Xunit;

public class SelfEchoFilterTests
{
    [Fact] public void EchoOfOwnChangeIsIgnoredInsideWindow()
    {
        var f = new SelfEchoFilter(); f.Expect(false, "buds", 1000);
        Assert.True(f.IsEcho(false, "buds", 1000 + SelfEchoFilter.WindowMs - 1));
    }
    [Fact] public void EchoExpiresAfterWindow()
    {
        var f = new SelfEchoFilter(); f.Expect(false, "buds", 1000);
        Assert.False(f.IsEcho(false, "buds", 1000 + SelfEchoFilter.WindowMs));
    }
    [Fact] public void ForeignChangeToAnotherDeviceIsNeverIgnored()
    {
        var f = new SelfEchoFilter(); f.Expect(false, "buds", 1000);
        Assert.False(f.IsEcho(false, "sonar-chat", 1100));
    }
    [Fact] public void EveryRoleCallbackOfOneSwitchIsIgnored()
    {
        var f = new SelfEchoFilter(); f.Expect(false, "buds", 1000);       // Console + Multimedia + Communications all report the same id
        for (int i = 0; i < 3; i++) Assert.True(f.IsEcho(false, "buds", 1200 + i));
    }
    [Fact] public void OutputAndMicrophoneAreIndependent()
    {
        var f = new SelfEchoFilter(); f.Expect(false, "buds", 1000);
        Assert.False(f.IsEcho(true, "buds", 1100));
    }
    [Fact] public void IdComparisonIgnoresCase() { var f = new SelfEchoFilter(); f.Expect(false, "{ABC}", 0); Assert.True(f.IsEcho(false, "{abc}", 10)); }
    [Fact] public void NullOrEmptyIdIsNotAnEcho() { var f = new SelfEchoFilter(); f.Expect(false, "a", 0); Assert.False(f.IsEcho(false, null, 1)); Assert.False(f.IsEcho(false, "", 1)); }
    [Fact] public void ClearForgetsExpectation() { var f = new SelfEchoFilter(); f.Expect(true, "m", 0); f.Clear(); Assert.False(f.IsEcho(true, "m", 1)); }
}

public class SwitchLimiterTests
{
    static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact] public void TwoQuickSwitchesAreNormal()
    {
        var l = new SwitchLimiter(); l.Record(T0); l.Record(T0.AddSeconds(2));
        Assert.False(l.IsFighting(T0.AddSeconds(3)));
    }
    [Fact] public void ThreeSwitchesInTenSecondsIsAFight()
    {
        var l = new SwitchLimiter(); l.Record(T0); l.Record(T0.AddSeconds(2)); l.Record(T0.AddSeconds(4));
        Assert.True(l.IsFighting(T0.AddSeconds(5)));
    }
    [Fact] public void SlowFlipFlopIsCaughtBySustainedWindow()
    {
        var l = new SwitchLimiter();                                       // a Bluetooth endpoint flapping every ~9 s
        for (int i = 0; i < 4; i++) l.Record(T0.AddSeconds(9 * i));
        Assert.True(l.IsFighting(T0.AddSeconds(27)));
    }
    [Fact] public void ThreeSlowSwitchesInThirtySecondsAreAllowed()
    {
        var l = new SwitchLimiter();
        for (int i = 0; i < 3; i++) l.Record(T0.AddSeconds(12 * i));
        Assert.False(l.IsFighting(T0.AddSeconds(30)));
    }
    [Fact] public void OldSwitchesAgeOut()
    {
        var l = new SwitchLimiter(); l.Record(T0); l.Record(T0.AddSeconds(1)); l.Record(T0.AddSeconds(2)); l.Record(T0.AddSeconds(3));
        Assert.True(l.IsFighting(T0.AddSeconds(4)));
        Assert.False(l.IsFighting(T0.AddSeconds(40)));
    }
    [Fact] public void PauseGrowsThenCapsAtThirty()
    {
        var l = new SwitchLimiter(); var t = T0; var seen = new int[6];
        for (int i = 0; i < 6; i++) { seen[i] = l.Trip(t); t = t.AddSeconds(5); }
        Assert.Equal(new[] { 3, 6, 12, 24, 30, 30 }, seen);
    }
    [Fact] public void PauseResetsAfterQuietMinute()
    {
        var l = new SwitchLimiter(); l.Trip(T0); l.Trip(T0.AddSeconds(5));
        Assert.Equal(3, l.Trip(T0.AddSeconds(200)));
    }
    [Fact] public void FightIsBoundedNoMatterHowManyEvents()
    {
        // Simulates a router that undoes every switch: with the limiter, switches stay bounded per minute.
        var l = new SwitchLimiter(); var t = T0; int switches = 0; DateTime pausedUntil = DateTime.MinValue;
        for (int step = 0; step < 600; step++, t = t.AddMilliseconds(500))          // 5 minutes of 500 ms events
        {
            if (t < pausedUntil) continue;
            if (l.IsFighting(t)) { pausedUntil = t.AddSeconds(l.Trip(t)); continue; }
            l.Record(t); switches++;
        }
        Assert.True(switches <= 40, $"too many switches: {switches}");   // the old limit allowed hundreds
    }
}

public class FlowRulesTests
{
    [Fact] public void MicDefaultChangeDoesNotTriggerOutputSwitch() => Assert.True(FlowRules.OtherFlowOnly(capture: false, defaultEventsOnly: true, renderDefaultEvent: false, captureDefaultEvent: true));
    [Fact] public void OutputDefaultChangeDoesNotTriggerMicSwitch() => Assert.True(FlowRules.OtherFlowOnly(capture: true, defaultEventsOnly: true, renderDefaultEvent: true, captureDefaultEvent: false));
    [Fact] public void OwnDirectionIsStillHandled()
    {
        Assert.False(FlowRules.OtherFlowOnly(false, true, true, false));
        Assert.False(FlowRules.OtherFlowOnly(true, true, false, true));
    }
    [Fact] public void BothDirectionsChangedHandlesBoth()
    {
        Assert.False(FlowRules.OtherFlowOnly(false, true, true, true));
        Assert.False(FlowRules.OtherFlowOnly(true, true, true, true));
    }
    [Fact] public void DeviceEventsAlwaysHandleBothDirections()
    {
        Assert.False(FlowRules.OtherFlowOnly(false, false, false, true));    // e.g. DeviceSet mixed in
        Assert.False(FlowRules.OtherFlowOnly(true, false, true, false));
    }
}
