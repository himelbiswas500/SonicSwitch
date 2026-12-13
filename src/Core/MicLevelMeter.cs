using System;
using System.Runtime.InteropServices;

namespace SonicSwitch.Core;

/// <summary>
/// Live input level for the microphone test. A capture endpoint only reports levels while a stream is running, so this opens
/// a shared-mode capture stream (data is discarded, never recorded or stored) and reads the endpoint's peak meter.
/// Used only on the engine worker thread, and only while the test is running.
/// </summary>
internal sealed class MicLevelMeter : IDisposable
{
    static readonly Guid IidClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    static readonly Guid IidMeter = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    static readonly Guid IidCapture = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    IAudioClient? _client; IAudioMeterInformation? _meter; IAudioCaptureClient? _capture; IntPtr _format;
    int _bits, _channels; bool _isFloat;

    /// <summary>Why the last Start() failed (shown to the user), or null.</summary>
    public static string? LastError { get; private set; }

    public static MicLevelMeter? Start(string endpointId)
    {
        LastError = null;
        var m = new MicLevelMeter();
        IMMDeviceEnumerator? en = null; IMMDevice? dev = null; IntPtr pc = IntPtr.Zero, pm = IntPtr.Zero;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(endpointId, out dev);
            var ic = IidClient; dev.Activate(ref ic, 23, IntPtr.Zero, out pc);
            m._client = (IAudioClient)Marshal.GetObjectForIUnknown(pc);
            Marshal.ThrowExceptionForHR(m._client.GetMixFormat(out m._format));
            var session = Guid.Empty;
            Marshal.ThrowExceptionForHR(m._client.Initialize(0 /*shared*/, 0, 10_000_000, 0, m._format, ref session));
            m.ParseFormat();
            var ig = IidCapture; IntPtr pcap;
            if (m._client.GetService(ref ig, out pcap) >= 0 && pcap != IntPtr.Zero)
            {
                m._capture = (IAudioCaptureClient)Marshal.GetObjectForIUnknown(pcap); Marshal.Release(pcap);
            }
            Marshal.ThrowExceptionForHR(m._client.Start());
            var im = IidMeter; dev.Activate(ref im, 23, IntPtr.Zero, out pm);
            m._meter = (IAudioMeterInformation)Marshal.GetObjectForIUnknown(pm);
            return m;
        }
        catch (Exception ex)
        {
            int hr = ex is COMException ce ? ce.HResult : Marshal.GetHRForException(ex);
            LastError = hr == unchecked((int)0x80070005) ? "Windows is blocking microphone access for desktop apps (Settings > Privacy & security > Microphone)."
                      : hr == unchecked((int)0x8889000A) ? "The microphone is in exclusive use by another app."
                      : $"The microphone could not be opened (error 0x{hr:X8}).";
            Log.Warn($"Microphone test could not start: 0x{hr:X8} {ex.Message}"); m.Dispose(); return null;
        }
        finally
        {
            if (pc != IntPtr.Zero) Marshal.Release(pc);
            if (pm != IntPtr.Zero) Marshal.Release(pm);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (en != null) Marshal.ReleaseComObject(en);
        }
    }

    void ParseFormat()
    {
        // WAVEFORMATEX: tag(2) channels(2) rate(4) avgBytes(4) blockAlign(2) bits(2) cbSize(2) [extensible: valid(2) mask(4) subformat GUID]
        try
        {
            int tag = (ushort)Marshal.ReadInt16(_format, 0);
            _channels = Math.Max(1, (int)Marshal.ReadInt16(_format, 2));
            _bits = Marshal.ReadInt16(_format, 14);
            _isFloat = tag == 3 || (tag == 0xFFFE && (ushort)Marshal.ReadInt16(_format, 24) == 3);
        }
        catch { _bits = 0; }
    }

    /// <summary>Largest sample (0..1) in the audio captured since the last call. Also keeps the capture buffer drained.</summary>
    float DrainPeak()
    {
        float peak = 0f;
        var c = _capture; if (c == null || _bits == 0) return 0f;
        try
        {
            for (int guard = 0; guard < 64; guard++)
            {
                if (c.GetNextPacketSize(out uint packet) < 0 || packet == 0) break;
                if (c.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _) < 0) break;
                if ((flags & 2) == 0 && frames > 0)          // 2 = AUDCLNT_BUFFERFLAGS_SILENT
                {
                    int n = (int)frames * _channels;
                    for (int i = 0; i < n; i++)
                    {
                        float v;
                        if (_isFloat && _bits == 32) v = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, i * 4));
                        else if (_bits == 16) v = Marshal.ReadInt16(data, i * 2) / 32768f;
                        else if (_bits == 32) v = Marshal.ReadInt32(data, i * 4) / 2147483648f;
                        else if (_bits == 24) { int o = i * 3; int x = Marshal.ReadByte(data, o) | (Marshal.ReadByte(data, o + 1) << 8) | (Marshal.ReadByte(data, o + 2) << 16); if ((x & 0x800000) != 0) x |= unchecked((int)0xFF000000); v = x / 8388608f; }
                        else break;
                        v = Math.Abs(v); if (v > peak) peak = v;
                    }
                }
                c.ReleaseBuffer(frames);
            }
        }
        catch { }
        return Math.Clamp(peak, 0f, 1f);
    }

    public float Peak()
    {
        float meter = 0f;
        try { if (_meter != null && _meter.GetPeakValue(out float v) >= 0) meter = Math.Clamp(v, 0f, 1f); } catch { }
        return Math.Max(meter, DrainPeak());          // either source counts: some drivers leave the endpoint meter at 0
    }

    public void Dispose()
    {
        try { _client?.Stop(); } catch { }
        if (_format != IntPtr.Zero) { Marshal.FreeCoTaskMem(_format); _format = IntPtr.Zero; }
        if (_capture != null) { Marshal.ReleaseComObject(_capture); _capture = null; }
        if (_meter != null) { Marshal.ReleaseComObject(_meter); _meter = null; }
        if (_client != null) { Marshal.ReleaseComObject(_client); _client = null; }
    }
}
