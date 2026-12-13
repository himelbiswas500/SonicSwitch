using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SonicSwitch.Core;

internal sealed record DeviceSnapshot(string Id, string Name, string Maker, string Kind, bool IsVirtual, uint State);

/// <summary>Thin, stateless wrapper over the Core Audio calls we need. Every call creates and releases its own COM objects.</summary>
internal static class CoreAudio
{
    public const uint Active = 1, Disabled = 2, NotPresent = 4, Unplugged = 8, All = 0xF;

    static readonly Guid DevFmt = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    static readonly PropertyKey FriendlyName = new(DevFmt, 14);
    static readonly PropertyKey Manufacturer = new(DevFmt, 13);
    static readonly PropertyKey EnumeratorName = new(DevFmt, 24);
    static readonly PropertyKey AdapterName = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);
    static readonly PropertyKey FormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);

    // Static properties (name, bus, maker...) rarely change; reading ~20 property stores on every event is the slow part
    // of an enumeration, so they are cached by endpoint ID. State is always read live. Cleared by Refresh.
    sealed record Props(string Name, string Maker, string Kind, bool Virt);
    static readonly ConcurrentDictionary<string, Props> PropCache = new();
    public static void ClearCache() => PropCache.Clear();

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant pv);

    static void Release(object? o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }

    public static List<DeviceSnapshot> Enumerate(EDataFlow flow)
    {
        var list = new List<DeviceSnapshot>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        IMMDeviceCollection? coll = null;
        try
        {
            en.EnumAudioEndpoints(flow, All, out coll);
            coll.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                IMMDevice? dev = null;
                try { coll.Item(i, out dev); list.Add(Read(dev)); }
                catch { /* skip a device that vanishes mid-enumeration */ }
                finally { Release(dev); }
            }
        }
        finally { Release(coll); Release(en); }
        return list;
    }

    static DeviceSnapshot Read(IMMDevice dev)
    {
        dev.GetId(out string id);
        dev.GetState(out uint state);
        if (PropCache.TryGetValue(id, out var cached)) return new DeviceSnapshot(id, cached.Name, cached.Maker, cached.Kind, cached.Virt, state);
        string name = "", adapter = "", maker = "", enumerator = "";
        uint form = uint.MaxValue;
        IPropertyStore? store = null;
        try
        {
            dev.OpenPropertyStore(0, out store);
            name = Str(store, FriendlyName);
            adapter = Str(store, AdapterName);
            maker = Str(store, Manufacturer);
            enumerator = Str(store, EnumeratorName);
            form = UInt(store, FormFactor);
        }
        catch { /* properties can be unreadable for ghost endpoints */ }
        finally { Release(store); }

        if (string.IsNullOrWhiteSpace(name)) name = string.IsNullOrWhiteSpace(adapter) ? "Unknown audio device" : adapter;
        var (kind, virt) = Classify(name, adapter, enumerator, form);
        if (string.IsNullOrWhiteSpace(maker) || maker.StartsWith("(", StringComparison.Ordinal)) maker = adapter;
        if (name != "Unknown audio device") PropCache[id] = new Props(name, maker, kind, virt);
        return new DeviceSnapshot(id, name, maker, kind, virt, state);
    }

    static string Str(IPropertyStore s, PropertyKey k)
    {
        s.GetValue(ref k, out PropVariant pv);
        try { return pv.vt == 31 && pv.ptr != IntPtr.Zero ? Marshal.PtrToStringUni(pv.ptr) ?? "" : ""; }
        finally { PropVariantClear(ref pv); }
    }

    static uint UInt(IPropertyStore s, PropertyKey k)
    {
        s.GetValue(ref k, out PropVariant pv);
        try { return pv.vt == 19 ? (uint)(ulong)pv.ptr.ToInt64() : uint.MaxValue; }
        finally { PropVariantClear(ref pv); }
    }

    static bool Has(string hay, params string[] needles)
    {
        foreach (var n in needles) if (hay.Contains(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Best-effort classification (heuristics on names + bus + form factor).
    static (string kind, bool virt) Classify(string name, string adapter, string enumerator, uint form)
    {
        string all = name + " " + adapter;
        bool virt = enumerator.StartsWith("ROOT", StringComparison.OrdinalIgnoreCase) || Has(all, "virtual", "sonar", "vb-audio", "voicemeeter", "cable input", "cable output",
                        "wave link", "nvidia broadcast", "droidcam", "steam streaming", "loopback");
        if (virt) return ("Virtual", true);
        if (enumerator.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) || Has(all, "bluetooth", "hands-free", "buds", "airpods"))
            return ("Bluetooth", false);
        if (Has(all, "hdmi")) return ("HDMI", false);
        if (Has(all, "displayport", "display audio", "nvidia high definition", "amd high definition") || form == 10)
            return ("DisplayPort / Display", false);
        if (enumerator.StartsWith("USB", StringComparison.OrdinalIgnoreCase) || Has(all, "usb")) return ("USB", false);
        if (enumerator.StartsWith("HDAUDIO", StringComparison.OrdinalIgnoreCase) || Has(all, "realtek", "high definition audio", "conexant"))
            return ("Onboard", false);
        return ("Audio", false);
    }

    // --------- read-only diagnostics: find out which endpoint properties differ between devices ---------

    static string Describe(PropVariant pv) => pv.vt switch
    {
        31 => "\"" + (pv.ptr == IntPtr.Zero ? "" : Marshal.PtrToStringUni(pv.ptr)) + "\"",
        19 => ((uint)(ulong)pv.ptr.ToInt64()).ToString(),
        3 => ((int)pv.ptr.ToInt64()).ToString(),
        11 => ((short)pv.ptr.ToInt64() != 0).ToString(),
        65 => "(blob)",
        _ => "(vt=" + pv.vt + ")"
    };

    /// <summary>Dumps every property of every endpoint plus the matching MMDevices registry values. Strictly read-only.</summary>
    public static string DumpEndpoints()
    {
        var sb = new StringBuilder();
        foreach (var flow in new[] { EDataFlow.Render, EDataFlow.Capture })
        {
            sb.AppendLine($"################ {flow} ################");
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDeviceCollection? coll = null;
            try
            {
                en.EnumAudioEndpoints(flow, All, out coll);
                coll.GetCount(out uint n);
                for (uint i = 0; i < n; i++)
                {
                    IMMDevice? dev = null; IPropertyStore? store = null;
                    try
                    {
                        coll.Item(i, out dev); dev.GetId(out string id); dev.GetState(out uint st);
                        sb.AppendLine($"\n=== {id}  (state {st})");
                        dev.OpenPropertyStore(0, out store);
                        store.GetCount(out uint pc);
                        for (uint p = 0; p < pc; p++)
                        {
                            try
                            {
                                store.GetAt(p, out PropertyKey key);
                                store.GetValue(ref key, out PropVariant pv);
                                try { sb.AppendLine($"  {key.fmtid},{key.pid} = {Describe(pv)}"); } finally { PropVariantClear(ref pv); }
                            }
                            catch (Exception ex) { sb.AppendLine($"  property {p}: {ex.Message}"); }
                        }
                        DumpRegistry(sb, flow, id);
                    }
                    catch (Exception ex) { sb.AppendLine("  device failed: " + ex.Message); }
                    finally { Release(store); Release(dev); }
                }
            }
            finally { Release(coll); Release(en); }
        }
        return sb.ToString();
    }

    static void DumpRegistry(StringBuilder sb, EDataFlow flow, string id)
    {
        try
        {
            string guid = id.Substring(id.LastIndexOf('.') + 1);
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}\{guid}");
            if (key == null) { sb.AppendLine("  [registry] key not found"); return; }
            foreach (var name in key.GetValueNames()) sb.AppendLine($"  [registry] {name} = {Fmt(key.GetValue(name), key.GetValueKind(name))}");
            using var props = key.OpenSubKey("Properties");
            if (props != null)
                foreach (var name in props.GetValueNames()) sb.AppendLine($"  [registry Properties] {name} = {Fmt(props.GetValue(name), props.GetValueKind(name))}");
        }
        catch (Exception ex) { sb.AppendLine("  [registry] " + ex.Message); }
    }

    static string Fmt(object? v, RegistryValueKind k)
    {
        if (v is byte[] b)
        {
            if (b.Length > 8 && b[0] == 0x1F && b[1] == 0) return "\"" + Encoding.Unicode.GetString(b, 8, b.Length - 8).TrimEnd('\0') + "\" (string)";
            return "hex " + BitConverter.ToString(b, 0, Math.Min(b.Length, 24)) + (b.Length > 24 ? "\u2026" : "");
        }
        return $"{v} ({k})";
    }

    public static string? GetDefaultId(ERole role, EDataFlow flow = EDataFlow.Render)
    {
        IMMDeviceEnumerator? en = null; IMMDevice? dev = null;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDefaultAudioEndpoint(flow, role, out dev);
            dev.GetId(out string id);
            return id;
        }
        catch { return null; }   // E_NOTFOUND when no device / audio service down
        finally { Release(dev); Release(en); }
    }

    /// <summary>Show/hide an endpoint in Windows' Sound picker without disabling it (IPolicyConfig::SetEndpointVisibility).</summary>
    public static void SetVisibility(string id, bool visible)
    {
        var pc = (IPolicyConfig)new PolicyConfigClient();
        try { int hr = pc.SetEndpointVisibility(id, visible); if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        finally { Release(pc); }
    }

    /// <summary>Makes the endpoint the default for the given roles. Throws if Windows refuses.</summary>
    public static void SetDefault(string id, IEnumerable<ERole> roles)
    {
        var pc = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            foreach (var r in roles)
            {
                int hr = pc.SetDefaultEndpoint(id, r);
                if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            }
        }
        finally { Release(pc); }
    }
}
