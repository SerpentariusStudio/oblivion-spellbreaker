using System.Text.Json;

namespace Spellbreaker.Core;

/// <summary>
/// Reads/writes the JSON state and config files. Writes are atomic (temp + replace) so a
/// crash mid-write can never corrupt the authoritative state. Reads are tolerant: a
/// missing or unreadable file is treated as "idle"/"defaults" rather than throwing.
/// </summary>
public static class Store
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static void EnsureDataDir() => Directory.CreateDirectory(Constants.DataDir);

    // ---- Session state -------------------------------------------------------------

    public static SessionState LoadState()
    {
        try
        {
            if (!File.Exists(Constants.StateFile)) return SessionState.Idle();
            var json = File.ReadAllText(Constants.StateFile);
            return JsonSerializer.Deserialize<SessionState>(json) ?? SessionState.Idle();
        }
        catch
        {
            return SessionState.Idle();
        }
    }

    public static void SaveState(SessionState state)
    {
        EnsureDataDir();
        AtomicWrite(Constants.StateFile, JsonSerializer.Serialize(state, JsonOpts));
    }

    // ---- Config --------------------------------------------------------------------

    public static Config LoadConfig()
    {
        try
        {
            if (!File.Exists(Constants.ConfigFile))
            {
                var def = Config.Default();
                SaveConfig(def);
                return def;
            }
            var json = File.ReadAllText(Constants.ConfigFile);
            return JsonSerializer.Deserialize<Config>(json) ?? Config.Default();
        }
        catch
        {
            return Config.Default();
        }
    }

    public static void SaveConfig(Config config)
    {
        EnsureDataDir();
        AtomicWrite(Constants.ConfigFile, JsonSerializer.Serialize(config, JsonOpts));
    }

    // ---- Schedule ------------------------------------------------------------------

    /// <summary>
    /// Read the nightly schedule. A missing/unreadable file yields the default (enabled,
    /// 22:00–06:00) <b>without</b> writing — the read-only tray must not try to create it;
    /// the service seeds the file explicitly via <see cref="SeedScheduleIfMissing"/>.
    /// </summary>
    public static ScheduleState LoadSchedule()
    {
        try
        {
            if (!File.Exists(Constants.ScheduleFile)) return ScheduleState.Default();
            var json = File.ReadAllText(Constants.ScheduleFile);
            return JsonSerializer.Deserialize<ScheduleState>(json) ?? ScheduleState.Default();
        }
        catch
        {
            return ScheduleState.Default();
        }
    }

    public static void SaveSchedule(ScheduleState schedule)
    {
        EnsureDataDir();
        AtomicWrite(Constants.ScheduleFile, JsonSerializer.Serialize(schedule, JsonOpts));
    }

    /// <summary>Materialize the default schedule on disk if none exists (service-only).</summary>
    public static void SeedScheduleIfMissing()
    {
        if (!File.Exists(Constants.ScheduleFile)) SaveSchedule(ScheduleState.Default());
    }

    // ---- helpers -------------------------------------------------------------------

    private static void AtomicWrite(string path, string contents)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }
}
