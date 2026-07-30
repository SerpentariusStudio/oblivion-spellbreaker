namespace Spellbreaker.Core;

/// <summary>
/// The set of process image names that get killed on sight during a session, plus the
/// hard never-kill guard that overrides any match so the desktop can't be wrecked.
/// </summary>
public sealed class Config
{
    /// <summary>Process image names (with or without .exe) to terminate during a session.</summary>
    public List<string> Denylist { get; set; } = new(DefaultDenylist);

    /// <summary>
    /// The single folder VS Code is allowed to have open. Any window whose workspace root
    /// falls outside it gets closed; any individual tab opened (e.g. via Ctrl+P) on a file
    /// outside it gets closed on its own. See <see cref="PathRules"/>.
    ///
    /// <para><b>Empty by default, and emptied again every time a session ends.</b> Empty does
    /// not mean "unrestricted" — during a session it means <i>nothing</i> is allowed. A
    /// folder has to be picked deliberately before each Folder-mode lock.</para>
    /// </summary>
    public List<string> VsCodeAllowedRoots { get; set; } = new();

    /// <summary>
    /// The single folder File Explorer is allowed to browse. Any Explorer window pointed
    /// elsewhere (including virtual views like "This PC"/"Quick access") gets closed. Empty
    /// by default and cleared at session end, exactly like <see cref="VsCodeAllowedRoots"/>.
    /// </summary>
    public List<string> ExplorerAllowedRoots { get; set; } = new();

    /// <summary>
    /// Terminal <i>emulators</i> — GUI apps that exist only to give you a shell. Killed
    /// unconditionally in <see cref="LockMode.None"/>: nothing legitimate runs these headlessly,
    /// so no visible-window evidence is needed before killing one.
    ///
    /// <para><b>This is the list that does the work.</b> On Windows 11 the console window belongs
    /// to <c>WindowsTerminal.exe</c>, and killing it tears down the console, which ends the shell
    /// attached to it. Keeping this list complete matters far more than the shell list below —
    /// see <c>TerminalGuard</c> for the measurements behind that.</para>
    /// </summary>
    public List<string> TerminalGuiDenylist { get; set; } = new(DefaultTerminalGuiDenylist);

    /// <summary>
    /// Shell binaries. These <i>do</i> have legitimate headless uses — scheduled tasks,
    /// installers and Windows maintenance all run PowerShell with no window — so in
    /// <see cref="LockMode.None"/> one is killed only when the tray reports that it (or a
    /// descendant) owns a visible window. That is the case for a classic <c>conhost</c> console
    /// window; it is deliberately <i>not</i> the case for a Windows Terminal-hosted shell, which
    /// is externally indistinguishable from background automation and is instead closed by killing
    /// its terminal above. Background automation is spared either way.
    /// </summary>
    public List<string> TerminalShellDenylist { get; set; } = new(DefaultTerminalShellDenylist);

    /// <summary>
    /// Extra names killed outright in <see cref="LockMode.None"/> only. VS Code is here
    /// rather than on the main denylist because it is perfectly fine in Folder mode; in None
    /// mode no folder can be open, so there is nothing for it to legitimately show — and
    /// killing it also closes the integrated-terminal route around the shell block.
    /// </summary>
    public List<string> NoneModeDenylist { get; set; } = new(DefaultNoneModeDenylist);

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

    public static readonly string[] DefaultTerminalGuiDenylist =
    {
        "WindowsTerminal.exe",
        "mintty.exe", "git-bash.exe",          // Git for Windows' terminal window
        "Cmder.exe", "ConEmu.exe", "ConEmu64.exe",
        "alacritty.exe", "wezterm.exe", "wezterm-gui.exe",
        "Hyper.exe", "FluentTerminal.App.exe", "Fluent.Terminal.exe",
    };

    public static readonly string[] DefaultTerminalShellDenylist =
    {
        // Windows shells.
        "powershell.exe", "pwsh.exe", "cmd.exe",
        // The console host owning a classic console window, and Windows Terminal's.
        "conhost.exe", "OpenConsole.exe",
        // Git Bash / MSYS shells.
        "bash.exe", "sh.exe",
        // WSL entry points. wslservice.exe is deliberately absent — it is a system service,
        // not something you type into, and killing it would break the subsystem itself.
        "wsl.exe", "wslhost.exe",
        "ubuntu.exe", "ubuntu1804.exe", "ubuntu2004.exe", "ubuntu2204.exe", "ubuntu2404.exe",
        "debian.exe", "kali.exe", "opensuse.exe", "SLES.exe", "fedoraremix.exe",
    };

    public static readonly string[] DefaultNoneModeDenylist =
    {
        "Code.exe",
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
