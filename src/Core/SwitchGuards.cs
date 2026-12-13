using System;
using System.Collections.Generic;

namespace SonicSwitch.Core;

/// <summary>
/// Remembers the default endpoint SonicSwitch itself just set, so the "default changed" notification that Windows
/// sends back for our own change is not treated as another app's change (which would cost a full re-enumeration).
/// A different device id is never suppressed, so a real foreign change is still seen. Pure logic, thread-safe
/// (written by the audio worker, read by the COM callback thread).
/// </summary>
public sealed class SelfEchoFilter
{
    public const int WindowMs = 2500;
    readonly object _lock = new();
    string? _renderId, _captureId;
    long _renderUntil, _captureUntil;

    public void Expect(bool capture, string id, long nowMs)
    {
        lock (_lock)
        {
            if (capture) { _captureId = id; _captureUntil = nowMs + WindowMs; }
            else { _renderId = id; _renderUntil = nowMs + WindowMs; }
        }
    }

    public bool IsEcho(bool capture, string? id, long nowMs)
    {
        if (string.IsNullOrEmpty(id)) return false;
        lock (_lock)
        {
            var expected = capture ? _captureId : _renderId;
            var until = capture ? _captureUntil : _renderUntil;
            return expected != null && nowMs < until && string.Equals(expected, id, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Clear() { lock (_lock) { _renderId = _captureId = null; _renderUntil = _captureUntil = 0; } }
}

/// <summary>
/// Detects that something else keeps undoing our switches (a virtual audio router, a headset app, or a Bluetooth
/// endpoint that keeps dropping out and returning) and paces further switching with a short, growing pause.
/// Each default-endpoint change interrupts active streams in browsers, so fighting must stop quickly.
/// Fighting = 3 switches within 10 s, or 4 within 30 s (this also catches slower flip-flopping).
/// Pause: 3 s, doubling up to 30 s while it keeps happening within 60 s of the previous pause.
/// </summary>
public sealed class SwitchLimiter
{
    public const int BurstSwitches = 3, BurstWindowSeconds = 10, SustainedSwitches = 4, SustainedWindowSeconds = 30;
    readonly Queue<DateTime> _log = new();
    DateTime _lastTrip = DateTime.MinValue;
    public int PauseSeconds { get; private set; } = 3;

    public void Record(DateTime now) { _log.Enqueue(now); Prune(now); }

    void Prune(DateTime now)
    {
        while (_log.Count > 0 && (now - _log.Peek()).TotalSeconds > SustainedWindowSeconds) _log.Dequeue();
    }

    public bool IsFighting(DateTime now)
    {
        Prune(now);
        if (_log.Count >= SustainedSwitches) return true;
        int burst = 0;
        foreach (var t in _log) if ((now - t).TotalSeconds <= BurstWindowSeconds) burst++;
        return burst >= BurstSwitches;
    }

    /// <summary>Registers a pause and returns its length in seconds.</summary>
    public int Trip(DateTime now)
    {
        PauseSeconds = (now - _lastTrip).TotalSeconds < 60 ? Math.Min(30, PauseSeconds * 2) : 3;
        _lastTrip = now;
        return PauseSeconds;
    }
}

public static class FlowRules
{
    /// <summary>
    /// True when the only reason to reconcile was a "default changed" event for the OTHER direction
    /// (e.g. a microphone default change must not trigger an output switch, and vice versa).
    /// </summary>
    public static bool OtherFlowOnly(bool capture, bool defaultEventsOnly, bool renderDefaultEvent, bool captureDefaultEvent)
        => defaultEventsOnly && (capture ? !captureDefaultEvent : !renderDefaultEvent);
}
