using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using SonicSwitch.Core;

namespace SonicSwitch.UI;

/// <summary>
/// Global hotkeys through RegisterHotKey on a message-only window: the OS delivers a message only when the key combination is
/// pressed, so there is no hook, no polling and no cost while idle.
/// </summary>
internal sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    const int WmHotkey = 0x0312; const uint ModAlt = 1, ModCtrl = 2, ModShift = 4, ModWin = 8, ModNoRepeat = 0x4000;

    readonly HwndSource _src;
    readonly Dictionary<int, Action> _actions = new();
    public string Status { get; private set; } = "";

    public HotkeyManager()
    {
        var p = new HwndSourceParameters("SonicSwitchHotkeys") { ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */, Width = 0, Height = 0, WindowStyle = 0 };
        _src = new HwndSource(p);
        _src.AddHook(Hook);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && _actions.TryGetValue(wParam.ToInt32(), out var a)) { handled = true; try { a(); } catch (Exception ex) { Log.Error("Hotkey action failed", ex); } }
        return IntPtr.Zero;
    }

    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        Key key = Key.None;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModCtrl; break;
                case "alt": mods |= ModAlt; break;
                case "shift": mods |= ModShift; break;
                case "win": mods |= ModWin; break;
                default: if (!Enum.TryParse(part, true, out key)) return false; break;
            }
        }
        if (key == Key.None || mods == 0) return false;      // a modifier is required so normal typing is never hijacked
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        return vk != 0;
    }

    /// <summary>Text for a captured key press, e.g. "Ctrl+Alt+Right". Null if no modifier or the key is itself a modifier.</summary>
    public static string? Format(ModifierKeys mods, Key key)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None) return null;
        if (mods == ModifierKeys.None) return null;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public void Reload(Settings s, Action toggleAuto)
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(_src.Handle, id);
        _actions.Clear();
        if (!s.HotkeysEnabled) { Status = "Hotkeys are off."; return; }

        var failed = new List<string>(); int n = 0;
        void Add(string label, string combo, Action a)
        {
            if (string.IsNullOrWhiteSpace(combo)) return;
            if (!TryParse(combo, out var m, out var vk)) { failed.Add($"{label} ({combo}: not valid)"); return; }
            int id = ++n;
            if (RegisterHotKey(_src.Handle, id, m | ModNoRepeat, vk)) _actions[id] = a;
            else failed.Add($"{label} ({combo}: already used by another app)");
        }
        Add("Toggle automatic switching", s.HotkeyToggleAuto, toggleAuto);
        Status = failed.Count == 0 ? $"{_actions.Count} hotkey(s) active." : "Not registered: " + string.Join("; ", failed);
        if (failed.Count > 0) Log.Warn("Hotkeys: " + Status);
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(_src.Handle, id);
        _actions.Clear(); _src.Dispose();
    }
}
