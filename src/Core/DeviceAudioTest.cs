using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SonicSwitch.Core;

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

internal readonly struct AudioFmt
{
    public readonly int Rate, Channels, Bits, BlockAlign; public readonly bool IsFloat;
    public AudioFmt(int rate, int channels, int bits, int blockAlign, bool isFloat) { Rate = rate; Channels = channels; Bits = bits; BlockAlign = blockAlign; IsFloat = isFloat; }
}

/// <summary>Shared COM helpers for the per-device tone and live-monitor features. Nothing here changes any Windows setting.</summary>
internal static class DeviceAudio
{
    public static readonly Guid IidClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static readonly Guid IidRender = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    public static readonly Guid IidCapture = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    public static IAudioClient Open(IMMDevice dev)
    {
        var g = IidClient; dev.Activate(ref g, 23, IntPtr.Zero, out IntPtr p);
        try { return (IAudioClient)Marshal.GetObjectForIUnknown(p); } finally { Marshal.Release(p); }
    }

    public static T Service<T>(IAudioClient c, Guid iid) where T : class
    {
        var g = iid; Marshal.ThrowExceptionForHR(c.GetService(ref g, out IntPtr p));
        try { return (T)Marshal.GetObjectForIUnknown(p); } finally { Marshal.Release(p); }
    }

    /// <summary>Reads a WAVEFORMATEX / WAVEFORMATEXTENSIBLE block.</summary>
    public static AudioFmt Parse(IntPtr f)
    {
        int tag = (ushort)Marshal.ReadInt16(f, 0);
        int ch = Math.Max(1, (int)Marshal.ReadInt16(f, 2));
        int rate = Marshal.ReadInt32(f, 4);
        int block = (ushort)Marshal.ReadInt16(f, 12);
        int bits = Marshal.ReadInt16(f, 14);
        bool isFloat = tag == 3 || (tag == 0xFFFE && (ushort)Marshal.ReadInt16(f, 24) == 3);
        return new AudioFmt(rate, ch, bits, block, isFloat);
    }

    public static string Describe(Exception ex, string what)
    {
        int hr = ex is COMException ce ? ce.HResult : Marshal.GetHRForException(ex);
        if (hr == unchecked((int)0x80070005)) return what + ": Windows denied access to the device (for a microphone, check Settings > Privacy & security > Microphone).";
        if (hr == unchecked((int)0x88890004)) return what + ": the device was disconnected or changed.";
        if (hr == unchecked((int)0x8889000A)) return what + ": the device is in exclusive use by another app.";
        if (ex is NotSupportedException) return what + ": " + ex.Message;
        return $"{what} (error 0x{hr:X8}).";
    }
}

/// <summary>Plays the same short 660 Hz tone as the Tools page, but on one chosen playback device.</summary>
internal static class DeviceTone
{
    static int _busy;

    /// <summary>Blocking (about one second): call from a worker thread. Returns an error message, or null on success.</summary>
    public static string? Play(string endpointId)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return null;      // one tone at a time
        IMMDeviceEnumerator? en = null; IMMDevice? dev = null; IAudioClient? cl = null; IAudioRenderClient? rc = null; IntPtr fmt = IntPtr.Zero;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(endpointId, out dev);
            cl = DeviceAudio.Open(dev);
            Marshal.ThrowExceptionForHR(cl.GetMixFormat(out fmt));
            var f = DeviceAudio.Parse(fmt);
            if (!(f.Bits == 16 || f.Bits == 24 || f.Bits == 32)) throw new NotSupportedException("unsupported sample format (" + f.Bits + " bit)");
            var session = Guid.Empty;
            Marshal.ThrowExceptionForHR(cl.Initialize(0, 0, 10_000_000, 0, fmt, ref session));
            Marshal.ThrowExceptionForHR(cl.GetBufferSize(out uint total));
            rc = DeviceAudio.Service<IAudioRenderClient>(cl, DeviceAudio.IidRender);
            uint frames = Math.Min(total, (uint)(f.Rate * 0.7));
            Marshal.ThrowExceptionForHR(rc.GetBuffer(frames, out IntPtr data));
            for (int i = 0; i < frames; i++)
            {
                double t = i / (double)f.Rate, env = Math.Max(0.0, Math.Min(1.0, Math.Min(t / 0.03, (0.7 - t) / 0.08)));   // fade in/out: no click
                double v = Math.Sin(2 * Math.PI * 660 * t) * env * 0.35;
                for (int c = 0; c < f.Channels; c++) Put(data, (long)i * f.Channels + c, f, v);
            }
            Marshal.ThrowExceptionForHR(rc.ReleaseBuffer(frames, 0));
            Marshal.ThrowExceptionForHR(cl.Start());
            Thread.Sleep((int)(frames * 1000.0 / f.Rate) + 150);
            cl.Stop();
            return null;
        }
        catch (Exception ex)
        {
            var msg = DeviceAudio.Describe(ex, "The test tone could not be played");
            Log.Warn(msg + " " + ex.Message);
            return msg;
        }
        finally
        {
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            if (rc != null) Marshal.ReleaseComObject(rc);
            if (cl != null) Marshal.ReleaseComObject(cl);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (en != null) Marshal.ReleaseComObject(en);
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    static void Put(IntPtr data, long index, AudioFmt f, double v)
    {
        if (f.Bits == 32 && f.IsFloat) Marshal.WriteInt32(data, (int)(index * 4), BitConverter.SingleToInt32Bits((float)v));
        else if (f.Bits == 32) Marshal.WriteInt32(data, (int)(index * 4), (int)(v * int.MaxValue));
        else if (f.Bits == 24)
        {
            int s = (int)(v * 8388607.0); int o = (int)(index * 3);
            Marshal.WriteByte(data, o, (byte)(s & 0xFF)); Marshal.WriteByte(data, o + 1, (byte)((s >> 8) & 0xFF)); Marshal.WriteByte(data, o + 2, (byte)((s >> 16) & 0xFF));
        }
        else Marshal.WriteInt16(data, (int)(index * 2), (short)(v * short.MaxValue));
    }
}

/// <summary>
/// "Listen live": copies a microphone to the current default playback device while it runs. Audio is never stored or sent anywhere,
/// no Windows setting is touched (unlike "Listen to this device"), and everything stops when this object is disposed or the app closes.
/// </summary>
internal sealed class LiveMonitor : IDisposable
{
    Thread? _t; volatile bool _stop; string? _error; bool _disposed;
    readonly ManualResetEventSlim _ready = new(false);

    /// <summary>Raised on a background thread if monitoring ends by itself (device unplugged, audio service restarted).</summary>
    public event Action? Stopped;

    public static LiveMonitor? Start(string micId, out string? error)
    {
        var m = new LiveMonitor();
        m._t = new Thread(() => m.Run(micId)) { IsBackground = true, Name = "LiveMonitor" };
        m._t.Start();
        bool ok = m._ready.Wait(4000);
        error = m._error ?? (ok ? null : "Timed out while opening the microphone.");
        if (error != null) { m.Dispose(); return null; }
        return m;
    }

    void Run(string micId)
    {
        IMMDeviceEnumerator? en = null; IMMDevice? cdev = null, rdev = null; IAudioClient? cap = null, ren = null;
        IAudioCaptureClient? cc = null; IAudioRenderClient? rc = null; IntPtr fmt = IntPtr.Zero;
        bool started = false, fail = false; uint total = 0; AudioFmt f = default;
        try
        {
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                en.GetDevice(micId, out cdev);
                en.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out rdev);
                cap = DeviceAudio.Open(cdev); ren = DeviceAudio.Open(rdev);
                Marshal.ThrowExceptionForHR(cap.GetMixFormat(out fmt));
                f = DeviceAudio.Parse(fmt);
                var s1 = Guid.Empty; Marshal.ThrowExceptionForHR(cap.Initialize(0, 0, 1_000_000, 0, fmt, ref s1));
                // 0x88000000 = AUTOCONVERTPCM | SRC_DEFAULT_QUALITY: Windows converts the microphone's format to the output's format for us.
                var s2 = Guid.Empty; Marshal.ThrowExceptionForHR(ren.Initialize(0, 0x88000000, 1_000_000, 0, fmt, ref s2));
                Marshal.ThrowExceptionForHR(ren.GetBufferSize(out total));
                cc = DeviceAudio.Service<IAudioCaptureClient>(cap, DeviceAudio.IidCapture);
                rc = DeviceAudio.Service<IAudioRenderClient>(ren, DeviceAudio.IidRender);
                uint pre = (uint)Math.Min(total, (uint)(f.Rate / 50));      // 20 ms of silence so the first packets do not underrun
                if (pre > 0 && rc.GetBuffer(pre, out _) >= 0) rc.ReleaseBuffer(pre, 2);
                Marshal.ThrowExceptionForHR(cap.Start());
                Marshal.ThrowExceptionForHR(ren.Start());
                started = true;
                _ready.Set();
            }
            catch (Exception ex)
            {
                _error = DeviceAudio.Describe(ex, "Could not listen to this microphone");
                Log.Warn(_error + " " + ex.Message);
                _ready.Set();
                return;
            }

            var tmp = new byte[0];
            while (!_stop && !fail)
            {
                if (cc!.GetNextPacketSize(out uint pkt) < 0) { fail = true; break; }
                while (pkt > 0 && !_stop)
                {
                    if (cc.GetBuffer(out IntPtr src, out uint frames, out uint flags, out _, out _) < 0) { fail = true; break; }
                    bool silent = (flags & 2) != 0;                              // AUDCLNT_BUFFERFLAGS_SILENT
                    if (ren!.GetCurrentPadding(out uint padding) < 0) { cc.ReleaseBuffer(frames); fail = true; break; }
                    uint n = Math.Min(frames, total > padding ? total - padding : 0);
                    if (n > 0)
                    {
                        if (rc!.GetBuffer(n, out IntPtr dst) < 0) { cc.ReleaseBuffer(frames); fail = true; break; }
                        int bytes = (int)n * f.BlockAlign;
                        if (silent) rc.ReleaseBuffer(n, 2);
                        else
                        {
                            if (tmp.Length < bytes) tmp = new byte[bytes];
                            Marshal.Copy(src, tmp, 0, bytes); Marshal.Copy(tmp, 0, dst, bytes);
                            rc.ReleaseBuffer(n, 0);
                        }
                    }
                    cc.ReleaseBuffer(frames);
                    if (cc.GetNextPacketSize(out pkt) < 0) { fail = true; break; }
                }
                if (!fail) Thread.Sleep(8);
            }
        }
        catch (Exception ex) { Log.Warn("Live listen stopped: " + ex.Message); }
        finally
        {
            try { if (started) { cap?.Stop(); ren?.Stop(); } } catch { }
            if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
            foreach (var o in new object?[] { rc, cc, ren, cap, rdev, cdev, en }) { try { if (o != null) Marshal.ReleaseComObject(o); } catch { } }
            if (!_stop) { try { Stopped?.Invoke(); } catch { } }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _stop = true;
        try { _t?.Join(2000); } catch { }
    }
}
