using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace SonicSwitch.Core;

/// <summary>
/// Volume lock. NOT thread-safe by design: every method except the COM callback runs on the engine worker thread.
/// The callback (arbitrary COM thread) only posts a message, so it can never block or deadlock.
///
/// Convergence design (event-driven, no polling):
///  * every change by anyone else raises a callback -> one check runs afterwards -> the endpoint is set to the target;
///  * our own writes carry a private context GUID so they never re-trigger us (no feedback loop);
///  * after each write the value is read back; a mismatch (device applied it late/partially) schedules a bounded retry
///    (50, 100, 200 ... ms, max 7 tries) instead of giving up;
///  * there is NO pause/cool-down. If something fights us continuously, the delay between checks is raised to 250 ms
///    (coalescing) but the lock is still enforced and still converges;
///  * the tolerance is half a hardware volume step, so devices with coarse steps never cause endless correction.
/// </summary>
internal sealed class VolumeGuard : IDisposable
{
    static readonly Guid OurContext = new("6f1d2c3a-5b7e-4a90-9c11-a1d0e5b7c0de");
    static readonly Guid IidEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    const int MaxAttempts = 7;

    sealed class Watch
    {
        public string Id = ""; public bool Capture;
        public IAudioEndpointVolume Vol = null!; public Sink Sink = null!;
        public double Tol = 0.6; public int Attempts;
    }

    sealed class Sink : IAudioEndpointVolumeCallback
    {
        readonly VolumeGuard _g;
        public Sink(VolumeGuard g) => _g = g;
        public void OnNotify(IntPtr data)
        {
            if (data == IntPtr.Zero) return;
            try { if (Marshal.PtrToStructure<Guid>(data) == OurContext) return; } catch { return; }
            _g._post(_g.EventDelayMs);      // non-blocking message to the worker
        }
    }

    readonly Func<string, bool, int?> _target;   // null = not locked right now
    readonly Action<int> _post;                  // post a Volume trigger after N ms
    readonly Dictionary<string, Watch> _watch = new();
    readonly Queue<DateTime> _restores = new();
    DateTime _lastFightLog = DateTime.MinValue;
    volatile int _count, _eventDelay;

    public VolumeGuard(Func<string, bool, int?> target, Action<int> post) { _target = target; _post = post; }

    public int Count => _count;
    public int EventDelayMs => _eventDelay;
    public bool FightMode => _eventDelay > 0;

    static string Key(string id, bool cap) => (cap ? "c:" : "r:") + id;

    public void Sync(IEnumerable<(string id, bool capture)> wanted)
    {
        var want = wanted.DistinctBy(w => Key(w.id, w.capture)).ToList();
        var keys = new HashSet<string>(want.Select(w => Key(w.id, w.capture)));
        foreach (var k in _watch.Keys.Where(k => !keys.Contains(k)).ToList()) Drop(k);
        foreach (var (id, cap) in want)
        {
            if (_watch.ContainsKey(Key(id, cap))) continue;
            var w = Open(id, cap);
            if (w != null) _watch[Key(id, cap)] = w;
        }
        _count = _watch.Count;
    }

    Watch? Open(string id, bool cap)
    {
        IMMDeviceEnumerator? en = null; IMMDevice? dev = null; IntPtr p = IntPtr.Zero;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(id, out dev);
            var iid = IidEndpointVolume;
            dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out p);
            var vol = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(p);
            var w = new Watch { Id = id, Capture = cap, Vol = vol };
            try { vol.GetVolumeStepInfo(out uint _, out uint steps); if (steps > 1) w.Tol = Math.Clamp(50.0 / (steps - 1) + 0.15, 0.3, 2.0); } catch { }
            w.Sink = new Sink(this);
            vol.RegisterControlChangeNotify(w.Sink);
            return w;
        }
        catch (Exception ex) { Log.Warn("Volume watch could not be opened: " + ex.Message); return null; }
        finally
        {
            if (p != IntPtr.Zero) Marshal.Release(p);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (en != null) Marshal.ReleaseComObject(en);
        }
    }

    void Drop(string key)
    {
        if (!_watch.Remove(key, out var w)) return;
        try { w.Vol.UnregisterControlChangeNotify(w.Sink); } catch { }
        try { Marshal.ReleaseComObject(w.Vol); } catch { }
    }

    public void Clear() { foreach (var k in _watch.Keys.ToList()) Drop(k); _count = 0; }

    public int? GetPercent(string? id, bool cap)
    {
        if (id == null || !_watch.TryGetValue(Key(id, cap), out var w)) return null;
        try { w.Vol.GetMasterVolumeLevelScalar(out float v); return (int)Math.Round(v * 100f); } catch { return null; }
    }

    public void SetOnce(string id, bool cap, int percent)
    {
        if (!_watch.TryGetValue(Key(id, cap), out var w)) return;
        try { var ctx = OurContext; w.Vol.SetMasterVolumeLevelScalar(Math.Clamp(percent, 0, 100) / 100f, ref ctx); }
        catch (Exception ex) { Log.Warn("Volume set failed: " + ex.Message); }
    }

    /// <summary>Enforces every active lock once. Returns the delay (ms) after which another check is needed, or 0 when converged.</summary>
    public int Check()
    {
        int retryIn = 0;
        foreach (var w in _watch.Values.ToList())
        {
            try
            {
                int? target = _target(w.Id, w.Capture);
                if (target == null) { w.Attempts = 0; continue; }
                w.Vol.GetMasterVolumeLevelScalar(out float cur);
                if (Math.Abs(cur * 100.0 - target.Value) <= w.Tol) { w.Attempts = 0; continue; }

                var ctx = OurContext;
                w.Vol.SetMasterVolumeLevelScalar(target.Value / 100f, ref ctx);
                NoteRestore(w, cur, target.Value);

                w.Vol.GetMasterVolumeLevelScalar(out float after);       // verify: did it stick?
                if (Math.Abs(after * 100.0 - target.Value) <= w.Tol) { w.Attempts = 0; continue; }
                retryIn = Math.Max(retryIn, Backoff(w));
            }
            catch (Exception ex)
            {
                Log.Warn("Volume lock write failed: " + ex.Message);
                retryIn = Math.Max(retryIn, Backoff(w));
            }
        }
        return retryIn;
    }

    int Backoff(Watch w)
    {
        w.Attempts++;
        if (w.Attempts > MaxAttempts) { Log.Warn("Volume lock could not be applied after several tries; waiting for the next change event"); w.Attempts = 0; return 0; }
        return 50 << (w.Attempts - 1);       // 50, 100, 200 ... 3200 ms
    }

    void NoteRestore(Watch w, float cur, int target)
    {
        var now = DateTime.UtcNow;
        _restores.Enqueue(now);
        while (_restores.Count > 0 && (now - _restores.Peek()).TotalSeconds > 5) _restores.Dequeue();
        _eventDelay = _restores.Count >= 40 ? 250 : (_restores.Count < 10 ? 0 : _eventDelay);   // coalesce under a fight, never pause
        if (_restores.Count >= 40 && (now - _lastFightLog).TotalSeconds > 30)
        { _lastFightLog = now; Log.Warn("Another app is changing the volume very frequently; coalescing checks to 250 ms (lock still enforced)"); }
        if (_restores.Count < 10) Log.Info($"Volume lock: {(w.Capture ? "microphone" : "playback")} {cur * 100f:0}% -> {target}%");
    }

    public void Dispose() { Clear(); }
}
