using System.Diagnostics;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// Keeps <c>Spellbreaker.Tray</c> alive during a session, because the tray is where the
/// Explorer guard actually runs — the service is in session 0 and physically cannot see the
/// user's shell (see <see cref="ExplorerGuard"/>). That makes the tray load-bearing rather
/// than decorative: killing it from Task Manager would otherwise be a clean, one-click
/// escape from the folder restriction, and <c>explorer</c> is on the never-kill list so
/// there is no process to punish instead. So the service simply puts it back.
///
/// <para>Same shape as <see cref="VsCodeGuardWatchdog"/> — a stale heartbeat means the guard
/// is gone — but the remedy is a relaunch instead of a kill, since here the guard's absence
/// is the problem rather than its subject.</para>
///
/// <para><b>Restraint is the point.</b> This is the one component that <i>creates</i>
/// processes on a timer, so a false "it's dead" reading doesn't just fail to enforce, it
/// spawns duplicate trays every cooldown for as long as the misreading lasts. Every gate
/// below exists to make sure a relaunch only happens when the tray is genuinely gone.</para>
/// </summary>
public static class TrayGuardWatchdog
{
    /// <summary>How old a ping may be (the tray pings every 2s) before it's stale.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long to wait for a killed tray to actually exit and drop its
    /// single-instance mutex before starting the replacement.</summary>
    private const int KillTimeoutMs = 5000;

    /// <summary>
    /// Consecutive stale readings required before believing the tray is gone. A single
    /// reading is not evidence: the tray republishes its heartbeat every couple of seconds
    /// and a read landing in that replace window fails outright, which measured at ~1% of
    /// reads — easily often enough, at a 500ms poll, to kill a perfectly healthy tray within
    /// seconds. Three in a row costs ~1.5s of detection latency and makes a false positive
    /// require three independent ~1% events back to back.
    /// </summary>
    private const int StaleReadsBeforeAction = 3;

    /// <summary>Minimum gap between relaunch attempts.</summary>
    private static readonly TimeSpan RelaunchCooldown = TimeSpan.FromSeconds(15);

    /// <summary>Quiet period after a user first appears, covering the gap between logon and
    /// the Run key getting the tray up. Without it, a session resumed across a reboot would
    /// relaunch a tray that was already seconds away from starting on its own.</summary>
    private static readonly TimeSpan LogonGrace = TimeSpan.FromSeconds(30);

    private static DateTime _lastAttemptUtc = DateTime.MinValue;
    private static string? _knownUser;
    private static DateTime _userSeenUtc;
    private static int _consecutiveStale;

    /// <summary>
    /// Called on every tick of a running session — unconditionally, whatever the mode. There is
    /// deliberately no "nothing to enforce, skip it" shortcut here: in
    /// <see cref="LockMode.None"/> the tray's job is larger, not smaller (it closes every
    /// Explorer window and identifies the interactive shells for
    /// <see cref="TerminalEnforcer"/>), so an empty allowlist is the case where the tray is
    /// most load-bearing.
    /// </summary>
    public static void Enforce()
    {
        // Nobody logged in means no desktop and no Explorer windows — nothing to guard, and
        // a launch would fail anyway. Stay quiet rather than retrying all night.
        if (InteractiveSession.UserName() is not { } user)
        {
            _knownUser = null;
            return;
        }

        if (_knownUser != user)
        {
            _knownUser = user;
            _userSeenUtc = DateTime.UtcNow;
        }
        if (DateTime.UtcNow - _userSeenUtc < LogonGrace) return;

        var heartbeat = Path.Combine(Constants.UserDataDirFor(user), Constants.TrayHeartbeatFileName);
        if (Heartbeat.IsFresh(heartbeat, StaleAfter))
        {
            _consecutiveStale = 0;
            return;
        }
        if (++_consecutiveStale < StaleReadsBeforeAction) return;

        if (DateTime.UtcNow - _lastAttemptUtc < RelaunchCooldown) return;
        _lastAttemptUtc = DateTime.UtcNow;
        _consecutiveStale = 0; // the relaunch below is the response to this run of readings

        // Record what was actually seen. Killing the tray on a misreading has been the
        // recurring failure here, and "heartbeat lost" alone cannot distinguish a wrong path
        // from an absent file from a genuinely silent guard.
        Log.Write($"Tray guard read as stale — {Heartbeat.Describe(heartbeat)}");

        // A tray that is running but silent is wedged, not healthy — replace it rather than
        // adding a second one alongside. (The tray also refuses to start twice, so this is
        // belt and braces; between them, duplicate tray icons are not reachable.)
        var stragglers = Process.GetProcessesByName("Spellbreaker.Tray");
        try
        {
            foreach (var p in stragglers)
            {
                try
                {
                    p.Kill();
                    // Wait for it to actually die. Kill only requests termination, and the
                    // replacement below refuses to start while another tray still holds the
                    // single-instance mutex — launching into a half-dead process means the new
                    // tray exits on startup, nothing pings, and we come straight back here.
                    p.WaitForExit(KillTimeoutMs);
                }
                catch { /* already gone, or not ours to kill */ }
            }
            if (stragglers.Length > 0)
                Log.Write($"Tray guard stopped pinging while still running — killed {stragglers.Length} wedged instance(s).");
        }
        finally
        {
            foreach (var p in stragglers) p.Dispose();
        }

        var exe = Path.Combine(AppContext.BaseDirectory, "Spellbreaker.Tray.exe");
        if (!File.Exists(exe))
        {
            Log.Write($"Tray guard down and {exe} is missing — Explorer restriction is NOT in force.");
            return;
        }

        Log.Write(InteractiveSession.TryLaunch(exe)
            ? "Tray guard heartbeat lost (killed?) — relaunched in the user's session."
            : $"Tray guard heartbeat lost and relaunch failed for '{user}' — Explorer restriction is NOT in force.");
    }
}
