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

    // ---- Weekly plan ---------------------------------------------------------------

    /// <summary>
    /// Read the weekly plan. A missing/unreadable file yields the default (every night
    /// 17:00–05:00 in None mode) <b>without</b> writing — the read-only tray must not try to
    /// create it; the service seeds the file explicitly via <see cref="SeedPlanIfMissing"/>.
    /// </summary>
    public static PlanState LoadPlan()
    {
        try
        {
            if (!File.Exists(Constants.PlanFile)) return PlanState.Default();
            var json = File.ReadAllText(Constants.PlanFile);
            return JsonSerializer.Deserialize<PlanState>(json) ?? PlanState.Default();
        }
        catch
        {
            return PlanState.Default();
        }
    }

    public static void SavePlan(PlanState plan)
    {
        EnsureDataDir();
        AtomicWrite(Constants.PlanFile, JsonSerializer.Serialize(plan, JsonOpts));
    }

    /// <summary>
    /// Materialize the plan on disk if none exists (service-only). An existing v1 install is
    /// <b>migrated</b> rather than reset: its single nightly window becomes the same window on
    /// all seven days, in None mode — which is what that window meant once modes existed.
    /// Migrating rather than defaulting matters because the two could differ (a user who had
    /// moved the window to 20:00–06:00 would otherwise silently get 17:00–05:00 back).
    /// </summary>
    public static void SeedPlanIfMissing()
    {
        if (File.Exists(Constants.PlanFile)) return;

        var migrated = TryMigrateLegacySchedule();
        SavePlan(migrated ?? PlanState.Default());
    }

    /// <summary>
    /// Converts a v1 <c>schedule.json</c> into a weekly plan, or returns null if there isn't
    /// one to convert. Any staged v1 change is dropped: it was staged against a model that no
    /// longer exists, and the delay is cheap to re-serve under the new rules.
    /// </summary>
    private static PlanState? TryMigrateLegacySchedule()
    {
        try
        {
            if (!File.Exists(Constants.LegacyScheduleFile)) return null;

            var legacy = JsonSerializer.Deserialize<LegacySchedule>(
                File.ReadAllText(Constants.LegacyScheduleFile));
            if (legacy?.Active is not { } window) return null;

            var plan = new WeeklyPlan
            {
                Enabled = window.Enabled,
                Entries = PlanEntry.WeekOrder.Select(d => new PlanEntry
                {
                    Day = d,
                    StartLocal = window.StartLocal,
                    EndLocal = window.EndLocal,
                    Mode = LockMode.None,
                }).ToList(),
            };
            // A degenerate legacy window (equal start/end) was "never inside" under v1; keep
            // that meaning rather than shipping a plan Validate() would reject.
            return plan.Validate() is null ? new PlanState { Active = plan } : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Just enough of the v1 shape to read the one window out of it.</summary>
    private sealed class LegacySchedule
    {
        public LegacyWindow? Active { get; set; }

        public sealed class LegacyWindow
        {
            public bool Enabled { get; set; }
            public TimeOnly StartLocal { get; set; }
            public TimeOnly EndLocal { get; set; }
        }
    }

    // ---- helpers -------------------------------------------------------------------

    private static void AtomicWrite(string path, string contents)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, contents);
        File.Move(tmp, path, overwrite: true);
    }
}
