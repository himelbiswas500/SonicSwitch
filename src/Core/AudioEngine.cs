using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace SonicSwitch.Core;

[Flags]
internal enum Trigger { None = 0, Startup = 1, DeviceSet = 2, DefaultChange = 4, Resume = 8, Service = 16, User = 32, Capture = 64, Volume = 128, Retry = 256 }

internal sealed record DeviceView(string Id, string WindowsName, string? CustomName, bool Enabled, bool IsVirtual,
                                  string Kind, string Maker, uint State, bool IsDefault, bool IsTarget, int? Volume, bool VolumeLock, bool Pinned)
{
    public bool Active => State == CoreAudio.Active;
    public string DisplayName => IsVirtual || string.IsNullOrWhiteSpace(CustomName) ? WindowsName : CustomName!;   // virtual devices are never renamed
}

internal sealed record EngineState(IReadOnlyList<DeviceView> Devices, IReadOnlyList<DeviceView> Capture, string? DefaultId,
                                   string? TargetId, string Situation, bool AutoSwitch, int PlayVol, int MicVol, bool Unlocked, string MicSituation);
internal sealed record SwitchInfo(string DeviceName, string Reason);

/// <summary>All per-direction switching state. Output and input each get their own instance, driven by the SAME code paths.</summary>
internal sealed class FlowCtx
{
    public FlowCtx(bool capture, string noun) { Capture = capture; Noun = noun; }
    public readonly bool Capture; public readonly string Noun;
    public EDataFlow Flow => Capture ? EDataFlow.Capture : EDataFlow.Render;
    public readonly SwitchLimiter Limiter = new();      // detects another app (or a flapping endpoint) undoing our switches
    public readonly Queue<DateTime> Trips = new();    // times switching was paused because another app kept fighting (last 5 minutes)
    public volatile int RecentTrips;
    public DateTime PausedUntil = DateTime.MinValue;
    public int Fail;
    public string FailName = "";
    public string? TargetId, DefaultId;
    public long NSwitch;
    public List<DeviceSnapshot> Snaps = new();
    public readonly Dictionary<string, uint> States = new();
}

internal readonly record struct Plan(bool Enforce, string? Id, string Name, List<ERole> Roles, string? PrevName, bool PrevActive);

/// <summary>
/// Strict threading model:
///  * ONE worker thread (MTA) performs every Windows audio (COM) call, one operation at a time (this is what serialises switching).
///  * The UI never calls COM and never waits for the worker: it edits config briefly, then posts a message.
///  * COM notification callbacks only post a message; the config lock is never held across a COM call.
///  * The worker sleeps in Monitor.Wait (0 CPU) until a message arrives; debouncing is a deadline, not a timer loop.
///  * Failures use bounded exponential back-off; a circuit breaker stops event storms; a hang timer reports a stuck call.
///  * Output and microphone switching use identical logic (FlowCtx) but separate priority lists and failure state.
/// </summary>
internal sealed class AudioEngine : IDisposable
{
    const int DebounceMs = 400;
    const int MaxRetries = 6, HangMs = 15000, RunsPerWindow = 20;
    const Trigger DefaultOnly = Trigger.DefaultChange | Trigger.Capture;

    readonly ConfigStore _store;
    readonly object _cfg;                              // config lock: short critical sections only
    readonly SelfEchoFilter _echo = new();             // ignores the notification Windows sends for our own default change
    readonly object _sig = new();                      // mailbox lock
    readonly Queue<Action> _cmds = new();
    readonly Thread _worker;
    readonly Timer _startDelay, _retry, _relock, _breaker, _hang;
    readonly VolumeGuard _guard;
    readonly DateTime _notBefore;
    readonly FlowCtx _out = new(false, "output"), _in = new(true, "microphone");

    int _pending; long _wakeAt; bool _stop;            // under _sig
    long _evStart, _evCount;                           // under _sig (storm detector)

    // worker-owned state
    IMMDeviceEnumerator? _enum; NotificationClient? _client;
    AudioServiceWatcher? _watcher;
    readonly Queue<DateTime> _runLog = new();
    DateTime _breakerUntil = DateTime.MinValue;
    int _reconFail;
    string? _lastDefOut, _lastDefIn;
    string _lastSig = "", _lastDevSig = "";
    long _nRecon, _nSwitchFail, _nReconFail, _nBreaker, _regCount;
    MicLevelMeter? _meter; Timer? _testTimer; int _levelPending; long _testEnds;

    volatile bool _unlocked, _volResync, _hung, _disposed, _refreshProps;
    volatile EngineState? _last;

    public event Action<EngineState, SwitchInfo?>? Changed;
    /// <summary>Microphone test level 0..1; -1 = test stopped, -2 = no default microphone, -3 = could not start.</summary>
    public event Action<float>? MicLevel;
    /// <summary>Raised after settings/config were edited, reset or imported (App re-registers hotkeys).</summary>
    public event Action? ConfigApplied;
    public EngineState? Last => _last;
    public Settings Settings => _store.Config.Settings;
    public bool Unlocked => _unlocked;

    public AudioEngine(ConfigStore store)
    {
        _store = store; _cfg = store.Sync;
        _notBefore = DateTime.UtcNow.AddSeconds(Math.Clamp(store.Config.Settings.StartupDelaySeconds, 0, 120));
        _startDelay = new Timer(_ => Post(Trigger.Startup, 0), null, Timeout.Infinite, Timeout.Infinite);
        _retry = new Timer(_ => Post(Trigger.Retry, 0), null, Timeout.Infinite, Timeout.Infinite);
        _breaker = new Timer(_ => Post(Trigger.Retry, 0), null, Timeout.Infinite, Timeout.Infinite);
        _relock = new Timer(_ => SetUnlocked(false), null, Timeout.Infinite, Timeout.Infinite);
        _hang = new Timer(_ => OnHang(), null, Timeout.Infinite, Timeout.Infinite);
        _guard = new VolumeGuard(TargetFor, ms => Post(Trigger.Volume, ms));
        _worker = new Thread(Run) { IsBackground = true, Name = "AudioEngine" };
        _worker.SetApartmentState(ApartmentState.MTA);
    }

    // ------------------------- lifecycle -------------------------

    public void Start()
    {
        _worker.Start();
        Command(Register);                                   // monitoring starts immediately; the startup delay only gates switching
        Command(RepairDisabledByOldVersion);
        SystemEvents.PowerModeChanged += OnPower;
        _watcher = new AudioServiceWatcher(running =>
        {
            if (!running) return;
            Command(Register);                               // old registration died with the service
            Post(Trigger.Service, 1500);
        });
        _watcher.Start();
        Post(Trigger.Startup, 150);
    }

    void OnPower(object? s, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Post(Trigger.Resume, 2500);   // let Bluetooth/USB re-enumerate first
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPower;
        _watcher?.Dispose();
        lock (_sig) { _stop = true; Monitor.PulseAll(_sig); }
        _worker.Join(1500);
        foreach (var t in new[] { _startDelay, _retry, _breaker, _relock, _hang }) t.Dispose();
    }

    // ------------------------- mailbox -------------------------

    internal void Post(Trigger t, int delayMs = DebounceMs)
    {
        bool storm = false; long count = 0;
        lock (_sig)
        {
            if (_stop) return;
            long now = Environment.TickCount64;
            if (now - _evStart > 10000) { if (_evCount >= 30) { storm = true; count = _evCount; } _evStart = now; _evCount = 0; }
            _evCount++;
            long wake = now + delayMs;
            _wakeAt = _pending == 0 ? wake : Math.Max(_wakeAt, wake);       // sliding debounce, never earlier than a pending delay
            if ((t & (Trigger.User | Trigger.Volume)) != 0) _wakeAt = Math.Min(_wakeAt, wake);   // user actions and volume events are not delayed
            _pending |= (int)t;
            Monitor.PulseAll(_sig);
        }
        if (storm) Log.Warn($"Event storm: {count} audio events in 10 s");
    }

    void Command(Action a)
    {
        lock (_sig) { if (_stop) return; _cmds.Enqueue(a); Monitor.PulseAll(_sig); }
    }

    void Run()
    {
        while (true)
        {
            Action? cmd = null; Trigger t = Trigger.None;
            lock (_sig)
            {
                while (true)
                {
                    if (_stop) goto done;
                    if (_cmds.Count > 0) { cmd = _cmds.Dequeue(); break; }
                    long now = Environment.TickCount64;
                    if (_pending != 0 && now >= _wakeAt) { t = (Trigger)_pending; _pending = 0; break; }
                    if (_pending != 0) Monitor.Wait(_sig, (int)Math.Clamp(_wakeAt - now, 1, int.MaxValue));
                    else Monitor.Wait(_sig);                                   // idle: blocked, zero CPU
                }
            }
            try
            {
                _hang.Change(HangMs, Timeout.Infinite);
                if (cmd != null) cmd(); else Execute(t);
            }
            catch (Exception ex) { OnWorkerFault(ex); }
            finally { try { _hang.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { } if (_hung) { _hung = false; Log.Info("Audio engine responsive again"); } }
        }
    done:
        StopMicTestCore();
        try { if (_enum != null && _client != null) _enum.UnregisterEndpointNotificationCallback(_client); } catch { }
        _guard.Dispose();
    }

    void OnHang()
    {
        _hung = true;
        Log.Error("An audio operation has been running for more than 15 s (audio service not responding?). The UI stays responsive.");
        var l = _last;
        if (l != null) Changed?.Invoke(l with { Situation = "Windows audio is not responding. The app stays usable and will recover when it does." }, null);
    }

    void OnWorkerFault(Exception ex)
    {
        _nReconFail++; _reconFail++;
        Log.Error($"Audio engine operation failed (#{_reconFail})", ex);
        if (_reconFail >= 2) Recover();
        ScheduleRetry(_reconFail, "engine fault");
    }

    void ScheduleRetry(int attempt, string what)
    {
        if (attempt > MaxRetries) { Log.Warn($"Giving up on '{what}' until the next device event"); return; }
        int ms = Math.Min(60000, 1000 << Math.Min(attempt - 1, 6));
        Log.Warn($"Retrying '{what}' in {ms / 1000} s (attempt {attempt}/{MaxRetries})");
        ArmRetry(ms);
    }

    DateTime _retryDue = DateTime.MinValue;               // worker-owned: when the shared retry timer is due

    /// <summary>
    /// One shared one-shot wake-up. A later request never replaces an earlier one that is still pending (that is how a
    /// pause end or a failed-switch retry could be lost); the run that wakes up re-arms for whatever is still waiting.
    /// </summary>
    void ArmRetry(int ms)
    {
        var now = DateTime.UtcNow; var due = now.AddMilliseconds(ms);
        if (_retryDue > now && _retryDue <= due) return;
        _retryDue = due;
        try { _retry.Change(ms, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    void Recover()
    {
        Log.Warn("Re-initialising audio interfaces");
        try { _guard.Clear(); } catch { }
        Register();
    }

    /// <summary>
    /// After sleep: interfaces opened before sleep can be stale, so start from fresh ones. Runs once per wake, on the worker.
    /// Nothing is polled; the only extra work is one more look 12 s after waking (slow Bluetooth reconnects).
    /// </summary>
    void RefreshAfterResume()
    {
        Log.Info("Resumed from sleep: refreshing audio interfaces");
        try { _guard.Clear(); SyncVolumeWatches(); } catch (Exception ex) { Log.Warn("Volume interfaces could not be refreshed after sleep: " + ex.Message); }
        _refreshProps = true;                                    // device names/properties are re-read once
        Register();                                              // replaces the notification registration (never more than one live)
        var now = DateTime.UtcNow;
        if (now >= _out.PausedUntil && now >= _in.PausedUntil)   // a pending pause already schedules its own wake-up
            ArmRetry(12000);
    }

    void Register()
    {
        try
        {
            if (_enum != null && _client != null) { try { _enum.UnregisterEndpointNotificationCallback(_client); } catch { } Marshal.FinalReleaseComObject(_enum); _enum = null; }
            _client = new NotificationClient(this);
            _enum = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            _enum.RegisterEndpointNotificationCallback(_client);
            _regCount++;                                   // exactly one live registration at any time
        }
        catch (Exception ex) { _enum = null; Log.Warn("Notification registration failed (audio service not up yet?): " + ex.Message); }
    }

    /// <summary>
    /// Legacy migration: re-enables endpoints that an earlier development build had disabled through a since-removed "hide" option
    /// (only devices flagged in the saved configuration; devices disabled by the user are never touched). A no-op for new installs.
    /// </summary>
    void RepairDisabledByOldVersion()
    {
        List<(string id, string name)> items;
        lock (_cfg) items = _store.Config.Devices.Concat(_store.Config.Capture).Where(r => r.HiddenInWindows).Select(r => (r.Id, r.Name)).ToList();
        if (items.Count == 0) return;
        foreach (var (id, name) in items)
        {
            try { CoreAudio.SetVisibility(id, true); Log.Warn($"Re-enabled '{name}' (an earlier version had disabled it)"); }
            catch (Exception ex) { Log.Warn($"Could not re-enable '{name}': {ex.Message}"); }
        }
        lock (_cfg) { foreach (var r in _store.Config.Devices.Concat(_store.Config.Capture)) r.HiddenInWindows = false; _store.ScheduleSave(); }
        Post(Trigger.User, 0);
    }

    // ------------------------- worker: dispatch -------------------------

    void Execute(Trigger t)
    {
        if ((t & Trigger.Resume) != 0) RefreshAfterResume();     // first thing after waking from sleep, even if the breaker is open
        if ((t & Trigger.Volume) != 0)                      // volume enforcement is never blocked by the breaker or by device work
        {
            VolumeWork();
            t &= ~Trigger.Volume;
            if (t == Trigger.None) return;
        }
        var now = DateTime.UtcNow;
        if ((t & (Trigger.DeviceSet | Trigger.Resume | Trigger.Service | Trigger.User | Trigger.Startup)) != 0) { _out.Fail = 0; _in.Fail = 0; }

        if (now < _breakerUntil && (t & Trigger.User) == 0) return;   // circuit open: drop events; one catch-up run is scheduled
        while (_runLog.Count > 0 && (now - _runLog.Peek()).TotalSeconds > 10) _runLog.Dequeue();
        if (_runLog.Count >= RunsPerWindow && (t & Trigger.User) == 0)
        {
            _breakerUntil = now.AddSeconds(30); _nBreaker++; _runLog.Clear();
            Log.Warn($"Circuit breaker: {RunsPerWindow}+ reconciles in 10 s. Automatic processing paused for 30 s.");
            try { _breaker.Change(30500, Timeout.Infinite); } catch (ObjectDisposedException) { }
            Publish(t, null, true);
            return;
        }
        _runLog.Enqueue(now);
        Reconcile(t);
    }

    void Reconcile(Trigger t)
    {
        _nRecon++;
        if (_refreshProps) { _refreshProps = false; CoreAudio.ClearCache(); }
        List<DeviceSnapshot> render, capture; string? curOut, curIn;
        try
        {
            render = CoreAudio.Enumerate(EDataFlow.Render);
            capture = CoreAudio.Enumerate(EDataFlow.Capture);
            curOut = CoreAudio.GetDefaultId(ERole.Console);
            curIn = CoreAudio.GetDefaultId(ERole.Console, EDataFlow.Capture);
        }
        catch (Exception ex)
        {
            _nReconFail++; _reconFail++;
            Log.Warn("Device enumeration failed (audio stack not ready?): " + ex.Message);
            if (_reconFail >= 2) Recover();
            ScheduleRetry(_reconFail, "device enumeration");
            return;
        }
        _reconFail = 0;
        Load(_out, render); Load(_in, capture);
        if (DateTime.UtcNow < _notBefore)     // one-shot wake-up when the startup delay ends; no polling
            try { _startDelay.Change((int)(_notBefore - DateTime.UtcNow).TotalMilliseconds + 100, Timeout.Infinite); } catch (ObjectDisposedException) { }

        Plan po, pi;
        lock (_cfg)
        {
            var cfg = _store.Config;
            SyncRecords(render, cfg.Devices, cfg); SyncRecords(capture, cfg.Capture, cfg);
            po = PlanFlow(_out, t, curOut, cfg);
            pi = PlanFlow(_in, t, curIn, cfg);
        }

        SwitchInfo? sw = null;
        if (po.Enforce) sw = ApplyFlow(_out, po, t);
        if (pi.Enforce) ApplyFlow(_in, pi, t);

        // A flow that has a target but is still paused (something keeps undoing our switches) must wake up when its pause ends.
        double leftMs = 0; var after = DateTime.UtcNow;
        foreach (var f in new[] { _out, _in })
            if (f.TargetId != null && f.PausedUntil > after) { var ms = (f.PausedUntil - after).TotalMilliseconds; if (leftMs == 0 || ms < leftMs) leftMs = ms; }
        if (leftMs > 0) ArmRetry((int)leftMs + 100);

        _out.DefaultId = CoreAudio.GetDefaultId(ERole.Console);
        _in.DefaultId = CoreAudio.GetDefaultId(ERole.Console, EDataFlow.Capture);
        SyncVolume();
        Publish(t, sw, (t & Trigger.User) != 0);
    }

    static void Load(FlowCtx f, List<DeviceSnapshot> snaps)
    {
        f.Snaps = snaps; f.States.Clear();
        foreach (var d in snaps) f.States[d.Id] = d.State;
    }

    void SyncRecords(List<DeviceSnapshot> snaps, List<DeviceRecord> list, AppConfig cfg)
    {
        bool dirty = false; var s = cfg.Settings;
        cfg.Ignored ??= new List<string>();
        // Very first scan only: connected physical devices start above virtual ones, so virtual devices never end up on top by accident.
        IEnumerable<DeviceSnapshot> scan = list.Count == 0 ? snaps.OrderBy(x => x.IsVirtual ? 1 : 0).ThenBy(x => x.State == CoreAudio.Active ? 0 : 1) : snaps;
        var activeIds = new HashSet<string>(snaps.Where(x => x.State == CoreAudio.Active).Select(x => x.Id));
        foreach (var d in scan)
        {
            if (cfg.Ignored.Contains(d.Id))
            {
                if (d.State != CoreAudio.Active) continue;       // removed by the user: stays out of the list until it connects again
                cfg.Ignored.Remove(d.Id); dirty = true;
            }
            var rec = list.Find(r => r.Id == d.Id);              // keyed by endpoint ID
            bool isNew = rec == null;
            if (rec == null) { rec = new DeviceRecord { Id = d.Id, Name = d.Name, Kind = d.Kind, Maker = d.Maker, IsVirtual = d.IsVirtual }; list.Add(rec); dirty = true; }
            else if (rec.Name != d.Name || rec.Kind != d.Kind || rec.Maker != d.Maker || rec.IsVirtual != d.IsVirtual)
            { rec.Name = d.Name; rec.Kind = d.Kind; rec.Maker = d.Maker; rec.IsVirtual = d.IsVirtual; dirty = true; }

            if (d.State == CoreAudio.Active && MergeRepaired(list, rec, isNew, activeIds)) dirty = true;

            // Bluetooth earphones/headphones you actually connect stay in the list (once; unpinning by hand sticks).
            if (s.AutoPinBluetooth && !rec.AutoPinned && d.State == CoreAudio.Active && rec.Kind == "Bluetooth" && !DeviceRules.IsHandsFree(rec.Name))
            { rec.Pinned = true; rec.AutoPinned = true; dirty = true; }
        }
        if (dirty) _store.ScheduleSave();
    }

    /// <summary>Windows gives Bluetooth earphones a new endpoint ID when they are re-paired. The same earphones then take over the old
    /// entry's place and settings instead of showing up twice (the old one would stay behind as "Not detected").</summary>
    static bool MergeRepaired(List<DeviceRecord> list, DeviceRecord rec, bool isNew, HashSet<string> activeIds)
    {
        if (rec.Kind != "Bluetooth" || rec.IsVirtual) return false;
        var old = list.Where(g => g != rec && g.Kind == "Bluetooth" && !g.IsVirtual && g.Name == rec.Name && !activeIds.Contains(g.Id)).ToList();
        if (old.Count == 0) return false;
        int slot = Math.Min(list.IndexOf(rec), old.Min(g => list.IndexOf(g)));
        foreach (var g in old)
        {
            if (isNew) rec.Enabled = g.Enabled;
            rec.CustomName ??= g.CustomName; rec.Volume ??= g.Volume;
            rec.VolumeLock |= g.VolumeLock; rec.Pinned |= g.Pinned; rec.AutoPinned |= g.AutoPinned;
            list.Remove(g);
        }
        list.Remove(rec); list.Insert(Math.Min(slot, list.Count), rec);
        return true;
    }

    // Every role is kept on the top device: games and system sounds, media, and calls follow the same priority list.
    static readonly ERole[] AllRoles = { ERole.Console, ERole.Multimedia, ERole.Communications };
    static List<ERole> ManagedRoles() => new(AllRoles);

    static string Display(DeviceRecord r) => r.IsVirtual || string.IsNullOrWhiteSpace(r.CustomName) ? r.Name : r.CustomName!;

    // ------------------------- switching (shared by output and input) -------------------------

    /// <summary>Decides, under the config lock and without COM, what this direction should do.</summary>
    Plan PlanFlow(FlowCtx f, Trigger t, string? cur, AppConfig cfg)
    {
        var s = cfg.Settings; var list = f.Capture ? cfg.Capture : cfg.Devices;
        var active = new HashSet<string>(f.Snaps.Where(d => d.State == CoreAudio.Active).Select(d => d.Id));

        bool auto = f.Capture ? s.AutoSwitchMic : s.AutoSwitch;
        var candidates = f.Capture && s.SkipBluetoothMic ? list.Where(d => d.Kind != "Bluetooth").ToList() : list;   // optional: keep the mic off Bluetooth
        var desired = auto ? PriorityResolver.Pick(candidates, active) : null;
        f.TargetId = desired?.Id;

        bool foreignOnly = (t & ~DefaultOnly) == 0, delayed = DateTime.UtcNow < _notBefore;
        // A pure default-change event for the other direction (e.g. a mic change) must not cause a switch here.
        bool otherFlowOnly = FlowRules.OtherFlowOnly(f.Capture, foreignOnly, (t & Trigger.DefaultChange) != 0, (t & Trigger.Capture) != 0);
        bool enforce = desired != null && DateTime.UtcNow >= f.PausedUntil && !delayed && f.Fail <= MaxRetries
                       && !otherFlowOnly;
        var prev = cur == null ? null : list.Find(d => d.Id == cur);
        return new Plan(enforce, desired?.Id, desired == null ? "" : Display(desired), ManagedRoles(),
                        prev == null ? null : Display(prev), prev != null && active.Contains(prev.Id));
    }

    /// <summary>Switch, then verify. Never throws; failures back off instead of looping.</summary>
    SwitchInfo? ApplyFlow(FlowCtx f, Plan p, Trigger t)
    {
        var now = DateTime.UtcNow;

        var needed = p.Roles.Where(r => CoreAudio.GetDefaultId(r, f.Flow) != p.Id).ToList();
        if (needed.Count == 0) { f.Fail = 0; return null; }              // already correct: no work

        if (f.Limiter.IsFighting(now))                                   // something keeps undoing our switches: short, growing pause (3 s .. 30 s)
        {
            int pause = f.Limiter.Trip(now);
            f.PausedUntil = now.AddSeconds(pause); f.Trips.Enqueue(now);
            Log.Warn($"Another app (or a flapping device) keeps changing the default {f.Noun}; switching paused for {pause} s (last target '{p.Name}')");
            ArmRetry(pause * 1000 + 100);
            return null;
        }

        try
        {
            _echo.Expect(f.Capture, p.Id!, Environment.TickCount64);   // our own change will echo back; don't treat it as foreign
            CoreAudio.SetDefault(p.Id!, needed);
            var bad = needed.Where(r => CoreAudio.GetDefaultId(r, f.Flow) != p.Id).ToList();
            if (bad.Count > 0) throw new InvalidOperationException("Windows did not apply the change for role(s): " + string.Join(",", bad));
        }
        catch (Exception ex)
        {
            _nSwitchFail++; f.Fail++; f.FailName = p.Name;
            Log.Error($"Switch {f.Noun} to '{p.Name}' failed", ex);
            ScheduleRetry(f.Fail, $"{f.Noun} switch to '{p.Name}'");
            return null;
        }

        f.Fail = 0; f.NSwitch++; f.Limiter.Record(now);
        Log.Info($"Switched {f.Noun} {string.Join("+", needed)} default to '{p.Name}' (trigger {t})");
        string reason =
            p.PrevName == null ? "Applied your priority list" :
            !p.PrevActive ? $"{p.PrevName} is no longer available" :
            (t & Trigger.DefaultChange) != 0 ? "Restored after another app changed the default" :
            (t & Trigger.Startup) != 0 ? "Applied at startup" : "A higher-priority device is available";
        return new SwitchInfo(p.Name, reason);
    }

    // ------------------------- volume lock (worker only) -------------------------

    // Every device has its own lock (DeviceRecord.VolumeLock) and level (DeviceRecord.Volume).

    int? SavedLevel(string id, bool cap)
    {
        lock (_cfg) { var rec = (cap ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id); return rec?.Volume; }
    }

    /// <summary>The level to enforce for this endpoint, or null when it isn't locked right now.</summary>
    int? TargetFor(string id, bool cap)
    {
        if (_unlocked) return null;
        lock (_cfg)
        {
            var rec = (cap ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id);
            return rec is { VolumeLock: true, Volume: not null } ? Math.Clamp(rec.Volume.Value, 0, 100) : null;
        }
    }

    /// <summary>Watched endpoints: the two defaults (for the live indicator) plus every connected device whose lock is on.</summary>
    void SyncVolumeWatches()
    {
        HashSet<string> lockedR, lockedC;
        lock (_cfg)
        {
            var cfg = _store.Config;
            lockedR = cfg.Devices.Where(r => r.VolumeLock).Select(r => r.Id).ToHashSet();
            lockedC = cfg.Capture.Where(r => r.VolumeLock).Select(r => r.Id).ToHashSet();
        }
        var wanted = new List<(string, bool)>();
        if (_out.DefaultId != null) wanted.Add((_out.DefaultId, false));
        if (_in.DefaultId != null) wanted.Add((_in.DefaultId, true));
        wanted.AddRange(_out.Snaps.Where(d => d.State == CoreAudio.Active && lockedR.Contains(d.Id)).Select(d => (d.Id, false)));
        wanted.AddRange(_in.Snaps.Where(d => d.State == CoreAudio.Active && lockedC.Contains(d.Id)).Select(d => (d.Id, true)));
        _guard.Sync(wanted);
        FillMissingLevels();
    }

    /// <summary>A device that was locked without a saved level is locked at its current volume (read once, then saved).</summary>
    void FillMissingLevels()
    {
        List<(string id, bool cap)> need;
        lock (_cfg)
        {
            var cfg = _store.Config;
            need = cfg.Devices.Where(r => r.VolumeLock && r.Volume == null).Select(r => (r.Id, false))
                      .Concat(cfg.Capture.Where(r => r.VolumeLock && r.Volume == null).Select(r => (r.Id, true))).ToList();
        }
        if (need.Count == 0) return;
        var read = need.Select(n => (n.id, n.cap, pct: _guard.GetPercent(n.id, n.cap))).Where(x => x.pct != null).ToList();   // COM reads outside the lock
        if (read.Count == 0) return;
        lock (_cfg)
        {
            foreach (var (id, cap, pct) in read)
            {
                var rec = (cap ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id);
                if (rec != null && rec.Volume == null) rec.Volume = pct;
            }
            _store.ScheduleSave();
        }
    }

    void SyncVolume()
    {
        SyncVolumeWatches();
        bool restore; lock (_cfg) restore = _store.Config.Settings.RestoreVolumeOnSwitch;
        if (restore)   // apply the saved level once when the default device changes
        {
            if (_out.DefaultId != null && _lastDefOut != null && _out.DefaultId != _lastDefOut) { if (SavedLevel(_out.DefaultId, false) is int lvl) _guard.SetOnce(_out.DefaultId, false, lvl); }
            if (_in.DefaultId != null && _lastDefIn != null && _in.DefaultId != _lastDefIn) { if (SavedLevel(_in.DefaultId, true) is int lvl) _guard.SetOnce(_in.DefaultId, true, lvl); }
        }
        _lastDefOut = _out.DefaultId; _lastDefIn = _in.DefaultId;
        int again = _guard.Check();
        if (again > 0) Post(Trigger.Volume, again);
    }

    void VolumeWork()
    {
        if (_volResync) { _volResync = false; SyncVolumeWatches(); }
        int again = _guard.Check();
        if (again > 0) Post(Trigger.Volume, again);      // bounded read-back retries; 0 means converged
        Publish(Trigger.Volume, null, false);
    }

    public void VolumeEdited() { _store.ScheduleSave(); _volResync = true; Post(Trigger.Volume, 0); }

    public void SetVolumeLock(string id, bool capture, bool locked)
    {
        lock (_cfg)
        {
            var rec = (capture ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id);
            if (rec == null) return;
            rec.VolumeLock = locked; _store.ScheduleSave();
        }
        _volResync = true; Post(Trigger.Volume, 0);
    }

    public void SetVolumeLevel(string id, bool capture, int level)
    {
        lock (_cfg)
        {
            var rec = (capture ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id);
            if (rec == null) return;
            rec.Volume = Math.Clamp(level, 0, 100); _store.ScheduleSave();
        }
        Post(Trigger.Volume, 0);                     // enforced immediately if the lock is on
    }

    /// <summary>Suspends all volume locks for 10 minutes (not persisted), then re-locks by itself.</summary>
    public void SetUnlocked(bool unlocked)
    {
        _unlocked = unlocked;
        try { _relock.Change(unlocked ? 10 * 60 * 1000 : Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        Post(Trigger.User | Trigger.Volume, 0);
    }

    // ------------------------- state publishing -------------------------

    void Publish(Trigger t, SwitchInfo? sw, bool force)
    {
        EngineState st;
        int pv = _guard.GetPercent(_out.DefaultId, false) ?? -1, mv = _guard.GetPercent(_in.DefaultId, true) ?? -1;   // COM reads before the config lock
        lock (_cfg) st = BuildState(_store.Config, pv, mv);
        var sig = Signature(st); var dsig = DeviceSig(st);
        if (dsig != _lastDevSig) { _lastDevSig = dsig; LogState(t, st); }
        bool raise = force || sw != null || sig != _lastSig;
        _lastSig = sig; _last = st;
        if (raise) Changed?.Invoke(st, sw);
    }

    string Situation(FlowCtx f, bool auto, bool global)
    {
        var now = DateTime.UtcNow;
        if (global && now < _breakerUntil) return "Too many audio events arrived at once, so automatic processing is paused for 30 s.";
        if (global && _reconFail > 0) return $"Windows audio isn't responding. Retrying (attempt {_reconFail}).";
        if (f.Fail > 0) return $"Could not switch to {f.FailName}. Retrying (attempt {f.Fail}).";
        if (!auto) return f.Capture ? "Automatic microphone switching is off." : "Automatic switching is off. Windows (or you) decide the output.";
        if (now < _notBefore) return $"Startup delay active ({Settings.StartupDelaySeconds} s). Monitoring is already running; switching starts when it ends.";
        while (f.Trips.Count > 0 && (now - f.Trips.Peek()).TotalMinutes > 5) f.Trips.Dequeue();
        f.RecentTrips = f.Trips.Count;
        if (f.Trips.Count >= 2) return $"Another app keeps changing your default {f.Noun} ({f.Trips.Count} times in the last 5 minutes), so SonicSwitch pauses briefly each time. Check audio-control software such as Realtek, Voicemeeter or a headset app.";
        if (now < f.PausedUntil) return $"Another app keeps changing the default {f.Noun}, so switching is paused briefly.";
        if (f.TargetId == null) return f.Capture ? "None of your microphones in the list is available right now. Keeping the current one." : "None of your devices in the list is available right now. Keeping the current output.";
        return global && _guard.FightMode ? "Another app is changing a volume very often. The lock is still enforced." : "";
    }

    EngineState BuildState(AppConfig cfg, int playVol, int micVol)
    {
        DeviceView View(DeviceRecord r, FlowCtx f) =>
            new(r.Id, r.Name, r.CustomName, r.Enabled, r.IsVirtual, r.Kind, r.Maker, f.States.TryGetValue(r.Id, out var v) ? v : 0u,
                r.Id == f.DefaultId, r.Id == f.TargetId, r.Volume, r.VolumeLock, r.Pinned);
        return new EngineState(cfg.Devices.Select(r => View(r, _out)).ToList(), cfg.Capture.Select(r => View(r, _in)).ToList(),
            _out.DefaultId, _out.TargetId, Situation(_out, cfg.Settings.AutoSwitch, true), cfg.Settings.AutoSwitch,
            playVol, micVol, _unlocked, Situation(_in, cfg.Settings.AutoSwitchMic, false));
    }

    static string Signature(EngineState s) =>
        string.Join(";", s.Devices.Concat(s.Capture).Select(d => $"{d.Id}|{d.State}|{d.Enabled}|{d.CustomName}|{d.WindowsName}|{d.IsDefault}|{d.IsTarget}|{d.Volume}|{d.VolumeLock}|{d.Pinned}"))
        + "#" + s.AutoSwitch + s.Situation + s.MicSituation + s.PlayVol + "," + s.MicVol + s.Unlocked;

    static string DeviceSig(EngineState s) =>
        string.Join(";", s.Devices.Concat(s.Capture).Select(d => $"{d.Id}|{d.State}|{d.IsDefault}|{d.IsTarget}")) + s.Situation + s.MicSituation;

    static void LogState(Trigger t, EngineState s)
    {
        string St(DeviceView d) => $"{d.DisplayName}[{(d.Active ? "on" : d.State == CoreAudio.Disabled ? "disabled" : "off")}{(d.IsVirtual ? ",virtual" : "")}{(d.IsDefault ? ",DEFAULT" : "")}{(d.IsTarget ? ",target" : "")}]";
        Log.Info($"Devices changed (trigger {t}): playback = {string.Join(", ", s.Devices.Select(St))}; recording = {string.Join(", ", s.Capture.Select(St))}");
    }

    // ------------------------- diagnostics -------------------------

    public string DiagnosticsText()
    {
        using var p = Process.GetCurrentProcess();
        return $"Reconciles {_nRecon}, output switches {_out.NSwitch}, microphone switches {_in.NSwitch}, failed switches {_nSwitchFail}, enumeration failures {_nReconFail}, circuit-breaker trips {_nBreaker}, " +
               $"notification registrations created {_regCount} (1 live), watched volume endpoints {_guard.Count}, process threads {p.Threads.Count}, handles {p.HandleCount}";
    }

    static string StateName(uint s) => s switch { CoreAudio.Active => "connected", CoreAudio.Disabled => "disabled", CoreAudio.Unplugged => "unplugged", CoreAudio.NotPresent => "not present", _ => "unknown" };

    /// <summary>Plain-text report: detected devices, state, defaults, counters and recent warnings/errors.</summary>
    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{Branding.AppName} {Branding.Version} diagnostics, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(DiagnosticsText()); sb.AppendLine();
        var st = _last;
        if (st == null) sb.AppendLine("No state yet.");
        else
        {
            void Section(string title, IReadOnlyList<DeviceView> l)
            {
                sb.AppendLine(title);
                foreach (var d in l) sb.AppendLine($"  [{StateName(d.State),-11}] {d.DisplayName}  ({d.Kind}{(d.IsVirtual ? ", virtual" : "")}){(d.IsDefault ? "  <- DEFAULT" : "")}{(d.IsTarget ? "  <- top choice" : "")}{(d.Enabled ? "" : "  (excluded from auto)")}");
                sb.AppendLine();
            }
            Section("Playback devices (priority order)", st.Devices);
            Section("Recording devices (priority order)", st.Capture);
            sb.AppendLine($"Output situation: {(st.Situation.Length == 0 ? "OK" : st.Situation)}");
            sb.AppendLine($"Microphone situation: {(st.MicSituation.Length == 0 ? "OK" : st.MicSituation)}");
        }
        sb.AppendLine("\nRecent warnings and errors:");
        var recent = Log.Recent;
        if (recent.Length == 0) sb.AppendLine("  (none)"); else foreach (var r in recent) sb.AppendLine("  " + r);
        return sb.ToString();
    }

    // ------------------------- microphone test -------------------------

    public void StartMicTest() => Command(() =>
    {
        StopMicTestCore();
        var id = _in.DefaultId;
        if (id == null) { MicLevel?.Invoke(-2); return; }
        _meter = MicLevelMeter.Start(id);
        if (_meter == null) { MicLevel?.Invoke(-3); return; }
        _testEnds = Environment.TickCount64 + 30000;          // auto-stops after 30 s
        _testTimer = new Timer(_ => { if (Interlocked.Exchange(ref _levelPending, 1) == 0) Command(ReadLevel); }, null, 60, 60);   // runs only during a test
    });

    public void StopMicTest() => Command(() => { StopMicTestCore(); MicLevel?.Invoke(-1); });

    void ReadLevel()
    {
        Interlocked.Exchange(ref _levelPending, 0);
        var m = _meter; if (m == null) return;
        if (Environment.TickCount64 > _testEnds) { StopMicTestCore(); MicLevel?.Invoke(-1); return; }
        MicLevel?.Invoke(m.Peak());
    }

    void StopMicTestCore()
    {
        try { _testTimer?.Dispose(); } catch { }
        _testTimer = null;
        _meter?.Dispose(); _meter = null;
    }

    // ------------------------- UI-facing actions (never block, never touch COM) -------------------------

    public void Refresh() { _refreshProps = true; Post(Trigger.User, 0); }

    public void MoveDevice(int from, int to, bool capture = false)
    {
        lock (_cfg)
        {
            var l = capture ? _store.Config.Capture : _store.Config.Devices;
            if (from < 0 || from >= l.Count || to < 0 || to >= l.Count || from == to) return;
            var item = l[from]; l.RemoveAt(from); l.Insert(to, item);
            _store.ScheduleSave(50);                              // your priority order is written to disk right away
        }
        Post(Trigger.User, 0);
    }

    public void SetEnabled(string id, bool enabled, bool capture = false)
    {
        lock (_cfg) { var r = (capture ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id); if (r == null) return; r.Enabled = enabled; _store.ScheduleSave(); }
        Post(Trigger.User, 0);
    }

    /// <summary>Only changes our own display name (config); the Windows device name is never touched.</summary>
    public void Rename(string id, string? name, bool capture)
    {
        lock (_cfg)
        {
            var r = (capture ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id); if (r == null) return;
            if (r.IsVirtual || r.Kind == "Audio") { if (r.IsVirtual) r.CustomName = null; Log.Info("Rename ignored: virtual or unclassified devices cannot be renamed"); return; }
            r.CustomName = string.IsNullOrWhiteSpace(name) || name.Trim() == r.Name ? null : name.Trim();
            _store.ScheduleSave();
        }
        Post(Trigger.User, 0);
    }

    public void SetAuto(bool on)
    {
        lock (_cfg) { Settings.AutoSwitch = on; _store.ScheduleSave(); }
        Post(Trigger.User, 0);
    }

    public void SetAutoMic(bool on)
    {
        lock (_cfg) { Settings.AutoSwitchMic = on; _store.ScheduleSave(); }
        Post(Trigger.User, 0);
    }

    public void SettingsEdited()
    {
        _store.ScheduleSave();
        Command(() => StartupRegistration.Apply(Settings.StartWithWindows));
        _volResync = true;
        Post(Trigger.User, 0);
        ConfigApplied?.Invoke();
    }

    public void SaveOnly() => _store.ScheduleSave();

    public void ResetSettings()
    {
        _store.Backup("before-reset");
        lock (_cfg) { _store.Config.Settings = new Settings(); }
        SettingsEdited();
    }

    /// <summary>Replace the whole configuration (import). The previous one is backed up first.</summary>
    public void ReplaceConfig(AppConfig cfg)
    {
        _store.Backup("before-import");
        lock (_cfg) { _store.Config = cfg; _store.ScheduleSave(); }
        SettingsEdited();
    }

    /// <summary>Writes the current configuration (devices, priorities, names, volumes, settings, profiles) to a file.</summary>
    public string? ExportConfig(string path)
    {
        try { _store.SaveNow(); System.IO.File.Copy(ConfigStore.FilePath, path, true); return null; }
        catch (Exception ex) { Log.Warn("Export failed: " + ex.Message); return ex.Message; }
    }

    /// <summary>Validates and imports a configuration file. Returns an error message, or null on success (current config is backed up first).</summary>
    public string? ImportConfig(string path)
    {
        try
        {
            var cfg = ConfigStore.TryParse(System.IO.File.ReadAllText(path));
            if (cfg == null || cfg.Settings == null || cfg.Devices == null || cfg.Capture == null) return "This file is not a valid SonicSwitch settings file.";
            ReplaceConfig(cfg);
            return null;
        }
        catch (Exception ex) { Log.Warn("Import failed: " + ex.Message); return ex.Message; }
    }

    /// <summary>Removes every disconnected device from the lists (pinned devices are kept) and remembers the choice.</summary>
    public void ForgetDisconnected() => Command(() =>
    {
        _store.Backup("before-forget");
        lock (_cfg)
        {
            var cfg = _store.Config; cfg.Ignored ??= new List<string>();
            foreach (var (list, states) in new[] { (cfg.Devices, _out.States), (cfg.Capture, _in.States) })
            {
                var gone = list.Where(d => !d.Pinned && (!states.TryGetValue(d.Id, out var st) || st != CoreAudio.Active)).Select(d => d.Id).ToList();
                list.RemoveAll(d => gone.Contains(d.Id));
                foreach (var id in gone) if (!cfg.Ignored.Contains(id)) cfg.Ignored.Add(id);
            }
            _store.ScheduleSave();
        }
        Post(Trigger.User, 0);
    });

    /// <summary>Pins a device so it stays in its slot (dimmed) while disconnected, or unpins it.</summary>
    public void SetPinned(string id, bool capture, bool pinned)
    {
        lock (_cfg)
        {
            var r = (capture ? _store.Config.Capture : _store.Config.Devices).Find(d => d.Id == id); if (r == null) return;
            r.Pinned = pinned; r.AutoPinned = true;               // a manual choice also stops automatic pinning for this device
            _store.ScheduleSave();
        }
        Post(Trigger.User, 0);
    }

    /// <summary>Removes one disconnected device from the priority list. A connected device is never removed.</summary>
    public void RemoveDevice(string id, bool capture) => Command(() =>
    {
        lock (_cfg)
        {
            var cfg = _store.Config; cfg.Ignored ??= new List<string>();
            var states = (capture ? _in : _out).States;
            if (states.TryGetValue(id, out var st) && (st == CoreAudio.Active || st == CoreAudio.Disabled)) return;
            (capture ? cfg.Capture : cfg.Devices).RemoveAll(d => d.Id == id);
            if (!cfg.Ignored.Contains(id)) cfg.Ignored.Add(id);
            _store.ScheduleSave();
        }
        Post(Trigger.User, 0);
    });

    // ------------------------- safety switch -------------------------

    bool? _prevAuto, _prevAutoMic;

    /// <summary>One-tap safety switch: turns off automatic output and microphone switching and suspends volume locks (they resume after 10 minutes).</summary>
    public void PauseAutomation(bool pause)
    {
        lock (_cfg)
        {
            var s = Settings;
            if (pause)
            {
                if (s.AutoSwitch || s.AutoSwitchMic) { _prevAuto = s.AutoSwitch; _prevAutoMic = s.AutoSwitchMic; }
                s.AutoSwitch = false; s.AutoSwitchMic = false;
            }
            else { s.AutoSwitch = _prevAuto ?? true; s.AutoSwitchMic = _prevAutoMic ?? true; _prevAuto = null; _prevAutoMic = null; }
            _store.ScheduleSave();
        }
        SetUnlocked(pause);
        Post(Trigger.User, 0);
    }

    // ------------------------- health check -------------------------

    /// <summary>Supplied by the app: the hotkey registration status text.</summary>
    public Func<string>? HotkeyStatus;

    /// <summary>Quick read-only checklist of things that commonly break audio switching. Safe to call from the UI thread (no audio calls).</summary>
    public string HealthCheck()
    {
        var sb = new StringBuilder();
        void Line(string level, string text) => sb.AppendLine($"[{level}] {text}");
        sb.AppendLine($"Health check, {DateTime.Now:yyyy-MM-dd HH:mm:ss}"); sb.AppendLine();

        var svc = HealthChecks.ServiceRunning("Audiosrv");
        if (svc == true) Line("OK", "The Windows Audio service is running.");
        else if (svc == false) Line("PROBLEM", "The Windows Audio service is not running. Start \"Windows Audio\" in Services (services.msc) or restart the PC.");
        else Line("WARNING", "Could not read the state of the Windows Audio service.");

        if (_hung) Line("PROBLEM", "An audio operation is stuck. Windows audio may not be responding.");
        else if (_reconFail > 0) Line("WARNING", $"The last device scan failed (attempt {_reconFail}); SonicSwitch is retrying.");
        else Line("OK", "SonicSwitch is monitoring devices normally.");

        var st = _last;
        if (st == null) Line("WARNING", "No device information yet. Use the refresh button on the Devices tab.");
        else
        {
            Line(st.DefaultId != null ? "OK" : "WARNING", st.DefaultId != null ? "A default playback device is set." : "No default playback device. Connect or enable one in Windows Sound settings.");
            Line(st.Capture.Any(d => d.IsDefault) ? "OK" : "WARNING", st.Capture.Any(d => d.IsDefault) ? "A default microphone is set." : "No default microphone.");
            int on = st.Devices.Count(d => d.Active);
            Line(on > 0 ? "OK" : "WARNING", $"{on} playback device(s) connected.");
        }
        if (!Settings.AutoSwitch) Line("INFO", "Automatic output switching is off.");
        if (!Settings.AutoSwitchMic) Line("INFO", "Automatic microphone switching is off.");
        if (_out.RecentTrips >= 2 || _in.RecentTrips >= 2)
            Line("WARNING", "Another app keeps changing your default device (Realtek, Voicemeeter or a headset app are common causes).");

        var mic = HealthChecks.MicrophoneAccess();
        if (mic != null) Line("PROBLEM", mic); else Line("OK", "Windows allows desktop apps to use the microphone.");

        if (Settings.HotkeysEnabled)
        {
            var hs = HotkeyStatus?.Invoke() ?? "";
            Line(hs.StartsWith("Not registered", StringComparison.Ordinal) ? "WARNING" : "OK", hs.Length == 0 ? "Global shortcuts are on." : hs);
        }
        else Line("INFO", "Global shortcuts are turned off.");

        if (Settings.StartWithWindows)
        {
            var sp = HealthChecks.StartupProblem();
            if (sp != null) Line("WARNING", sp); else Line("OK", "The \"Start with Windows\" entry is valid.");
        }

        var disk = HealthChecks.ConfigFolderProblem();
        if (disk != null) Line("PROBLEM", disk); else Line("OK", "The settings folder is writable.");
        double mb = Log.TotalBytes() / 1048576.0;
        Line(mb > Settings.LogMaxMB * 1.5 ? "WARNING" : "OK", $"Logs use {mb:0.0} MB (limit {Settings.LogMaxMB} MB).");
        return sb.ToString();
    }

    // ------------------------- profiles -------------------------

    public List<string> ProfileNames() { lock (_cfg) return _store.Config.Profiles.Select(p => p.Name).ToList(); }

    static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public void SaveProfile(string name)
    {
        name = name.Trim(); if (name.Length == 0) return;
        lock (_cfg)
        {
            var cfg = _store.Config;
            var p = cfg.Profiles.Find(x => SameName(x.Name, name));
            if (p == null) { p = new Profile { Name = name }; cfg.Profiles.Add(p); }
            p.OutputOrder = cfg.Devices.Select(d => d.Id).ToList();
            p.InputOrder = cfg.Capture.Select(d => d.Id).ToList();
            p.DisabledOutputs = cfg.Devices.Where(d => !d.Enabled).Select(d => d.Id).ToList();
            p.DisabledInputs = cfg.Capture.Where(d => !d.Enabled).Select(d => d.Id).ToList();
            _store.ScheduleSave();
        }
    }

    static void Reorder(List<DeviceRecord> list, List<string> order, List<string> disabled)
    {
        var map = list.ToDictionary(d => d.Id);
        var result = new List<DeviceRecord>(list.Count);
        foreach (var id in order) if (map.Remove(id, out var d)) { d.Enabled = !disabled.Contains(id); result.Add(d); }
        result.AddRange(list.Where(d => map.ContainsKey(d.Id)));      // devices the profile doesn't know keep their relative order, after it
        list.Clear(); list.AddRange(result);
    }

    public bool ApplyProfile(string name)
    {
        lock (_cfg)
        {
            var cfg = _store.Config; var p = cfg.Profiles.Find(x => SameName(x.Name, name));
            if (p == null) return false;
            Reorder(cfg.Devices, p.OutputOrder, p.DisabledOutputs);
            Reorder(cfg.Capture, p.InputOrder, p.DisabledInputs);
            _store.ScheduleSave();
        }
        Log.Info("Applied profile '" + name + "'");
        Post(Trigger.User, 0);
        return true;
    }

    public bool RenameProfile(string oldName, string newName)
    {
        newName = newName.Trim(); if (newName.Length == 0) return false;
        lock (_cfg)
        {
            var cfg = _store.Config; var p = cfg.Profiles.Find(x => SameName(x.Name, oldName));
            if (p == null || cfg.Profiles.Any(x => x != p && SameName(x.Name, newName))) return false;
            p.Name = newName; _store.ScheduleSave(); return true;
        }
    }

    public bool DeleteProfile(string name)
    {
        lock (_cfg) { var n = _store.Config.Profiles.RemoveAll(x => SameName(x.Name, name)); if (n > 0) _store.ScheduleSave(); return n > 0; }
    }

    // ------------------------- COM callback sink (posts only) -------------------------

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class NotificationClient : IMMNotificationClient
    {
        readonly AudioEngine _e;
        public NotificationClient(AudioEngine e) => _e = e;
        public void OnDeviceStateChanged(string deviceId, uint newState) => _e.Post(Trigger.DeviceSet);
        public void OnDeviceAdded(string deviceId) => _e.Post(Trigger.DeviceSet);
        public void OnDeviceRemoved(string deviceId) => _e.Post(Trigger.DeviceSet);
        public void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string defaultDeviceId)
        {
            if (_e._echo.IsEcho(flow == EDataFlow.Capture, defaultDeviceId, Environment.TickCount64)) return;   // our own change coming back
            _e.Post(flow == EDataFlow.Render ? Trigger.DefaultChange : Trigger.Capture);
        }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    }
}
