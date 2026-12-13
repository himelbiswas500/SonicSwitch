using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SonicSwitch.Core;

/// <summary>
/// Small file logger: one file per day, identical-line collapsing, and user-controlled retention.
/// Old files are deleted by age (Settings.LogKeepDays) and the whole log folder is kept under Settings.LogMaxMB.
/// Never throws.
/// </summary>
internal static class Log
{
    /// <summary>Supplies the live settings (set once at startup; read lock-free).</summary>
    public static Func<Settings?>? Provider;

    /// <summary>Today's log file.</summary>
    public static string LogFile => Path.Combine(ConfigStore.Dir, $"sonicswitch-{DateTime.Now:yyyy-MM-dd}.log");

    static readonly object L = new();
    static string _last = ""; static int _repeat;
    static readonly Queue<string> _recent = new();
    static string _curFile = ""; static long _curSize;
    static DateTime _lastSweep = DateTime.MinValue;

    /// <summary>Last 30 warnings/errors (for the Diagnostics page).</summary>
    public static string[] Recent { get { lock (L) return _recent.ToArray(); } }

    public static void Info(string m) => Write("INFO ", m);
    public static void Warn(string m) => Write("WARN ", m);
    public static void Error(string m, Exception? ex = null) => Write("ERROR", ex == null ? m : m + " :: " + ex);

    static bool IsLogFile(string path)
    {
        var n = Path.GetFileName(path);
        return n.StartsWith("sonicswitch", StringComparison.OrdinalIgnoreCase) && n.Contains(".log", StringComparison.OrdinalIgnoreCase);
    }

    static (bool enabled, int days, long maxBytes) Limits()
    {
        var s = Provider?.Invoke();
        if (s == null) return (true, 7, 50L * 1024 * 1024);
        return (s.LogEnabled, Math.Clamp(s.LogKeepDays, 1, 365), Math.Clamp(s.LogMaxMB, 1, 10240) * 1024L * 1024);
    }

    static void Write(string level, string msg)
    {
        lock (L)
        {
            try
            {
                if (level != "INFO ") { _recent.Enqueue($"{DateTime.Now:HH:mm:ss} {level} {msg}"); while (_recent.Count > 30) _recent.Dequeue(); }
                var (enabled, _, maxBytes) = Limits();
                if (!enabled) return;
                if (msg == _last) { _repeat++; return; }
                Directory.CreateDirectory(ConfigStore.Dir);
                if (DateTime.UtcNow - _lastSweep > TimeSpan.FromSeconds(30)) SweepCore();
                if (_repeat > 0) Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} (previous message repeated {_repeat}x)\n");
                _repeat = 0; _last = msg;
                Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}\n");
                if (_curSize > maxBytes) SweepCore();
            }
            catch { /* logging must never break the app */ }
        }
    }

    static void Append(string text)
    {
        var f = LogFile;
        if (f != _curFile) { _curFile = f; _curSize = File.Exists(f) ? new FileInfo(f).Length : 0; }
        File.AppendAllText(f, text);
        _curSize += text.Length;
    }

    /// <summary>Applies the retention rules now. Returns how many files were deleted.</summary>
    public static int SweepNow() { lock (L) { try { return SweepCore(); } catch { return 0; } } }

    /// <summary>Deletes every log file (today's file is recreated on the next message).</summary>
    public static void DeleteAll()
    {
        lock (L)
        {
            try { foreach (var p in Directory.EnumerateFiles(ConfigStore.Dir).Where(IsLogFile).ToList()) { try { File.Delete(p); } catch { } } }
            catch { }
            _curFile = ""; _curSize = 0; _last = ""; _repeat = 0;
        }
    }

    /// <summary>The end of today's log (at most maxBytes), for exports.</summary>
    public static string ReadTail(int maxBytes)
    {
        lock (L)
        {
            try
            {
                var f = LogFile; if (!File.Exists(f)) return "(no log)";
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length > maxBytes) fs.Seek(-maxBytes, SeekOrigin.End);
                using var r = new StreamReader(fs); return r.ReadToEnd();
            }
            catch { return "(log could not be read)"; }
        }
    }

    /// <summary>Total size in bytes of all SonicSwitch log files.</summary>
    public static long TotalBytes()
    {
        try { return Directory.Exists(ConfigStore.Dir) ? Directory.EnumerateFiles(ConfigStore.Dir).Where(IsLogFile).Sum(p => new FileInfo(p).Length) : 0; }
        catch { return 0; }
    }

    static int SweepCore()
    {
        _lastSweep = DateTime.UtcNow;
        int deleted = 0;
        var (_, days, maxBytes) = Limits();
        if (!Directory.Exists(ConfigStore.Dir)) return 0;
        var current = LogFile;

        // A single file bigger than the whole budget (e.g. a very noisy day): keep it as ".old" and start fresh.
        try
        {
            if (File.Exists(current) && new FileInfo(current).Length > maxBytes)
            {
                File.Move(current, current + ".old", true);
                _curSize = 0; deleted++;
            }
        }
        catch { }

        var files = Directory.EnumerateFiles(ConfigStore.Dir).Where(IsLogFile)
            .Select(p => new FileInfo(p)).OrderBy(f => f.LastWriteTime).ToList();

        // 1) age
        var cutoff = DateTime.Now.AddDays(-days);
        foreach (var f in files.ToList())
        {
            if (string.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase)) continue;
            if (f.LastWriteTime < cutoff) { try { f.Delete(); files.Remove(f); deleted++; } catch { } }
        }
        // 2) total size: oldest first, never today's file
        long total = files.Sum(f => f.Length);
        foreach (var f in files.ToList())
        {
            if (total <= maxBytes) break;
            if (string.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase)) continue;
            try { total -= f.Length; f.Delete(); files.Remove(f); deleted++; } catch { }
        }
        return deleted;
    }
}
