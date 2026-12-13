using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SonicSwitch.Core;

/// <summary>Read-only environment checks for the Diagnostics "health check". Nothing here changes any setting.</summary>
internal static class HealthChecks
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }

    /// <summary>True = running, false = installed but not running, null = could not be read.</summary>
    public static bool? ServiceRunning(string name)
    {
        IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, 0x1);                 // SC_MANAGER_CONNECT
            if (scm == IntPtr.Zero) return null;
            svc = OpenServiceW(scm, name, 0x4);                    // SERVICE_QUERY_STATUS
            if (svc == IntPtr.Zero) return null;
            if (!QueryServiceStatus(svc, out var st)) return null;
            return st.CurrentState == 4;                           // SERVICE_RUNNING
        }
        catch { return null; }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    /// <summary>A message when Windows privacy settings block microphone access for desktop apps, otherwise null.</summary>
    public static string? MicrophoneAccess()
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(path))
                if (string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase))
                    return "Microphone access is turned off for this whole PC. Turn it on in Settings > Privacy & security > Microphone.";
            using (var k = Registry.CurrentUser.OpenSubKey(path))
                if (string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase))
                    return "Microphone access is turned off for your account. Turn it on in Settings > Privacy & security > Microphone.";
            using (var k = Registry.CurrentUser.OpenSubKey(path + @"\NonPackaged"))
                if (string.Equals(k?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase))
                    return "Desktop apps are not allowed to use the microphone. Turn on \"Let desktop apps access your microphone\" in Settings > Privacy & security > Microphone.";
        }
        catch { }
        return null;
    }

    /// <summary>null = startup entry fine or not present; otherwise a description of what is wrong with it.</summary>
    public static string? StartupProblem()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            var v = k?.GetValue("SonicSwitch") as string;
            if (string.IsNullOrWhiteSpace(v)) return "\"Start with Windows\" is on but the startup entry is missing. Toggle the setting off and on to recreate it.";
            v = v.Trim();
            string exe = v.StartsWith('"') ? v.Substring(1, Math.Max(0, v.IndexOf('"', 1) - 1)) : v.Split(' ')[0];
            return File.Exists(exe) ? null : "The startup entry points to a file that no longer exists (" + exe + "). Toggle \"Start with Windows\" off and on to fix it.";
        }
        catch { return null; }
    }

    /// <summary>null = the settings folder is writable.</summary>
    public static string? ConfigFolderProblem()
    {
        try
        {
            Directory.CreateDirectory(ConfigStore.Dir);
            var p = Path.Combine(ConfigStore.Dir, ".write-test");
            File.WriteAllText(p, "ok"); File.Delete(p);
            return null;
        }
        catch (Exception ex) { return "SonicSwitch cannot write to its settings folder (" + ex.Message + "). Changes will not be saved."; }
    }
}
