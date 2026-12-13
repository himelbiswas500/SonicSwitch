using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SonicSwitch.Core;

/// <summary>JSON config in %AppData%. Writes are coalesced (one write ~1 s after the last change) and atomic.</summary>
internal sealed class ConfigStore : IDisposable
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonicSwitch");
    public static readonly string FilePath = Path.Combine(Dir, "config.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    readonly Timer _timer;
    public readonly object Sync = new();
    public AppConfig Config { get; set; }

    /// <summary>One-time import of settings saved by development builds (their folder was named AudioPriority).</summary>
    static void MigrateOldData()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioPriority", "config.json");
            if (!File.Exists(FilePath) && File.Exists(old)) { Directory.CreateDirectory(Dir); File.Copy(old, FilePath); }
        }
        catch { /* best effort */ }
    }

    public ConfigStore()
    {
        MigrateOldData();
        Config = Load();
        _timer = new Timer(_ => SaveNow(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Loads config.json; if it is damaged, falls back to the last good copy (config.json.bak) so the priority order is never lost.</summary>
    static AppConfig Load()
    {
        foreach (var path in new[] { FilePath, FilePath + ".bak" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json);
                if (cfg != null) return cfg;
            }
            catch
            {
                if (path == FilePath) { try { File.Move(FilePath, FilePath + ".bad", true); } catch { /* ignore */ } }
            }
        }
        return new AppConfig();
    }

    public void ScheduleSave(int delayMs = 1000)
    {
        try { _timer.Change(delayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    public void SaveNow()
    {
        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Config, Json));
                try { if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 0) File.Copy(FilePath, FilePath + ".bak", true); } catch { /* best effort */ }
                File.Move(tmp, FilePath, true);
            }
            catch { /* disk problems must never crash the tray app */ }
        }
    }

    /// <summary>Copies config.json to backups\ before any destructive action (import, reset, forget). Keeps the newest 8.</summary>
    public string? Backup(string reason)
    {
        lock (Sync)
        {
            try
            {
                SaveNow();
                var dir = Path.Combine(Dir, "backups"); Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"config-{DateTime.Now:yyyyMMdd-HHmmss}-{reason}.json");
                File.Copy(FilePath, file, true);
                foreach (var old in new DirectoryInfo(dir).GetFiles("config-*.json").OrderByDescending(f => f.CreationTimeUtc).Skip(8)) old.Delete();
                return file;
            }
            catch (Exception ex) { Log.Warn("Backup failed: " + ex.Message); return null; }
        }
    }

    public static AppConfig? TryParse(string json)
    {
        try { return JsonSerializer.Deserialize<AppConfig>(json, Json); } catch { return null; }
    }

    public void Dispose() { _timer.Dispose(); SaveNow(); }
}
