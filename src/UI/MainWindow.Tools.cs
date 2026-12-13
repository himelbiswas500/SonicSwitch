using System;
using System.IO;
using System.Linq;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SonicSwitch.Core;

namespace SonicSwitch.UI;

/// <summary>The Tools tab: profiles, device tests, safety switch, device maintenance, configuration management and diagnostics.</summary>
internal partial class MainWindow
{
    ComboBox _profileBox = null!;
    TextBlock _hotkeyStatus = null!, _micStatus = null!, _configStatus = null!, _toneStatus = null!;
    Border _levelTrack = null!, _levelFill = null!;
    Button _micBtn = null!;
    TextBox _diagBox = null!;
    bool _micRunning; DateTime _micStart;
    SoundPlayer? _tonePlayer;

    // ----------- layout system for this page -----------
    // Every section is one card: title, one short description, then content. Action buttons always sit in a wrapping bar with
    // the same size and spacing, so nothing can run past the card edge at any window width or display scaling.

    const double BtnMin = 120;

    Border Card(UIElement child) => new() { Style = (Style)FindResource("SettingRow"), Child = child, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(18, 14, 18, 8) };

    TextBlock Desc(string text, double top = 0) =>
        new() { Text = text, Style = (Style)FindResource("SectionDesc"), Margin = new Thickness(0, top, 0, 0) };

    WrapPanel Bar() => new() { Margin = new Thickness(0, 14, 0, 0) };

    Button Btn(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, Style = (Style)FindResource(primary ? "Primary" : "Ghost"), Margin = new Thickness(0, 0, 10, 10), MinWidth = BtnMin, Padding = new Thickness(14, 6, 14, 6) };
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>One section card: title, short description, then the content elements.</summary>
    Border Section(string title, string desc, params UIElement[] content)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("SectionTitle") });
        sp.Children.Add(Desc(desc, 4));
        foreach (var c in content) sp.Children.Add(c);
        return Card(sp);
    }

    Grid ToggleLine(string title, string desc, string prop)
    {
        var g = new Grid { Margin = new Thickness(0, 14, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        text.Children.Add(Desc(desc, 2));
        var sw = new System.Windows.Controls.Primitives.ToggleButton { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center };
        sw.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("Settings." + prop) { Mode = System.Windows.Data.BindingMode.TwoWay });
        sw.Click += (_, _) => _engine.SettingsEdited();
        Grid.SetColumn(sw, 1);
        g.Children.Add(text); g.Children.Add(sw);
        return g;
    }

    void BuildTools()
    {
        _engine.MicLevel += OnMicLevel;
        Closed += (_, _) => { StopListen(); _engine.MicLevel -= OnMicLevel; if (_micRunning) _engine.StopMicTest(); _tonePlayer?.Dispose(); };

        // ===== Profiles =====
        _profileBox = new ComboBox { Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 420 };
        var pLabel = new TextBlock { Text = "Profile", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 0) };
        var pb = Bar();
        pb.Children.Add(Btn("Apply", ApplySelectedProfile, primary: true));
        pb.Children.Add(Btn("Save current as\u2026", SaveProfileAs));
        pb.Children.Add(Btn("Rename\u2026", RenameProfile));
        pb.Children.Add(Btn("Delete", DeleteProfile));
        _host.Children.Add(Section("Profiles", "A profile remembers your device order and which devices take part in automatic selection, for outputs and microphones. Also available from the tray menu.",
            pLabel, _profileBox, pb));

        // ===== Test output =====
        var outInfo = new TextBlock { Style = (Style)FindResource("SectionDesc"), Margin = new Thickness(0, 14, 0, 0), Foreground = ThemeColors.Brush("TextPrimary") };
        outInfo.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("CurrentName") { StringFormat = "Plays on: {0}" });
        _toneStatus = Desc("", 6);
        var tb = Bar(); tb.Children.Add(Btn("Play test tone", PlayTone, primary: true));
        _host.Children.Add(Section("Test output", "Plays a short tone on the current default output, so you can confirm the device you selected is really producing sound.",
            outInfo, _toneStatus, tb));

        // ===== Test microphone =====
        _levelFill = new Border { Height = 10, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0, Background = ThemeColors.Brush("Success") };
        _levelTrack = new Border { Height = 10, CornerRadius = new CornerRadius(3), Background = ThemeColors.Brush("SliderTrack"), Margin = new Thickness(0, 16, 0, 0), Child = _levelFill, HorizontalAlignment = HorizontalAlignment.Stretch };
        var micInfo = new TextBlock { Style = (Style)FindResource("SectionDesc"), Margin = new Thickness(0, 14, 0, 0), Foreground = ThemeColors.Brush("TextPrimary") };
        micInfo.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("CurrentMicName") { StringFormat = "Measures: {0}" });
        _micStatus = Desc("Not running.", 8);
        var mb = Bar(); _micBtn = Btn("Start microphone test", ToggleMicTest, primary: true); _micBtn.MinWidth = 190; mb.Children.Add(_micBtn);
        _host.Children.Add(Section("Test microphone", "Shows the live input level of the current default microphone. Audio is only measured, never recorded, and the test stops by itself after 30 seconds.",
            micInfo, _levelTrack, _micStatus, mb));

        // ===== Safety =====
        var safeBar = Bar();
        safeBar.Children.Add(Btn("Pause all automation", () => _engine.PauseAutomation(true)));
        safeBar.Children.Add(Btn("Resume automation", () => _engine.PauseAutomation(false)));
        _host.Children.Add(Section("Safety", "If something behaves oddly, pause automatic output and microphone switching and suspend volume locks in one click. Volume locks resume by themselves after 10 minutes; switching stays off until you press Resume. Also in the tray menu.", safeBar));

        // ===== Device maintenance =====
        var maintBar = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        maintBar.Children.Add(ConfirmButton("Forget disconnected devices", "Click again to confirm", _engine.ForgetDisconnected));
        _host.Children.Add(Section("Device maintenance", "Forget removes all disconnected devices from your lists, except the ones you pinned. A single device can be removed with its own Remove button.", maintBar));

        // ===== Configuration =====
        _configStatus = Desc("", 2);
        var cb = Bar();
        cb.Children.Add(Btn("Export settings\u2026", ExportSettings));
        cb.Children.Add(Btn("Import settings\u2026", ImportSettings));
        cb.Children.Add(Btn("Restore defaults\u2026", RestoreDefaults));
        cb.Children.Add(Btn("Open backups folder", () => Open(Path.Combine(ConfigStore.Dir, "backups"))));
        _host.Children.Add(Section("Configuration", "Move your setup to another PC or keep a copy. A backup is saved automatically before any import, reset or clean-up.",
            Desc("Export saves everything. Import replaces everything. Restore defaults resets settings only and keeps your devices, order, names and profiles.", 10), cb, _configStatus));

        // ===== Diagnostics =====
        _diagBox = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5,
            Height = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 14, 0, 0)
        };
        var db = Bar();
        db.Children.Add(Btn("Refresh", () => { RefreshDiagnostics(); RefreshUsage(); }, primary: true));
        db.Children.Add(Btn("Run health check", () => _diagBox.Text = _engine.HealthCheck()));
        db.Children.Add(Btn("Copy report", () => { try { Clipboard.SetText(_diagBox.Text); } catch { } }));
        db.Children.Add(Btn("Export diagnostics\u2026", ExportLog));
        _usageText = Desc("", 12);
        _host.Children.Add(Section("Diagnostics", "Detected devices and their connection state, current defaults, counters, and recent warnings or errors. Logging options are in Settings.", _diagBox, db,
            _usageText, Desc("SonicSwitch version " + Branding.Version, 8)));
    }

    void RefreshTools()
    {
        RefreshProfiles(null);
        RefreshDiagnostics();
        RefreshUsage();
    }

    // ------------- hotkeys -------------

    /// <summary>The keyboard-shortcuts card on the Settings page.</summary>
    void BuildHotkeys()
    {
        var keys = new StackPanel { Margin = new Thickness(0, 10, 0, 6) };
        Grid.SetIsSharedSizeScope(keys, true);
        keys.Children.Add(HotkeyRow("Toggle automatic switching", nameof(Settings.HotkeyToggleAuto)));
        _hotkeyStatus = Desc("", 4);
        keys.Children.Add(_hotkeyStatus);
        var sp = new StackPanel();
        sp.Children.Add(Desc("Global shortcuts that work from any app. Each needs Ctrl, Alt, Shift or Win plus another key."));
        sp.Children.Add(ToggleLine("Enable global shortcuts", "Off by default, so nothing can conflict until you choose to use them.", nameof(Settings.HotkeysEnabled)));
        sp.Children.Add(keys);
        _host.Children.Add(Card(sp));
    }

    Grid HotkeyRow(string label, string prop)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "hotkeyLabel" });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pi = typeof(Settings).GetProperty(prop)!;
        g.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, MinWidth = 200, Margin = new Thickness(0, 0, 14, 0) });
        var box = new TextBox { IsReadOnly = true, Width = 230, Text = (string?)pi.GetValue(_engine.Settings) ?? "", ToolTip = "Click, then press the key combination (Esc or Backspace clears it)", Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(box, 1); g.Children.Add(box);

        void Set(string v)
        {
            pi.SetValue(_engine.Settings, v); box.Text = v;
            _engine.SettingsEdited();
            Dispatcher.BeginInvoke(new Action(() => _hotkeyStatus.Text = App.Current.Hotkeys?.Status ?? ""), DispatcherPriority.Background);
        }
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.Escape or Key.Back or Key.Delete) { Set(""); return; }
            var f = HotkeyManager.Format(Keyboard.Modifiers, key);
            if (f != null) Set(f);
        };
        var clear = new Button { Content = "Clear", Style = (Style)FindResource("Ghost"), Padding = new Thickness(14, 8, 14, 8), MinWidth = 80 };
        clear.Click += (_, _) => Set("");
        Grid.SetColumn(clear, 2); g.Children.Add(clear);
        return g;
    }

    // ------------- profiles -------------

    string? SelectedProfile => _profileBox.SelectedItem as string;

    void RefreshProfiles(string? select)
    {
        var names = _engine.ProfileNames();
        _profileBox.ItemsSource = names;
        _profileBox.SelectedItem = select != null && names.Contains(select) ? select : (names.Count > 0 ? names[0] : null);
    }

    void ApplySelectedProfile()
    {
        if (SelectedProfile is not { } n) { Dialogs.Info(this, "No profile selected", "Save your current arrangement first with \u201CSave current as\u2026\u201D."); return; }
        _engine.ApplyProfile(n);
    }

    void SaveProfileAs()
    {
        var name = Dialogs.Prompt(this, "Save profile", "Give this arrangement of devices a name. Saving over an existing name updates that profile.", SelectedProfile ?? "My setup");
        if (string.IsNullOrWhiteSpace(name)) return;
        _engine.SaveProfile(name); RefreshProfiles(name.Trim());
    }

    void RenameProfile()
    {
        if (SelectedProfile is not { } old) return;
        var name = Dialogs.Prompt(this, "Rename profile", "New name for \u201C" + old + "\u201D:", old, "Rename");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_engine.RenameProfile(old, name)) { Dialogs.Info(this, "Could not rename", "A profile with that name already exists."); return; }
        RefreshProfiles(name.Trim());
    }

    void DeleteProfile()
    {
        if (SelectedProfile is not { } n) return;
        if (!Dialogs.Confirm(this, "Delete profile", "Delete the profile \u201C" + n + "\u201D? Your current device order is not changed.", "Delete")) return;
        _engine.DeleteProfile(n); RefreshProfiles(null);
    }

    // ------------- device tests -------------

    static byte[] ToneWav()
    {
        const int rate = 44100; int n = (int)(rate * 0.7);
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write("RIFF".ToCharArray()); w.Write(36 + n * 2); w.Write("WAVE".ToCharArray()); w.Write("fmt ".ToCharArray());
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data".ToCharArray()); w.Write(n * 2);
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)rate, env = Math.Min(1.0, Math.Min(t / 0.03, (0.7 - t) / 0.08));   // short fade in/out: no click
            w.Write((short)(Math.Sin(2 * Math.PI * 660 * t) * env * 0.35 * short.MaxValue));
        }
        return ms.ToArray();
    }

    void PlayTone()
    {
        try
        {
            _tonePlayer?.Dispose(); _tonePlayer = new SoundPlayer(new MemoryStream(ToneWav())); _tonePlayer.Play();
            _toneStatus.Text = "Playing a short tone. If you can't hear it, check the selected device and its volume.";
        }
        catch (Exception ex) { Log.Warn("Test tone failed: " + ex.Message); _toneStatus.Text = "The tone could not be played: " + ex.Message; }
    }

    void ToggleMicTest()
    {
        if (_micRunning) { _engine.StopMicTest(); return; }
        _micRunning = true; _micStart = DateTime.UtcNow; _micBtn.Content = "Stop microphone test"; _micStatus.Text = "Listening\u2026 speak into your microphone.";
        _engine.StartMicTest();
    }

    void OnMicLevel(float v)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (v < 0)
            {
                _micRunning = false; _micBtn.Content = "Start microphone test"; _levelFill.Width = 0;
                _micStatus.Text = v == -2 ? "No default microphone is selected in Windows." :
                                  v == -3 ? (MicLevelMeter.LastError ?? "The microphone could not be opened (it may be in exclusive use by another app).") : "Not running.";
                return;
            }
            double shown = Math.Sqrt(v);                               // perceptual-ish scale so quiet speech is visible
            _levelFill.Width = Math.Max(0, (_levelTrack.ActualWidth) * shown);
            _micStatus.Text = v > 0.01 ? "Input detected. Your microphone is working." :
                              (DateTime.UtcNow - _micStart).TotalSeconds > 5 ? "No sound detected. Check that the microphone isn't muted and that Windows allows desktop apps to use it (Settings > Privacy & security > Microphone)."
                              : "Listening\u2026 speak into your microphone.";
        }), DispatcherPriority.Background);
    }

    // ------------- configuration -------------

    void ExportSettings()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "sonicswitch-settings.json", Filter = "SonicSwitch settings|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        var err = _engine.ExportConfig(dlg.FileName);
        _configStatus.Text = err == null ? "Exported to " + dlg.FileName : "Export failed: " + err;
    }

    void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "SonicSwitch settings|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        if (!Dialogs.Confirm(this, "Import settings", "This replaces your current settings, device order and profiles with the contents of the file. A backup of the current configuration is saved first.", "Import")) return;
        var err = _engine.ImportConfig(dlg.FileName);
        _configStatus.Text = err == null ? "Imported. A backup of the previous configuration is in the backups folder." : "Import failed: " + err;
        if (err == null) { _vm.NotifyAll(); RefreshProfiles(null); }
    }

    void RestoreDefaults()
    {
        if (!Dialogs.Confirm(this, "Restore default settings", "All settings return to their defaults. Your devices, priority order, names and profiles are kept, and a backup is saved first.", "Restore")) return;
        _engine.ResetSettings();
        _vm.NotifyAll();
        _configStatus.Text = "Defaults restored. The previous configuration was backed up.";
    }

    // ------------- diagnostics -------------

    void RefreshDiagnostics() => _diagBox.Text = _engine.Report();

    void ExportLog()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "sonicswitch-diagnostics.txt", Filter = "Text file|*.txt" };
        if (dlg.ShowDialog(this) != true) return;
        try { File.WriteAllText(dlg.FileName, _engine.Report() + "\n\n===== log file =====\n" + Log.ReadTail(2 * 1024 * 1024)); }
        catch (Exception ex) { Log.Error("Log export failed", ex); }
    }
}
