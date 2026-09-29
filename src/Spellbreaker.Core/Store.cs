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
    /// 19:00–05:00 in None mode) <b>without</b> writing — the read-only tray must not try to
    /// create it; the service seeds the file explicitly via <see cref="SeedPlanIfMissing"/>.
    /// </summary>
    public static PlanState LoadPlan()
    {
        try
        {
            if (!File.Exists(Constants.PlanFile)) return PlanState.Default();
            var json = File.ReadAllText(Constants.PlanFile);
            var state = JsonSerializer.Deserialize<PlanState>(json) ?? PlanState.Default();

            // Repair rather than reject. A Folder row with no folder is what every such row looks
            // like in a plan written before rows had folders; those become Undecided so they are
            // inert and visible, instead of failing Validate() and dropping the whole schedule.
            // Applied to Pending too — a staged change is a plan that will govern arming later.
            state.Active.Normalize();
            state.Pending?.Normalize();
            return state;
        }
        catch
        {
            return PlanState.Default();
        }
    }

    /// <summary>
    /// Write back any repair <see cref="LoadPlan"/> performs, so the file on disk stops needing it.
    /// Service-only, called once at startup: doing it here rather than inside the read keeps the
    /// 500ms poll from rewriting the file, and keeps the read side usable by the unelevated tray
    /// (which cannot write this file at all). Returns the entries that were changed, for logging.
    /// </summary>
    public static List<PlanEntry> MigratePlanIfNeeded()
    {
        try
        {
            if (!File.Exists(Constants.PlanFile)) return new List<PlanEntry>();

            var state = JsonSerializer.Deserialize<PlanState>(File.ReadAllText(Constants.PlanFile));
            if (state is null) return new List<PlanEntry>();

            var changed = state.Active.Normalize();
            changed.AddRange(state.Pending?.Normalize() ?? new List<PlanEntry>());
            if (changed.Count > 0) SavePlan(state);
            return changed;
        }
        catch
        {
            return new List<PlanEntry>();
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
    /// moved the window to 20:00–06:00 would otherwise silently get 19:00–05:00 back).
    ///
    /// <para><paramref name="enabled"/> false seeds the same rows with the master switch off, so
    /// nothing can arm until the switch is ticked. It exists for <c>install.ps1 -NoPlan</c>:
    /// installing during the nightly window otherwise locks the machine the moment the service
    /// starts, before there is any chance to look at the schedule. It is honoured only on the
    /// seeding path — an existing plan is never touched, so this can't become a delay-free way to
    /// switch a live plan off.</para>
    /// </summary>
    /// <returns>True if a plan was written; false if one was already there.</returns>
    public static bool SeedPlanIfMissing(bool enabled = true)
    {
        if (File.Exists(Constants.PlanFile)) return false;

        var seed = TryMigrateLegacySchedule() ?? PlanState.Default();
        if (!enabled) seed.Active.Enabled = false;
        SavePlan(seed);
        return true;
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

    // ---- Per-folder exe blocks ------------------------------------------------------

    /// <summary>
    /// Read the per-folder exe blocks. Like the plan, a missing/unreadable file yields the default
    /// (no blocks) <b>without</b> writing — the read-only tray must not try to create it.
    /// </summary>
    public static BlockState LoadBlocks()
    {
        try
        {
            if (!File.Exists(Constants.BlocksFile)) return BlockState.Default();
            var json = File.ReadAllText(Constants.BlocksFile);
            return JsonSerializer.Deserialize<BlockState>(json) ?? BlockState.Default();
        }
        catch
        {
            return BlockState.Default();
        }
    }

    public static void SaveBlocks(BlockState blocks)
    {
        EnsureDataDir();
        AtomicWrite(Constants.BlocksFile, JsonSerializer.Serialize(blocks, JsonOpts));
    }

    /// <summary>Materialize an empty block set on disk if none exists (service-only).</summary>
    public static void SeedBlocksIfMissing()
    {
        if (!File.Exists(Constants.BlocksFile)) SaveBlocks(BlockState.Default());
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
