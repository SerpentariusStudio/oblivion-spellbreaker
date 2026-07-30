using System.Diagnostics;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// The kill half of the None-mode terminal block. Split across the two processes because
/// neither can do the job alone: only the tray can see which shells own a visible window
/// (session 0 has no window station — see <see cref="TerminalGuard"/>), and only the service,
/// as LocalSystem, can kill an <i>elevated</i> shell. So the tray reports candidates and this
/// class decides and acts.
///
/// <para><b>The report is a hint, never an instruction.</b> Every relayed pid is re-checked
/// here against the frozen shell list, the never-kill guard, and the requirement that a None
/// lock is actually running. A caller on the control pipe can therefore accomplish nothing by
/// naming arbitrary pids — the worst it can do is name a shell that was going to be killed
/// anyway. It also bounds the damage from pid reuse between the tray's snapshot and this kill:
/// the name is verified again at the moment of killing, not trusted from the report.</para>
/// </summary>
public static class TerminalEnforcer
{
    private static readonly object Gate = new();
    private static int[] _reportedPids = Array.Empty<int>();
    private static DateTime _reportedUtc = DateTime.MinValue;

    /// <summary>
    /// Record the tray's latest set of interactive-shell candidates. Called from the pipe
    /// thread; read from the enforcer loop, hence the lock.
    /// </summary>
    public static void Report(int[] pids)
    {
        lock (Gate)
        {
            _reportedPids = pids;
            _reportedUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Kill what None mode forbids: terminal emulators and VS Code outright, and reported
    /// shells that still match the frozen list. No-ops in <see cref="LockMode.Folder"/>, where
    /// terminals are deliberately allowed.
    /// </summary>
    public static void Enforce(SessionState state)
    {
        if (state.Mode != LockMode.None) return;

        // GUI terminal emulators and editors need no window evidence: nothing runs Windows
        // Terminal or VS Code headlessly as part of normal system operation, so a plain name
        // match is sufficient and does not depend on the tray being alive.
        KillByName(state.FrozenTerminalGuiDenylist, "terminal");
        KillByName(state.FrozenNoneModeDenylist, "none-mode");

        KillReportedShells(state);
    }

    private static void KillByName(IReadOnlyCollection<string> names, string reason)
    {
        if (names.Count == 0) return;
        var deny = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var name = proc.ProcessName; // already without ".exe"
                if (NeverKill.IsProtected(name)) continue;
                if (!deny.Contains(name)) continue;

                proc.Kill(entireProcessTree: true);
                Log.Write($"Blocked ({reason}): {name} (pid {proc.Id}).");
            }
            catch
            {
                // Access denied / already gone — ignore and move on.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    /// <summary>
    /// Kill the shells the tray flagged as interactive. A stale report is ignored outright
    /// rather than reused: if the tray has stopped reporting, its snapshot says nothing about
    /// the shell you opened ten minutes later, and acting on it would be guessing.
    /// (<c>TrayGuardWatchdog</c> is what puts a missing tray back.)
    /// </summary>
    private static void KillReportedShells(SessionState state)
    {
        if (state.FrozenTerminalShellDenylist.Count == 0) return;

        int[] pids;
        lock (Gate)
        {
            if (DateTime.UtcNow - _reportedUtc > TimeSpan.FromMilliseconds(Constants.WindowReportMaxAgeMs))
                return;
            pids = _reportedPids;
        }
        if (pids.Length == 0) return;

        var shells = new HashSet<string>(state.FrozenTerminalShellDenylist, StringComparer.OrdinalIgnoreCase);

        foreach (var pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                var name = proc.ProcessName;

                // Re-validation, not paranoia: this is what makes the relayed pid list safe to
                // act on at all. See the class remarks.
                if (NeverKill.IsProtected(name)) continue;
                if (!shells.Contains(name)) continue;

                proc.Kill(entireProcessTree: true);
                Log.Write($"Blocked (shell): {name} (pid {pid}).");
            }
            catch
            {
                // Gone already, or not ours to kill.
            }
        }
    }
}
