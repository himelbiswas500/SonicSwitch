using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SonicSwitch.Core;

/// <summary>
/// Event-driven watcher for the Windows Audio service (Audiosrv) using NotifyServiceStatusChange.
/// The thread sleeps alertably (zero CPU) and is woken by the OS only when the service starts or stops.
/// </summary>
internal sealed class AudioServiceWatcher : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatusProcess { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags; }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceNotify
    {
        public uint Version; public IntPtr Callback; public IntPtr Context; public uint NotificationStatus;
        public ServiceStatusProcess ServiceStatus; public uint NotificationTriggered; public IntPtr ServiceNames;
    }

    delegate void NotifyCallback(IntPtr parameter);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll")] static extern uint NotifyServiceStatusChangeW(IntPtr service, uint mask, IntPtr notify);
    [DllImport("kernel32.dll")] static extern uint SleepEx(uint ms, [MarshalAs(UnmanagedType.Bool)] bool alertable);

    const uint StateRunning = 4, MaskRunning = 0x8, MaskStopped = 0x10;

    readonly Action<bool> _onChange;
    readonly NotifyCallback _cb;            // kept alive for the native side
    IntPtr _buf, _svc;
    volatile bool _disposed;

    public AudioServiceWatcher(Action<bool> onRunningChanged)
    {
        _onChange = onRunningChanged;
        _cb = OnNotify;
    }

    public void Start()
    {
        var t = new Thread(Run) { IsBackground = true, Name = "AudiosrvWatcher" };
        t.Start();
    }

    void Run()
    {
        try
        {
            var scm = OpenSCManagerW(null, null, 0x1);
            if (scm == IntPtr.Zero) return;
            _svc = OpenServiceW(scm, "Audiosrv", 0x4);
            if (_svc == IntPtr.Zero) return;
            _buf = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceNotify>());
            Arm(MaskStopped);                       // assume running; a STOPPED trigger fires at once if not
            while (!_disposed) SleepEx(uint.MaxValue, true);
        }
        catch { /* watcher is a best-effort extra; device events still work without it */ }
    }

    void Arm(uint mask)
    {
        var n = new ServiceNotify { Version = 2, Callback = Marshal.GetFunctionPointerForDelegate(_cb) };
        Marshal.StructureToPtr(n, _buf, false);
        NotifyServiceStatusChangeW(_svc, mask, _buf);
    }

    void OnNotify(IntPtr parameter)
    {
        if (_disposed) return;
        var n = Marshal.PtrToStructure<ServiceNotify>(parameter);
        bool running = n.ServiceStatus.CurrentState == StateRunning;
        Arm(running ? MaskStopped : MaskRunning);   // always wait for the opposite transition -> never spins
        try { _onChange(running); } catch { }
    }

    public void Dispose() { _disposed = true; }
}
