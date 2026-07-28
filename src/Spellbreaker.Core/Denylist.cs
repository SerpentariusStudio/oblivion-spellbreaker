namespace Spellbreaker.Core;

/// <summary>
/// The set of process image names that get killed on sight during a session, plus the
/// hard never-kill guard that overrides any match so the desktop can't be wrecked.
/// </summary>
public sealed class Config
{
    /// <summary>The folder always allowed, even if no extra root has been picked.</summary>
    public const string DefaultAllowedRoot = @"E:\Programs\oblivion-varla-from-laptop\riemann";

    /// <summary>Process image names (with or without .exe) to terminate during a session.</summary>
    public List<string> Denylist { get; set; } = new(DefaultDenylist);

    /// <summary>
    /// Folder roots VS Code is allowed to have open. Any window whose workspace root
    /// falls outside these gets closed; any individual tab opened (e.g. via Ctrl+P) on a
    /// file outside these gets closed on its own. See <see cref="PathRules"/>.
    /// </summary>
    public List<string> VsCodeAllowedRoots { get; set; } = new() { DefaultAllowedRoot };

    /// <summary>
    /// Folder roots File Explorer is allowed to browse. Any Explorer window pointed
    /// elsewhere (including virtual views like "This PC"/"Quick access") gets closed.
    /// </summary>
    public List<string> ExplorerAllowedRoots { get; set; } = new() { DefaultAllowedRoot };

    public static readonly string[] DefaultDenylist =
    {
        // Browsers — web policy is "none during sessions".
        "firefox.exe", "chrome.exe", "msedge.exe", "opera.exe", "opera_gx.exe",
        "brave.exe", "vivaldi.exe", "iexplore.exe",

        // Game platforms / launchers.
        "steam.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "GalaxyClient.exe",
        "Battle.net.exe", "Origin.exe", "EADesktop.exe", "RiotClientServices.exe",
        "UbisoftConnect.exe", "UplayWebCore.exe",

        // Chat / feeds.
        "Discord.exe", "Telegram.exe", "Slack.exe",
    };

    public static Config Default() => new();
}

/// <summary>
/// Processes that must NEVER be killed regardless of the denylist — killing these would
/// break the session, the desktop, or the OS. Compared case-insensitively, sans ".exe".
/// </summary>
public static class NeverKill
{
    public static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        // Core OS / shell.
        "system", "registry", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "svchost", "explorer", "dwm", "fontdrvhost", "sihost", "ctfmon",
        "runtimebroker", "taskhostw", "searchhost", "startmenuexperiencehost",

        // Spellbreaker's own processes.
        "Spellbreaker.Service", "Spellbreaker.Tray",
    };

    public static bool IsProtected(string processNameNoExt) =>
        Names.Contains(processNameNoExt);
}
