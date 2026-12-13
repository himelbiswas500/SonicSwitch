using System;
using System.Collections.Generic;
using System.Linq;

namespace SonicSwitch.Core;

/// <summary>One remembered playback endpoint. List order in <see cref="AppConfig.Devices"/> is the priority.</summary>
public sealed class DeviceRecord
{
    public string Id { get; set; } = "";          // stable Windows endpoint ID
    public string Name { get; set; } = "";        // last Windows friendly name
    public string? CustomName { get; set; }
    public bool Enabled { get; set; } = true;     // included in automatic selection
    public bool IsVirtual { get; set; }
    public string Kind { get; set; } = "Audio";
    public string Maker { get; set; } = "";
    public bool HiddenInWindows { get; set; }      // hidden from Windows' sound picker (device stays enabled)
    public bool VolumeLock { get; set; }          // keep this device's volume at Volume
    public int? Volume { get; set; }              // per-device preferred volume (0-100); null = use the global preference
    public bool Pinned { get; set; }              // stays in the list, in its slot, while disconnected (earphones you connect now and then)
    public bool AutoPinned { get; set; }          // automatic pinning already happened once, so unpinning by hand sticks
}

public sealed class Settings
{
    // General
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; } = true;
    public bool CloseToTray { get; set; } = true;

    // Switching
    public bool AutoSwitch { get; set; } = true;
    public bool AutoSwitchMic { get; set; } = true;       // automatic default-microphone switching from the input priority list
    public bool SkipBluetoothMic { get; set; } = true;          // never pick a Bluetooth microphone automatically (avoids the switch to call-quality audio)

    // Device list
    public bool AutoPinBluetooth { get; set; } = true;     // Bluetooth earphones/headphones you connect stay in the list while disconnected
    public bool HideHandsFreeOutputs { get; set; } = true; // hide the extra call-quality "Hands-Free" playback entries of Bluetooth headsets

    // Device list filters (per tab). Disconnected and disabled are independent.
    public bool OutShowDisconnected { get; set; }
    public bool OutShowDisabled { get; set; }
    public bool InShowDisconnected { get; set; }
    public bool InShowDisabled { get; set; }

    // Startup
    public int StartupDelaySeconds { get; set; }          // 0-120; delays the first switch only, monitoring starts immediately

    // Volume lock (each device has its own lock and level; see DeviceRecord)
    public bool RestoreVolumeOnSwitch { get; set; }

    // Global hotkeys (RegisterHotKey; empty = unassigned). Off by default so nothing conflicts until you opt in.
    public bool HotkeysEnabled { get; set; }
    public string HotkeyToggleAuto { get; set; } = "Ctrl+Alt+A";

    // Logging (retention): old files are deleted by age, and the log folder is kept under the size limit
    public bool LogEnabled { get; set; } = true;
    public int LogKeepDays { get; set; } = 7;             // 1-365
    public int LogMaxMB { get; set; } = 50;               // 1-10240, total for all log files

    // Notifications
    public bool Notifications { get; set; } = true;
    public bool NotifyOnlyWhenWindowHidden { get; set; } = true;
}

/// <summary>A saved priority arrangement: device order and which devices take part in automatic selection.</summary>
public sealed class Profile
{
    public string Name { get; set; } = "";
    public List<string> OutputOrder { get; set; } = new();
    public List<string> InputOrder { get; set; } = new();
    public List<string> DisabledOutputs { get; set; } = new();
    public List<string> DisabledInputs { get; set; } = new();
}

public sealed class AppConfig
{
    public List<Profile> Profiles { get; set; } = new();
    public int Version { get; set; } = 1;
    public Settings Settings { get; set; } = new();
    public List<DeviceRecord> Devices { get; set; } = new();
    public List<DeviceRecord> Capture { get; set; } = new();
    public List<string> Ignored { get; set; } = new();     // devices the user removed while disconnected; they return when they connect again
}

/// <summary>Pure priority logic (no Windows dependencies, unit-tested).</summary>
public static class PriorityResolver
{
    public static bool Eligible(DeviceRecord d, ISet<string> activeIds) => d.Enabled && activeIds.Contains(d.Id);

    /// <summary>The highest-priority device that is enabled and connected, or null when none is available. The list order is the only rule.</summary>
    public static DeviceRecord? Pick(IReadOnlyList<DeviceRecord> ordered, ISet<string> activeIds) =>
        ordered.FirstOrDefault(d => Eligible(d, activeIds));
}

/// <summary>Small pure helpers about device naming.</summary>
public static class DeviceRules
{
    /// <summary>Bluetooth call-quality ("Hands-Free") entries of a headset. Heuristic on the Windows name.</summary>
    public static bool IsHandsFree(string? name) =>
        !string.IsNullOrEmpty(name) && (name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
                                        || name.Contains("Hands Free", StringComparison.OrdinalIgnoreCase)
                                        || name.Contains("AG Audio", StringComparison.OrdinalIgnoreCase));
}
