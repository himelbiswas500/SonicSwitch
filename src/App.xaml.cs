using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SonicSwitch.Core;
using SonicSwitch.UI;

namespace SonicSwitch;

public partial class App : Application, ITrayHost
{
    // Explicit taskbar identity: groups the window, tray and pinned shortcut under one app and makes Windows use this app's own icon.
    const string AppUserModelId = "SonicSwitch";   // Windows shows this as the app name in notifications
    [DllImport("shell32.dll")] static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    internal HotkeyManager? Hotkeys { get; private set; }
    internal static new App Current => (App)Application.Current;
    Mutex? _mutex;
    EventWaitHandle? _showEvent;
    RegisteredWaitHandle? _wait;
    ConfigStore? _store;
    AudioEngine? _engine;
    TrayIcon? _tray;
    MainWindow? _win;
    MainViewModel? _vm;
    bool _exiting;
    readonly object _uiLock = new(); EngineState? _latest; SwitchInfo? _latestSw; bool _uiPending;

    void DrainUi()
    {
        EngineState? st; SwitchInfo? sw;
        lock (_uiLock) { st = _latest; sw = _latestSw; _latestSw = null; _uiPending = false; }
        if (st != null && !_exiting) OnEngineChanged(st, sw);
    }
    string _lastToast = ""; DateTime _lastToastAt = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch { /* taskbar grouping only; never fatal */ }
        Log.Info($"Starting SonicSwitch {Branding.Version}, pid {Environment.ProcessId}, args [{string.Join(' ', e.Args)}], culture {System.Globalization.CultureInfo.CurrentCulture.Name}, {Environment.OSVersion}");
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Error("Unhandled exception", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => Log.Error("Unobserved task exception", a.Exception);

        if (e.Args.Contains("--selftest")) { SelfTest(); Shutdown(); return; }
        if (e.Args.Contains("--dump"))      // read-only: every endpoint property + MMDevices registry values, for investigating visibility flags
        {
            var path = Path.Combine(ConfigStore.Dir, "endpoint-dump.txt");
            try { Directory.CreateDirectory(ConfigStore.Dir); File.WriteAllText(path, CoreAudio.DumpEndpoints()); Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("Dump failed", ex); }
            Shutdown(); return;
        }

        _mutex = new Mutex(true, @"Local\SonicSwitch.Instance", out bool first);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SonicSwitch.Show");
        if (!first) { _showEvent.Set(); Shutdown(); return; }          // wake the running instance, then quit
        _wait = ThreadPool.RegisterWaitForSingleObject(_showEvent,      // OS-signalled, no polling
            (_, _) => Dispatcher.BeginInvoke(new Action(ShowMainWindow)), null, Timeout.Infinite, false);

        _store = new ConfigStore();
        Log.Info($"Config loaded: {_store.Config.Devices.Count} remembered playback, {_store.Config.Capture.Count} capture devices");
        var s = _store.Config.Settings;
        s.AutoSwitch = true; s.AutoSwitchMic = true;       // automatic switching always starts on
        if (s.StartWithWindows) StartupRegistration.Apply(true);        // keeps the path right if the exe moved

        _engine = new AudioEngine(_store);
        Log.Provider = () => _engine?.Settings;
        _engine.HotkeyStatus = () => Hotkeys?.Status ?? "";
        Log.SweepNow();                                   // apply the retention limits right at startup (also clears old oversized logs)
        _engine.Changed += (st, sw) =>
        {
            if (_exiting) return;
            lock (_uiLock)                                   // coalesce: at most one UI update queued, always the newest state
            {
                _latest = st; if (sw != null) _latestSw = sw;
                if (_uiPending) return;
                _uiPending = true;
            }
            try { Dispatcher.BeginInvoke(new Action(DrainUi), DispatcherPriority.Background); } catch { }
        };

        _tray = new TrayIcon(this);
        Hotkeys = new HotkeyManager();
        ReloadHotkeys();
        _engine.ConfigApplied += () => { try { Dispatcher.BeginInvoke(new Action(ReloadHotkeys)); } catch { } };

        _engine.Start();
        Log.Info("Engine started; monitoring audio notifications");

        bool hidden = e.Args.Contains("--tray") && s.StartMinimized;
        if (!hidden) ShowMainWindow();
    }

    // --------- hotkeys ---------
    void ReloadHotkeys()
    {
        if (_engine == null || Hotkeys == null) return;
        Hotkeys.Reload(_engine.Settings, () => _engine.SetAuto(!_engine.Settings.AutoSwitch));
    }

    // --------- ITrayHost ---------
    void ITrayHost.Open() => ShowMainWindow();
    void ITrayHost.Exit() => ExitApp();
    void ITrayHost.SetAuto(bool on) => _engine?.SetAuto(on);
    void ITrayHost.SetAutoMic(bool on) => _engine?.SetAutoMic(on);
    void ITrayHost.PauseAutomation(bool pause) => _engine?.PauseAutomation(pause);
    (string output, string input, bool auto, bool autoMic) ITrayHost.State() =>
        (_engine?.Last?.Devices.FirstOrDefault(d => d.IsDefault)?.DisplayName ?? "No output device",
         _engine?.Last?.Capture.FirstOrDefault(d => d.IsDefault)?.DisplayName ?? "No microphone",
         _engine?.Settings.AutoSwitch ?? false, _engine?.Settings.AutoSwitchMic ?? false);
    List<string> ITrayHost.Profiles() => _engine?.ProfileNames() ?? new();
    void ITrayHost.ApplyProfile(string name) => _engine?.ApplyProfile(name);

    void ShowMainWindow()
    {
        if (_exiting || _engine == null) return;
        if (_win != null)
        {
            if (_win.WindowState == WindowState.Minimized) _win.WindowState = WindowState.Normal;
            _win.Show(); _win.Activate(); return;
        }
        _vm = new MainViewModel(_engine);
        if (_engine.Last != null) _vm.Apply(_engine.Last); else _engine.Refresh();
        try
        {
            _win = new MainWindow(_vm, _engine);
            _win.Closed += (_, _) =>
            {
                _win = null; _vm = null;                                // closing really destroys the UI
                if (_exiting) return;
                if (!_engine.Settings.CloseToTray) ExitApp();
            };
            _win.Show(); _win.Activate();
        }
        catch (Exception ex)
        {
            Log.Error("Could not open the main window", ex);
            try { _win?.Close(); } catch { }
            _win = null; _vm = null;
            try { Dialogs.Info(null, "SonicSwitch", "The window could not be opened. Details were written to the log:\n" + Log.LogFile); } catch { }
        }
    }

    void OnEngineChanged(EngineState st, SwitchInfo? sw)
    {
        _vm?.Apply(st);
        var def = st.Devices.FirstOrDefault(d => d.IsDefault);
        _tray?.Update(def?.DisplayName ?? "No output device", st.AutoSwitch);

        var s = _engine!.Settings;
        if (sw == null || !s.Notifications) return;
        if (s.NotifyOnlyWhenWindowHidden && _win is { IsActive: true }) return;
        var key = sw.DeviceName;
        if (key == _lastToast && (DateTime.UtcNow - _lastToastAt).TotalSeconds < 8) return;   // no spam
        _lastToast = key; _lastToastAt = DateTime.UtcNow;
        _tray?.Notify("Switched to " + sw.DeviceName, sw.Reason);
    }

    void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Log.Info("Exiting");
        _wait?.Unregister(null);
        Hotkeys?.Dispose();
        _tray?.Dispose();
        _engine?.Dispose();
        _store?.Dispose();
        _win?.Close();
        Shutdown();
    }

    // Exceptions are logged (never silently swallowed). A burst means a UI loop, so we stop instead of burning CPU.
    int _exCount; DateTime _exWindow = DateTime.MinValue;
    void OnUiException(object s, DispatcherUnhandledExceptionEventArgs a)
    {
        Log.Error("UI exception", a.Exception);
        a.Handled = true;
        var now = DateTime.UtcNow;
        if ((now - _exWindow).TotalSeconds > 10) { _exWindow = now; _exCount = 0; }
        _exCount++;
        if (_exCount == 1) { try { Dialogs.Info(null, "SonicSwitch", "Something went wrong:\n" + a.Exception.Message + "\n\nDetails: " + Log.LogFile); } catch { } }
        else if (_exCount >= 5)
        {
            Log.Error("Repeated UI exceptions; exiting to avoid a runaway loop");
            ExitApp();
        }
    }

    /// <summary>--selftest: lists every playback and capture endpoint (all states) without starting the app or UI.</summary>
    static void SelfTest()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"SonicSwitch self-test {DateTime.Now:s}");
        int virtualCount = 0;
        foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
        {
            List<DeviceSnapshot> list;
            try { list = CoreAudio.Enumerate(flow); }
            catch (Exception ex) { sb.AppendLine($"\n{flow}: ENUMERATION FAILED: {ex}"); Log.Error("Self-test enumeration failed", ex); continue; }
            sb.AppendLine($"\n== {flow} endpoints: {list.Count} (states: 1=active 2=disabled 4=not present 8=unplugged) ==");
            foreach (var d in list)
            {
                sb.AppendLine($"[{d.State}] {d.Kind}{(d.IsVirtual ? " (virtual)" : "")} | {d.Name} | {d.Maker}\n      {d.Id}");
                if (flow == EDataFlow.Render && d.IsVirtual) virtualCount++;
            }
            foreach (var r in new[] { ERole.Console, ERole.Multimedia, ERole.Communications })
                sb.AppendLine($"default {flow}/{r}: {CoreAudio.GetDefaultId(r, flow) ?? "(none)"}");
        }
        sb.AppendLine($"\nVirtual playback endpoints found: {virtualCount}");
        var path = Path.Combine(ConfigStore.Dir, "selftest.txt");
        try { Directory.CreateDirectory(ConfigStore.Dir); File.WriteAllText(path, sb.ToString()); Log.Info($"Self-test written: {virtualCount} virtual playback endpoints"); } catch { }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { MessageBox.Show(sb.ToString(), "SonicSwitch self-test"); }
    }
}
