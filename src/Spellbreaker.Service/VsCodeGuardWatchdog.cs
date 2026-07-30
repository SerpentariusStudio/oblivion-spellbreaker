using System.Diagnostics;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// Backstop for the VS Code guard extension (<c>vscode-extension/spellbreaker-guard</c>),
/// which does the real per-window/per-tab enforcement from inside VS Code. An extension
/// can be turned off from the Extensions panel in a few clicks — much lower friction than
/// this project's usual bar — so this watchdog closes the gap: the extension pings a
/// heartbeat file roughly once a second while a session is active, and if <c>Code.exe</c>
/// is running but the ping has gone stale (extension disabled, uninstalled, or VS Code
/// simply doesn't have it installed), the whole window gets killed. Disabling the guard
/// becomes self-defeating rather than a clean escape.
/// </summary>
public static class VsCodeGuardWatchdog
{
    /// <summary>Grace period after Code.exe first appears before a heartbeat is required, to
    /// cover normal extension-activation latency on a fresh launch.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(20);

    /// <summary>How old a heartbeat may be (the extension pings ~every 1s) before it's stale.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>Consecutive stale readings required before killing. Same reasoning as in
    /// <see cref="TrayGuardWatchdog"/>: the extension republishes its heartbeat every second,
    /// and a read landing in that replace window fails outright, so one reading is not
    /// evidence that the guard is gone.</summary>
    private const int StaleReadsBeforeAction = 3;

    private static DateTime? _firstSeenUtc;
    private static int _consecutiveStale;

    /// <summary>
    /// Only meaningful in <see cref="LockMode.Folder"/>. In <see cref="LockMode.None"/> there is
    /// no folder for VS Code to legitimately show, so it is killed outright by
    /// <see cref="TerminalEnforcer"/> (which also closes the integrated-terminal route around
    /// the shell block) and demanding a heartbeat from a process being terminated on sight would
    /// be meaningless.
    /// </summary>
    public static void Enforce(SessionState state)
    {
        if (state.Mode != LockMode.Folder)
        {
            _firstSeenUtc = null;
            _consecutiveStale = 0;
            return;
        }

        var codeProcesses = Process.GetProcessesByName("Code");
        try
        {
            if (codeProcesses.Length == 0)
            {
                _firstSeenUtc = null; // nothing running — next launch gets a fresh grace period
                _consecutiveStale = 0;
                return;
            }

            _firstSeenUtc ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _firstSeenUtc.Value < Grace)
                return; // fresh launch — give the extension a chance to activate and ping once

            if (Heartbeat.IsFresh(HeartbeatPath(), StaleAfter))
            {
                _consecutiveStale = 0;
                return;
            }
            if (++_consecutiveStale < StaleReadsBeforeAction) return;
            _consecutiveStale = 0; // the kill below is the response to this run of readings

            // Same reasoning as TrayGuardWatchdog: killing the user's editor on a misreading
            // needs to leave evidence of what was actually read.
            Log.Write($"VS Code guard read as stale — {Heartbeat.Describe(HeartbeatPath())}");

            foreach (var proc in codeProcesses)
            {
                try { proc.Kill(entireProcessTree: true); }
                catch { /* already gone */ }
            }
            Log.Write("VS Code guard heartbeat lost (extension disabled/missing?) — window(s) closed.");
            _firstSeenUtc = null;
        }
        finally
        {
            foreach (var p in codeProcesses) p.Dispose();
        }
    }

    /// <summary>
    /// The heartbeat lives under the interactive user's own profile (user-writable, unlike
    /// the SYSTEM-owned data dir). Null when nobody is logged in — treated as stale, but
    /// harmlessly so, since with no session there is no VS Code window either.
    /// </summary>
    private static string? HeartbeatPath()
    {
        var user = InteractiveSession.UserName();
        return user is null
            ? null
            : Path.Combine(Constants.UserDataDirFor(user), Constants.VsCodeHeartbeatFileName);
    }
}
