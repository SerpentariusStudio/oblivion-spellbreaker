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
/// </summary>
public static class TrayGuardWatchdog
{
    /// <summary>How old a ping may be (the tray writes one per poll tick) before it's stale.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Minimum gap between relaunch attempts. Doubles as the new tray's grace
    /// period: it pings within a tick of starting, long before this elapses.</summary>
    private static readonly TimeSpan RelaunchCooldown = TimeSpan.FromSeconds(15);

    private static DateTime _lastAttemptUtc = DateTime.MinValue;

    public static void Enforce(IReadOnlyCollection<string> explorerAllowedRoots)
    {
        if (explorerAllowedRoots.Count == 0) return; // no folder restriction to enforce

        // Nobody logged in means no desktop and no Explorer windows — nothing to guard, and
        // a launch would fail anyway. Stay quiet rather than retrying all night.
        if (InteractiveSession.UserName() is not { } user) return;

        var heartbeat = Path.Combine(Constants.UserDataDirFor(user), Constants.TrayHeartbeatFileName);
        if (Heartbeat.IsFresh(heartbeat, StaleAfter)) return;

        if (DateTime.UtcNow - _lastAttemptUtc < RelaunchCooldown) return;
        _lastAttemptUtc = DateTime.UtcNow;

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
