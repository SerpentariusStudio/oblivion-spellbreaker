namespace Spellbreaker.Core;

/// <summary>
/// Central, deliberately-edited constants. Bump <see cref="MaxSessionMinutes"/> in
/// source once the tool is trusted — there is intentionally no runtime setting for it,
/// so a slip of the finger can never raise the ceiling.
/// </summary>
public static class Constants
{
    public const string AppName = "Spellbreaker";

    /// <summary>Hard ceiling on a session length. Raised to 6 hours (see SPEC.md).</summary>
    public const int MaxSessionMinutes = 360;

    /// <summary>A session must last at least this long.</summary>
    public const int MinSessionMinutes = 1;

    /// <summary>How often the enforcer sweeps for forbidden processes.</summary>
    public const int PollIntervalMs = 500;

    /// <summary>
    /// Anti-impulse delay before a weekly-plan change that could <i>reduce</i> enforcement
    /// anywhere in the week takes effect. Tightening is immediate; weakening waits this long,
    /// so a nightly window can't be switched off right before it opens. See
    /// <see cref="PlanManager"/> for how "weakening" is decided.
    /// </summary>
    public const int PlanChangeDelayHours = 24;

    /// <summary>
    /// Anti-impulse delay before a per-folder exe block is <i>removed</i>. Adding one is immediate.
    /// Separate from <see cref="PlanChangeDelayHours"/> only because it governs a different file;
    /// the reasoning, and the value, are the same. See <see cref="BlockManager"/>.
    /// </summary>
    public const int BlockChangeDelayHours = 24;

    /// <summary>
    /// How long the service trusts the tray's report of which processes own a visible window.
    /// The tray republishes it every poll, so anything older means the tray is gone and the
    /// shell part of the terminal block simply stops matching — it must never act on a stale
    /// snapshot and kill a shell the user opened after the tray died.
    /// </summary>
    public const int WindowReportMaxAgeMs = 5000;

    /// <summary>Named pipe the service hosts to receive START requests from the UI.</summary>
    public const string ControlPipeName = "spellbreaker-control";

    /// <summary>SYSTEM-owned data directory. Install script locks its ACL.</summary>
    public static string DataDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            AppName);

    /// <summary>Authoritative session state. Readable by all, writable by SYSTEM only.</summary>
    public static string StateFile => Path.Combine(DataDir, "session.json");

    /// <summary>User-editable denylist/config. Only consulted when IDLE; frozen at start.</summary>
    public static string ConfigFile => Path.Combine(DataDir, "config.json");

    /// <summary>Recurring weekly plan. SYSTEM-owned; changed only via the service.</summary>
    public static string PlanFile => Path.Combine(DataDir, "plan.json");

    /// <summary>Per-folder exe blocks. SYSTEM-owned; changed only via the service.</summary>
    public static string BlocksFile => Path.Combine(DataDir, "blocks.json");

    /// <summary>
    /// The v1 single-nightly-window schedule, superseded by <see cref="PlanFile"/>. Only read
    /// once, to migrate an existing install (see <c>Store.SeedPlanIfMissing</c>).
    /// </summary>
    public static string LegacyScheduleFile => Path.Combine(DataDir, "schedule.json");

    public static string LogFile => Path.Combine(DataDir, "spellbreaker.log");

    // ---- Per-user data (heartbeats) -------------------------------------------------
    //
    // The in-session guards (tray, VS Code extension) must write a liveness ping somewhere,
    // and DataDir is read-only for Users by design — so pings live under the interactive
    // user's own profile instead. The service, being SYSTEM, has no LOCALAPPDATA of its own
    // and resolves the path by user name via UserDataDirFor.

    /// <summary>This process's own per-user data dir. For user-session processes only.</summary>
    public static string UserDataDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppName);

    /// <summary>The per-user data dir of a named interactive user, resolved from SYSTEM.</summary>
    public static string UserDataDirFor(string userName) =>
        Path.Combine(@"C:\Users", userName, "AppData", "Local", AppName);

    /// <summary>Liveness ping from <c>Spellbreaker.Tray</c>, which runs the Explorer guard.</summary>
    public const string TrayHeartbeatFileName = "tray-heartbeat.json";

    /// <summary>Liveness ping from the VS Code guard extension.</summary>
    public const string VsCodeHeartbeatFileName = "vscode-heartbeat.json";
}
