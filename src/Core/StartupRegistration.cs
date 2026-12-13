using System;
using Microsoft.Win32;

namespace SonicSwitch.Core;

/// <summary>"Start with Windows" via the per-user Run key (no service, no scheduled task).</summary>
internal static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "SonicSwitch";

    public static void Apply(bool enabled)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            k.DeleteValue("AudioPriority", false);     // value name used by development builds
            if (enabled) k.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue(ValueName, false);
        }
        catch { /* policy-restricted registry: ignore */ }
    }
}
