using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using SonicSwitch.Core;

namespace SonicSwitch.UI;

internal partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    Panel _host = null!;
    readonly MainViewModel _vm;
    readonly AudioEngine _engine;
    Point _dragStart; DeviceVM? _dragVm, _dropTarget;
    TextBlock? _usageText, _logSizeText;

    public MainWindow(MainViewModel vm, AudioEngine engine)
    {
        _vm = vm; _engine = engine;
        InitializeComponent();
        DataContext = vm;
        VersionText.Text = "Version " + Branding.Version;
        RepoText.Text = Branding.RepoUrl ?? "Repository URL not set yet (edit Branding.RepoUrl).";
        RepoBtn.IsEnabled = UpdateBtn.IsEnabled = Branding.RepoUrl != null;
        _host = SettingsHost;
        BuildSettings();
        _host = ToolsHost;
        BuildTools();

        SourceInitialized += (_, _) =>
        {
            int round = 2;   // DWMWCP_ROUND: rounded corners on Windows 11 (ignored on Windows 10)
            try { DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, 4); } catch { }
        };
        StateChanged += (_, _) =>
        {
            bool max = WindowState == WindowState.Maximized;
            Root.Margin = max ? new Thickness(7) : new Thickness(0);
            MaxBtn.Content = max ? "\uE923" : "\uE922";        // restore / maximize glyph
            MaxBtn.ToolTip = max ? "Restore" : "Maximize";
        };
        PreviewMouseWheel += OnWheel;
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(WarmPages));
    }

    // ------------- smooth wheel / touchpad scrolling -------------
    // WPF scrolls a full "notch" for every wheel message, so a touchpad (many tiny messages) flies. Scroll by the real delta instead:
    // a mouse notch (120) moves 48 px like Windows does, a touchpad moves exactly as far as the fingers did.
    const double WheelPixelsPerDelta = 0.4;

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled) return;
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null)
        {
            if (d is ScrollViewer sv && sv.ScrollableHeight > 0 && sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled && !sv.CanContentScroll)
            {
                sv.ScrollToVerticalOffset(Math.Clamp(sv.VerticalOffset - e.Delta * WheelPixelsPerDelta, 0, sv.ScrollableHeight));
                e.Handled = true;
                return;
            }
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
    }

    // ------------- navigation -------------

    int _tabIndex;   // 0 Devices, 1 Volume, 2 Tools, 3 Settings, 4 About: decides which way a page slides in

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageDevices == null) return;
        int idx = sender == TabVolume ? 1 : sender == TabTools ? 2 : sender == TabSettings ? 3 : sender == TabAbout ? 4 : 0;
        UIElement target = idx == 3 ? PageSettings : idx == 4 ? PageAbout : idx == 1 ? PageVolume : idx == 2 ? PageTools : PageDevices;
        int dir = idx >= _tabIndex ? 1 : -1; _tabIndex = idx;
        PageDevices.Visibility = PageSettings.Visibility = PageAbout.Visibility = PageVolume.Visibility = PageTools.Visibility = Visibility.Collapsed;
        target.Visibility = Visibility.Visible;

        // The page is on screen at once; its data is filled in only after the glide has finished, so the work can't stutter it.
        SlideIn(target, 14 * dir, () => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (target.Visibility != Visibility.Visible) return;
            if (target == PageSettings) { RefreshLogSize(); _hotkeyStatus.Text = App.Current.Hotkeys?.Status ?? ""; }
            else if (target == PageTools) RefreshTools();
        })));
    }

    // ------------- page transition -------------
    // One light animation for every tab and sub-tab: the page glides a few pixels in from the side it belongs to while it settles from a
    // slight dim. Nothing ever starts invisible, and only the page itself is animated (never its contents one by one). While it moves
    // the page is cached as a bitmap, so no layout or drawing happens per frame; the cache is dropped again at the end.
    const double DimFrom = 0.7;   // opacity at the first frame; 1 turns the fade off and leaves only the glide
    static readonly Duration GlideTime = new(TimeSpan.FromMilliseconds(190));
    static readonly IEasingFunction GlideEase = new QuinticEase { EasingMode = EasingMode.EaseOut };

    static void SlideIn(UIElement el, double fromX, Action? done = null)
    {
        if (el.RenderTransform is not TranslateTransform tt) el.RenderTransform = tt = new TranslateTransform();
        var cache = new BitmapCache();
        el.CacheMode = cache;
        tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fromX, 0, GlideTime) { EasingFunction = GlideEase, FillBehavior = FillBehavior.Stop });
        var fade = new DoubleAnimation(DimFrom, 1, GlideTime) { EasingFunction = GlideEase, FillBehavior = FillBehavior.Stop };   // Stop: the element ends exactly as it was
        fade.Completed += (_, _) => { if (el.CacheMode == cache) el.CacheMode = null; done?.Invoke(); };
        el.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    // The first visit to a hidden page builds its controls, which would stutter the first glide. Do that once, while the app is idle.
    bool _warmed;

    void WarmPages()
    {
        if (_warmed) return;
        _warmed = true;
        UIElement[] hidden = { PageVolume, PageTools, PageSettings, PageAbout, InPanel, VolInPanel };
        foreach (var el in hidden) if (el.Visibility == Visibility.Collapsed) el.Visibility = Visibility.Hidden;   // laid out, never drawn
        UpdateLayout();
        foreach (var el in hidden) if (el.Visibility == Visibility.Hidden) el.Visibility = Visibility.Collapsed;
    }

    void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object s, RoutedEventArgs e) => Close();
    void Refresh_Click(object s, RoutedEventArgs e) => _engine.Refresh();

    // ------------- device cards -------------

    static DeviceVM? Vm(object sender) => (sender as FrameworkElement)?.DataContext as DeviceVM;

    // ---- per-device test: playback = short tone on that device, microphone = listen live (toggle) ----
    LiveMonitor? _monitor; DeviceVM? _monitorVm;

    void Test_Click(object s, RoutedEventArgs e)
    {
        if (Vm(s) is not { } d || !d.Connected) return;
        if (d.IsInput) { ToggleListen(d); return; }
        if (d.Testing) return;
        d.Testing = true;
        var id = d.Id;
        new System.Threading.Thread(() =>
        {
            string? err = DeviceTone.Play(id);
            Dispatcher.BeginInvoke(new Action(() => { d.Testing = false; if (err != null) Dialogs.Info(this, "SonicSwitch", err); }));
        }) { IsBackground = true, Name = "DeviceTone" }.Start();
    }

    void ToggleListen(DeviceVM d)
    {
        bool wasThis = _monitorVm == d;
        StopListen();
        if (wasThis) return;
        var m = LiveMonitor.Start(d.Id, out string? err);
        if (m == null) { Dialogs.Info(this, "SonicSwitch", err ?? "This microphone could not be opened."); return; }
        m.Stopped += () => Dispatcher.BeginInvoke(new Action(() => { if (_monitor == m) StopListen(); }));   // device unplugged etc.
        _monitor = m; _monitorVm = d; d.Testing = true;
    }

    void StopListen()
    {
        var m = _monitor; var v = _monitorVm;
        _monitor = null; _monitorVm = null;
        if (v != null) v.Testing = false;
        m?.Dispose();
    }

    void Pin_Click(object s, RoutedEventArgs e)
    {
        if (Vm(s) is { } d) _engine.SetPinned(d.Id, d.IsInput, !d.Pinned);
    }

    void Remove_Click(object s, RoutedEventArgs e)
    {
        if (Vm(s) is not { } d || !d.CanRemove) return;
        if (!Dialogs.Confirm(this, "Remove device", $"Remove \"{d.Name}\" from the priority list?\n\nIt comes back at the bottom of the list if you connect it again.", "Remove")) return;
        _engine.RemoveDevice(d.Id, d.IsInput);
    }

    void Seg_Checked(object sender, RoutedEventArgs e)
    {
        if (OutPanel == null || InPanel == null || OutFilters == null || InFilters == null) return;
        bool input = sender == SegIn;
        OutPanel.Visibility = OutFilters.Visibility = input ? Visibility.Collapsed : Visibility.Visible;
        InPanel.Visibility = InFilters.Visibility = input ? Visibility.Visible : Visibility.Collapsed;
        SlideIn(input ? InPanel : OutPanel, input ? 12 : -12);
    }

    void Filter_Click(object s, RoutedEventArgs e) { _engine.SaveOnly(); _vm.RefreshVisibility(); _vm.NotifyAll(); }

    void VSeg_Checked(object sender, RoutedEventArgs e)
    {
        if (VolOutPanel == null || VolInPanel == null || VOutFilters == null || VInFilters == null) return;
        bool input = sender == VSegIn;
        VolOutPanel.Visibility = VOutFilters.Visibility = input ? Visibility.Collapsed : Visibility.Visible;
        VolInPanel.Visibility = VInFilters.Visibility = input ? Visibility.Visible : Visibility.Collapsed;
        SlideIn(input ? VolInPanel : VolOutPanel, input ? 12 : -12);
    }

    void Enable_Click(object s, RoutedEventArgs e) { if (Vm(s) is { } d) _engine.SetEnabled(d.Id, d.Enabled, d.IsInput); }

    void Rename_Click(object s, RoutedEventArgs e)
    {
        if (Vm(s) is not { CanRename: true } d) return;   // virtual / unclassified devices: no rename by any path
        d.EditText = d.Name; d.IsRenaming = true;
    }

    void Rename_Vis(object s, DependencyPropertyChangedEventArgs e)
    {
        if (s is TextBox tb && tb.IsVisible) { tb.Dispatcher.BeginInvoke(new Action(() => { tb.Focus(); tb.SelectAll(); }), DispatcherPriority.Input); }
    }

    void Rename_KeyDown(object s, KeyEventArgs e)
    {
        if (Vm(s) is not { } d) return;
        if (e.Key == Key.Enter) { CommitRename(d); e.Handled = true; }
        else if (e.Key == Key.Escape) { d.IsRenaming = false; e.Handled = true; }
    }

    void Rename_Lost(object s, KeyboardFocusChangedEventArgs e) { if (Vm(s) is { IsRenaming: true } d) CommitRename(d); }

    // Instant: the card updates immediately, the engine only edits config (never touches the Windows device name or COM).
    void CommitRename(DeviceVM d)
    {
        d.IsRenaming = false;
        if (!d.CanRename) return;
        var text = d.EditText?.Trim();
        d.Name = string.IsNullOrWhiteSpace(text) ? d.WindowsName : text;
        _engine.Rename(d.Id, text, d.IsInput);
    }

    // ------------- drag & drop reorder -------------

    static bool IsInteractive(DependencyObject? d)
    {
        while (d != null && d is not ListBoxItem)
        {
            if (d is ButtonBase || d is TextBox) return true;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    void Item_Down(object s, MouseButtonEventArgs e)
    {
        _dragVm = null;
        if (IsInteractive(e.OriginalSource as DependencyObject)) return;
        if (Vm(s) is { } d) { _dragVm = d; _dragStart = e.GetPosition(null); }
    }

    void Item_Move(object s, MouseEventArgs e)
    {
        if (_dragVm == null || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var vm = _dragVm; _dragVm = null;
        vm.IsDragging = true;
        try { DragDrop.DoDragDrop((DependencyObject)s, new DataObject("dev", vm), DragDropEffects.Move); }
        finally { vm.IsDragging = false; ClearDropTarget(); }
    }

    void Item_DragOver(object s, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Move; e.Handled = true;
        if (Vm(s) is { } t && t != _dropTarget && e.Data.GetData("dev") is DeviceVM src && t != src && t.IsInput == src.IsInput)
        {
            ClearDropTarget(); _dropTarget = t; t.IsDropTarget = true;
        }
    }

    void ClearDropTarget() { if (_dropTarget != null) _dropTarget.IsDropTarget = false; _dropTarget = null; }

    void Item_Drop(object s, DragEventArgs e)
    {
        e.Handled = true;
        ClearDropTarget();
        if (Vm(s) is not { } target || e.Data.GetData("dev") is not DeviceVM src || target == src) return;
        if (src.IsInput != target.IsInput) return;
        var coll = src.IsInput ? _vm.Inputs : _vm.Devices;
        _engine.MoveDevice(coll.IndexOf(src), coll.IndexOf(target), src.IsInput);
        Dispatcher.BeginInvoke(new Action(() => Flash(src)), DispatcherPriority.Loaded);
    }

    // auto-scroll while dragging near the list edges
    void List_PreviewDragOver(object s, DragEventArgs e)
    {
        if (s is not ListBox lb) return;
        var sv = FindChild<ScrollViewer>(lb);
        if (sv == null) return;
        double y = e.GetPosition(lb).Y;
        if (y < 40) sv.ScrollToVerticalOffset(sv.VerticalOffset - 12);
        else if (y > lb.ActualHeight - 40) sv.ScrollToVerticalOffset(sv.VerticalOffset + 12);
    }

    void Flash(DeviceVM vm)
    {
        if ((vm.IsInput ? InputList : DeviceList).ItemContainerGenerator.ContainerFromItem(vm) is not DependencyObject c) return;
        if (FindNamed<Border>(c, "Card") is not { } card) return;
        var normal = ThemeColors.Wpf("BorderSoft");
        var brush = new SolidColorBrush(normal);
        card.BorderBrush = brush;
        var anim = new ColorAnimation(ThemeColors.Wpf("Accent"), normal, TimeSpan.FromMilliseconds(750)) { FillBehavior = FillBehavior.Stop };
        anim.Completed += (_, _) => card.ClearValue(Border.BorderBrushProperty);   // hand control back to the style triggers
        brush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
    }

    static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var ch = VisualTreeHelper.GetChild(root, i);
            if (ch is T t) return t;
            var r = FindChild<T>(ch); if (r != null) return r;
        }
        return null;
    }

    static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var ch = VisualTreeHelper.GetChild(root, i);
            if (ch is T t && t.Name == name) return t;
            var r = FindNamed<T>(ch, name); if (r != null) return r;
        }
        return null;
    }

    // ------------- settings page (built in code, bound to the live settings object) -------------

    Brush Res(string key) => (Brush)FindResource(key);

    void AddHeader(string text) =>
        _host.Children.Add(new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 18, 0, 8) });

    void AddToggle(string title, string desc, string prop)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = desc, Foreground = Res("TextSecondary"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var sw = new ToggleButton { Style = (Style)FindResource("Switch"), VerticalAlignment = VerticalAlignment.Center };
        sw.SetBinding(ToggleButton.IsCheckedProperty, new Binding("Settings." + prop) { Mode = BindingMode.TwoWay });
        sw.Click += (_, _) => _engine.SettingsEdited();
        Grid.SetColumn(sw, 1);
        grid.Children.Add(text); grid.Children.Add(sw);
        _host.Children.Add(new Border { Style = (Style)FindResource("SettingRow"), Child = grid });
    }

    void AddSlider(string title, string desc, string prop, double min, double max, string fmt = "{0} s", double step = 0)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = desc, Foreground = Res("TextSecondary"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        var sl = new Slider { Minimum = min, Maximum = max, VerticalAlignment = VerticalAlignment.Center };
        if (step > 0) { sl.TickFrequency = step; sl.IsSnapToTickEnabled = true; }
        sl.SetBinding(Slider.ValueProperty, new Binding("Settings." + prop) { Mode = BindingMode.TwoWay });
        sl.ValueChanged += (_, _) => { if (IsLoaded) _engine.SaveOnly(); };
        var label = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        label.SetBinding(TextBlock.TextProperty, new Binding("Settings." + prop) { StringFormat = fmt });
        Grid.SetColumn(sl, 1); Grid.SetColumn(label, 2);
        grid.Children.Add(text); grid.Children.Add(sl); grid.Children.Add(label);
        _host.Children.Add(new Border { Style = (Style)FindResource("SettingRow"), Child = grid });
    }

    Button MakeButton(string text) => new() { Content = text, Style = (Style)FindResource("Ghost"), Margin = new Thickness(0, 0, 8, 0) };

    /// <summary>Destructive actions need a second click within 3.5 s.</summary>
    Button ConfirmButton(string text, string confirmText, Action action)
    {
        var b = MakeButton(text);
        DispatcherTimer? t = null;
        b.Click += (_, _) =>
        {
            if (t != null) { t.Stop(); t = null; b.Content = text; action(); return; }
            b.Content = confirmText;
            t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
            t.Tick += (_, _) => { t!.Stop(); t = null; b.Content = text; };
            t.Start();
        };
        return b;
    }

    void BuildSettings()
    {
        AddHeader("General");
        AddToggle("Start with Windows", "Launches silently into the tray when you sign in.", nameof(Settings.StartWithWindows));
        AddToggle("Start hidden in the tray", "When launched by Windows, don't open the window. Opening the app yourself always shows it.", nameof(Settings.StartMinimized));
        AddToggle("Close button minimizes to tray", "The X hides the window and keeps monitoring. Turn off to make X exit the app.", nameof(Settings.CloseToTray));

        AddHeader("Audio switching");
        AddToggle("Don't switch the microphone to Bluetooth automatically", "Avoids the drop to call-quality sound when earphones become the microphone.", nameof(Settings.SkipBluetoothMic));
        AddSlider("Startup delay", "Seconds to wait after launch before the first switch (0\u2013120). Monitoring starts immediately either way, and later changes are always corrected.", nameof(Settings.StartupDelaySeconds), 0, 120);

        AddHeader("Device list");
        AddToggle("Keep Bluetooth devices in the list", "Earphones and headphones you connect stay in their priority slot, dimmed, while disconnected. Every device has a pin button to change this by hand.", nameof(Settings.AutoPinBluetooth));
        AddToggle("Hide Bluetooth hands-free outputs", "Hides the extra call-quality playback entry that many Bluetooth headsets add. A hidden entry still shows if it is the active device.", nameof(Settings.HideHandsFreeOutputs));

        AddHeader("Keyboard shortcuts");
        BuildHotkeys();

        AddHeader("Notifications");
        AddToggle("Notify when the playback device changes", "One toast per real switch; repeats of the same device are suppressed.", nameof(Settings.Notifications));
        AddToggle("Only while the window is hidden", "Skip toasts while you're looking at the app.", nameof(Settings.NotifyOnlyWhenWindowHidden));

        AddHeader("Logging");
        AddToggle("Write a log file", "Records what SonicSwitch does so problems can be diagnosed. Turn off to stop writing logs entirely.", nameof(Settings.LogEnabled));
        AddSlider("Keep logs for", "Log files older than this are deleted automatically.", nameof(Settings.LogKeepDays), 1, 90, "{0} days", 1);
        AddSlider("Maximum total size", "When all logs together pass this size, the oldest files are deleted first.", nameof(Settings.LogMaxMB), 5, 1000, "{0} MB", 5);
        var logRow = new Border { Style = (Style)FindResource("SettingRow") };
        var logStack = new StackPanel();
        _logSizeText = new TextBlock { Foreground = Res("TextSecondary"), FontSize = 13 };
        var logBtns = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        logBtns.Children.Add(ConfirmButton("Delete all logs", "Click again to confirm", () => { Log.DeleteAll(); RefreshLogSize(); }));
        var openLog = MakeButton("Open log folder"); openLog.Click += (_, _) => Open(ConfigStore.Dir);
        logBtns.Children.Add(openLog);
        logStack.Children.Add(_logSizeText); logStack.Children.Add(logBtns);
        logRow.Child = logStack;
        _host.Children.Add(logRow);
    }

    void RefreshLogSize()
    {
        if (_logSizeText == null) return;
        double mb = Log.TotalBytes() / 1048576.0;
        _logSizeText.Text = $"Logs currently use {(mb >= 1024 ? (mb / 1024).ToString("0.00") + " GB" : mb.ToString("0.0") + " MB")}.";
    }

    void RefreshUsage()   // on demand only: no timer
    {
        RefreshLogSize();
        if (_usageText == null) return;
        using var p = Process.GetCurrentProcess();
        _usageText.Text = $"Memory (working set): {p.WorkingSet64 / 1048576.0:0.0} MB \u00B7 Total CPU time since launch: {p.TotalProcessorTime.TotalSeconds:0.00} s\n{_engine.DiagnosticsText()}";
    }

    // ------------- volume page -------------

    void Volume_Edited(object s, RoutedEventArgs e) => _engine.VolumeEdited();

    // ------------- links -------------

    static void Open(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
    void OpenGitHub_Click(object s, RoutedEventArgs e) => Open(Branding.GitHubProfile);
    void OpenEmail_Click(object s, RoutedEventArgs e) => Open("mailto:" + Branding.Email);
    void OpenRepo_Click(object s, RoutedEventArgs e) { if (Branding.RepoUrl != null) Open(Branding.RepoUrl); }
    void Update_Click(object s, RoutedEventArgs e) { if (Branding.RepoUrl != null) Open(Branding.RepoUrl + "/releases/latest"); }   // opens the page; no background update service
}
