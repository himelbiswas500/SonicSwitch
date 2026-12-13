using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media;
using SonicSwitch.Core;

namespace SonicSwitch.UI;

internal class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? n = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(n); return true;
    }
}

internal sealed class DeviceVM : Notifier
{
    static Brush Green => ThemeColors.Brush("Success");
    static Brush Amber => ThemeColors.Brush("WarnText");
    static Brush Grey => ThemeColors.Brush("TextDisabled");

    public string Id { get; }
    readonly AudioEngine? _engine; bool _updating;
    public bool IsInput { get; }
    public DeviceVM(string id, AudioEngine? engine = null, bool input = false) { Id = id; _engine = engine; IsInput = input; }

    uint _state; bool _visible = true, _locked; int _vol = 100;
    public uint State { get => _state; set => Set(ref _state, value); }
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    DateTime _lastSliderEdit = DateTime.MinValue;
    int _now = -1;
    /// <summary>This device's volume lock is on.</summary>
    public bool Locked
    {
        get => _locked;
        set { if (Set(ref _locked, value)) { Raise(nameof(VolumeNote)); Raise(nameof(LevelText)); if (!_updating) _engine?.SetVolumeLock(Id, IsInput, value); } }
    }
    /// <summary>The locked level (0-100).</summary>
    public int Volume
    {
        get => _vol;
        set { if (Set(ref _vol, value)) { Raise(nameof(VolumeNote)); Raise(nameof(LevelText)); if (!_updating) { _lastSliderEdit = DateTime.UtcNow; _engine?.SetVolumeLevel(Id, IsInput, value); } } }
    }
    /// <summary>Current volume of this device when it is the default (-1 = unknown).</summary>
    bool _testing;
    /// <summary>A tone is playing on this device, or this microphone is being listened to.</summary>
    public bool Testing { get => _testing; set { if (Set(ref _testing, value)) Raise(nameof(TestLabel)); } }
    public string TestLabel => IsInput ? (_testing ? "Stop" : "Listen") : (_testing ? "Playing\u2026" : "Test");
    public string TestTip => IsInput ? "Hear this microphone live through your current default output. Use headphones to avoid echo."
                                     : "Play a short test tone on this device.";
    public int CurrentVolume { get => _now; set { if (Set(ref _now, value)) Raise(nameof(LevelText)); } }
    public string LevelText => _locked ? _vol + "%" : (_now >= 0 ? _now + "%" : "--");

    string _name = "", _windowsName = "", _subtitle = "", _glyph = "\uE767", _status = "", _edit = "";
    bool _connected, _default, _target, _enabled = true, _virtual, _renaming, _dragging, _dropTarget;
    Brush? _statusBrush;

    public string Name { get => _name; set => Set(ref _name, value); }
    public string WindowsName { get => _windowsName; set => Set(ref _windowsName, value); }
    public string Subtitle { get => _subtitle; set => Set(ref _subtitle, value); }
    public string Glyph { get => _glyph; set => Set(ref _glyph, value); }
    public string StatusText { get => _status; set { if (Set(ref _status, value)) Raise(nameof(VolumeNote)); } }
    public Brush StatusBrush { get => _statusBrush ??= Grey; set => Set(ref _statusBrush, value); }
    public bool Connected { get => _connected; set => Set(ref _connected, value); }
    public bool IsDefault { get => _default; set => Set(ref _default, value); }
    public bool IsTarget { get => _target; set => Set(ref _target, value); }
    public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Raise(nameof(Excluded)); } }
    public bool IsVirtual { get => _virtual; set { if (Set(ref _virtual, value)) { Raise(nameof(CanRename)); } } }
    string _kind = "Audio";
    public string Kind { get => _kind; set { if (Set(ref _kind, value)) { Raise(nameof(CanRename)); Raise(nameof(RenameTip)); } } }
    // Virtual devices are never renamable; endpoints we cannot classify with confidence are treated the same, to be safe.
    public bool CanRename => !_virtual && _kind != "Audio";
    public string RenameTip => _virtual ? "Virtual audio devices cannot be renamed." :
                               _kind == "Audio" ? "This device could not be classified confidently, so renaming is disabled to be safe." :
                               "Rename (only changes the name shown in this app)";
    public string VolumeNote => StatusText + " \u00B7 " + (_locked ? "Locked at " + _vol + "%" : "Not locked");
    public bool IsRenaming { get => _renaming; set => Set(ref _renaming, value); }
    public string EditText { get => _edit; set => Set(ref _edit, value); }
    public bool IsDragging { get => _dragging; set => Set(ref _dragging, value); }
    public bool IsDropTarget { get => _dropTarget; set => Set(ref _dropTarget, value); }

    bool _pinned;
    /// <summary>Pinned devices stay in the list (dimmed) while disconnected.</summary>
    public bool Pinned { get => _pinned; set { if (Set(ref _pinned, value)) { Raise(nameof(PinGlyph)); Raise(nameof(PinBrush)); Raise(nameof(PinTip)); } } }
    public string PinGlyph => _pinned ? "\uE840" : "\uE718";
    public Brush PinBrush => ThemeColors.Brush(_pinned ? "Accent" : "TextMuted");
    public string PinTip => _pinned ? "Pinned: stays in the list, in its slot, while disconnected. Click to unpin."
                                    : "Pin: keep this device in the list, in its slot, while it is disconnected.";
    public bool IsDisconnected => State == CoreAudio.Unplugged || State == CoreAudio.NotPresent;
    public bool CanRemove => IsDisconnected;
    public bool Excluded => !Enabled;

    public void Update(DeviceView v)
    {
        _updating = true;
        State = v.State;
        Kind = v.Kind; Locked = v.VolumeLock; Pinned = v.Pinned;
        Raise(nameof(IsDisconnected)); Raise(nameof(CanRemove));
        if ((DateTime.UtcNow - _lastSliderEdit).TotalMilliseconds > 500) Volume = v.Volume ?? 100;   // don't fight the slider while it is being dragged
        Name = v.DisplayName; WindowsName = v.WindowsName;
        Connected = v.Active; IsDefault = v.IsDefault; IsTarget = v.IsTarget; Enabled = v.Enabled; IsVirtual = v.IsVirtual;
        StatusText = v.State switch { CoreAudio.Active => "Connected", CoreAudio.Disabled => "Disabled in Windows", CoreAudio.Unplugged or CoreAudio.NotPresent => "Disconnected", _ => "Not detected" };
        StatusBrush = v.State == CoreAudio.Active ? Green : v.State == CoreAudio.Disabled ? Amber : Grey;
        Subtitle = v.Kind + (string.IsNullOrWhiteSpace(v.Maker) ? "" : " \u00B7 " + v.Maker) + (IsDisconnected ? "" : " \u00B7 " + StatusText);   // disconnected rows carry a "Disconnected" label instead
        Glyph = v.Kind switch
        {
            "Bluetooth" => "\uE702", "USB" => "\uE88E", "HDMI" or "DisplayPort / Display" => "\uE7F4",
            "Virtual" => "\uE713", "Onboard" => "\uE767", _ => "\uE7F6"
        };
        if (IsInput && v.Kind == "Audio") Glyph = "\uE720";
        _updating = false;
    }
}

internal sealed class MainViewModel : Notifier
{
    readonly AudioEngine _engine;
    public MainViewModel(AudioEngine engine) { _engine = engine; SetupView(Devices); SetupView(Inputs); }

    public ObservableCollection<DeviceVM> Devices { get; } = new();
    public ObservableCollection<DeviceVM> Inputs { get; } = new();

    static void SetupView(ObservableCollection<DeviceVM> c)
    {
        var v = (ListCollectionView)CollectionViewSource.GetDefaultView(c);
        v.IsLiveFiltering = true; v.LiveFilteringProperties.Add(nameof(DeviceVM.Visible));
        v.Filter = o => ((DeviceVM)o).Visible;
    }

    // Disconnected and disabled are independent filters; connected devices always show.
    static bool Show(uint state, bool disconnected, bool disabled) =>
        state == CoreAudio.Active || (state == CoreAudio.Disabled ? disabled : disconnected);

    public void NotifyAll() => Raise(string.Empty);

    public void RefreshVisibility()
    {
        var s = Settings;
        foreach (var d in Devices)
        {
            bool hideHandsFree = s.HideHandsFreeOutputs && DeviceRules.IsHandsFree(d.WindowsName) && !d.IsDefault && !d.IsTarget;
            d.Visible = !hideHandsFree && Show(d.State, s.OutShowDisconnected || d.Pinned, s.OutShowDisabled);   // pinned = always shown while disconnected
        }
        foreach (var d in Inputs) d.Visible = Show(d.State, s.InShowDisconnected || d.Pinned, s.InShowDisabled);
    }
    public Settings Settings => _engine.Settings;
    public bool Unlocked { get => _engine.Unlocked; set { if (value != _engine.Unlocked) _engine.SetUnlocked(value); } }

    string _curName = "No output device", _curStatus = "", _curGlyph = "\uE767", _curBadge = "", _situation = "";

    public string CurrentName => _curName;
    public string CurrentStatus => _curStatus;
    public string CurrentGlyph => _curGlyph;
    public string CurrentBadge => _curBadge;
    public bool HasBadge => _curBadge.Length > 0;
    public string Situation => _situation;
    public bool HasSituation => _situation.Length > 0;
    public string AutoText => AutoSwitch ? "ON" : "OFF";
    string _micName = "No microphone", _micGlyph = "\uE720", _micBadge = "", _micSituation = "";
    public string CurrentMicName => _micName;
    public string MicGlyph => _micGlyph;
    public string MicBadge => _micBadge;
    public bool HasMicBadge => _micBadge.Length > 0;
    public string MicSituation => _micSituation;
    public bool HasMicSituation => _micSituation.Length > 0;
    public string AutoMicText => AutoSwitchMic ? "ON" : "OFF";
    public bool AutoSwitchMic { get => _engine.Settings.AutoSwitchMic; set { if (value != _engine.Settings.AutoSwitchMic) _engine.SetAutoMic(value); } }
    public bool AutoSwitch { get => _engine.Settings.AutoSwitch; set { if (value != _engine.Settings.AutoSwitch) _engine.SetAuto(value); } }

    public void Apply(EngineState st)
    {
        var ids = new HashSet<string>(st.Devices.Select(d => d.Id));
        foreach (var gone in Devices.Where(d => !ids.Contains(d.Id)).ToList()) Devices.Remove(gone);

        var byId = Devices.ToDictionary(d => d.Id);
        for (int i = 0; i < st.Devices.Count; i++)
        {
            var v = st.Devices[i];
            if (!byId.TryGetValue(v.Id, out var vm)) { vm = new DeviceVM(v.Id, _engine); Devices.Insert(i, vm); byId[v.Id] = vm; }
            else { int cur = Devices.IndexOf(vm); if (cur != i) Devices.Move(cur, i); }
            vm.Update(v);
        }

        var def = st.Devices.FirstOrDefault(d => d.IsDefault);
        _curName = def?.DisplayName ?? "No output device";
        _curStatus = def == null ? "Nothing is selected in Windows" : def.IsVirtual ? "Virtual device \u00B7 Active" : "Connected \u00B7 Active";
        _curGlyph = Devices.FirstOrDefault(d => d.IsDefault)?.Glyph ?? "\uE767";
        _curBadge =
            !st.AutoSwitch ? "Auto-switching off" :
            def != null && def.Id == st.TargetId ? "Auto-selected" :
            st.TargetId == null ? "No device available" : "Not your top choice";
        _situation = st.Situation;
        var defMic = st.Capture.FirstOrDefault(d => d.IsDefault);
        _micName = defMic?.DisplayName ?? "No microphone";
        _micBadge = !Settings.AutoSwitchMic ? "Auto-switching off" :
                    defMic != null && defMic.IsTarget ? "Auto-selected" :
                    st.Capture.Any(d => d.IsTarget) ? "Not your top choice" : "No microphone available";
        _micSituation = st.MicSituation;
        foreach (var d in Devices) d.CurrentVolume = d.IsDefault ? st.PlayVol : -1;
        foreach (var d in Inputs) d.CurrentVolume = d.IsDefault ? st.MicVol : -1;
        var inIds = new HashSet<string>(st.Capture.Select(d => d.Id));
        foreach (var gone in Inputs.Where(d => !inIds.Contains(d.Id)).ToList()) Inputs.Remove(gone);
        var inById = Inputs.ToDictionary(d => d.Id);
        for (int i = 0; i < st.Capture.Count; i++)
        {
            var c = st.Capture[i];
            if (!inById.TryGetValue(c.Id, out var iv)) { iv = new DeviceVM(c.Id, _engine, true); Inputs.Insert(i, iv); inById[c.Id] = iv; }
            else { int cur = Inputs.IndexOf(iv); if (cur != i) Inputs.Move(cur, i); }   // keep the on-screen order in step with the saved priority order
            iv.Update(c);
        }
        _micGlyph = Inputs.FirstOrDefault(d => d.IsDefault)?.Glyph ?? "\uE720";
        RefreshVisibility();
        Raise(string.Empty);   // refresh every binding once
    }
}
