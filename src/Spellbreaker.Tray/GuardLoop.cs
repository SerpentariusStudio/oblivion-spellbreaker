using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Spellbreaker.Core;

namespace Spellbreaker.Tray;

/// <summary>
/// Runs the in-session guards the service cannot run itself. The service is LocalSystem in
/// session 0 and has no access to the interactive user's shell or window station, so
/// <see cref="ExplorerGuard"/> and <see cref="TerminalGuard"/> are driven from here — the tray
/// is already launched into the user's session at logon. That makes the tray load-bearing
/// rather than decorative, which is why the service bothers to keep it alive
/// (<c>TrayGuardWatchdog</c>).
///
/// <para><b>Three threads, all deliberate.</b></para>
/// <para>1. The <b>Explorer</b> guard gets its own thread rather than the UI's
/// <c>DispatcherTimer</c>: <c>Shell.Application</c> calls are synchronous cross-process COM into
/// explorer.exe, and a hung Explorer would otherwise freeze the countdown window. It's an STA
/// thread because that is the apartment <c>Shell.Application</c> expects.</para>
/// <para>2. The <b>terminal</b> guard is separate from the Explorer guard specifically so a
/// stalled COM call cannot suspend the shell block. Closing Explorer windows routinely makes
/// Explorer briefly unresponsive, and during None-mode nights that is exactly when a terminal
/// must not quietly become available for several seconds.</para>
/// <para>3. The <b>heartbeat</b> that <c>TrayGuardWatchdog</c> watches has to keep flowing while
/// a guard thread is parked inside a slow call — pings written from the guard thread itself
/// stalled behind exactly that, and the service killed and relaunched a tray that was working
/// fine. The ping thread only touches a small file, so it cannot block; to keep the heartbeat
/// honest it stops pinging if <i>either</i> guard stops making progress entirely, which is the
/// real "wedged" case the watchdog exists to catch.</para>
/// </summary>
internal static class GuardLoop
{
    /// <summary>How often to ping. Well inside the watchdog's staleness threshold, while not
    /// rewriting a file twice a second for the life of the machine.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a guard thread may make no progress before the tray declares itself unhealthy
    /// and lets the heartbeat lapse. Generous on purpose: this must sit well above the worst
    /// legitimate COM stall, since the penalty is being killed and relaunched. A tray that is
    /// killed outright still stops pinging instantly, so tampering is caught just as fast as
    /// before — only genuine slowness is forgiven.
    /// </summary>
    private static readonly TimeSpan GuardStuckAfter = TimeSpan.FromSeconds(60);

    /// <summary>An enforcement pass slower than this gets logged. These stalls are the reason
    /// for the split above, so make them visible rather than leaving them to be inferred from
    /// heartbeat timings again.</summary>
    private static readonly TimeSpan SlowPassThreshold = TimeSpan.FromSeconds(5);

    /// <summary>Don't repeat an identical audit line more often than this. A window that
    /// refuses to close would otherwise emit one log entry per tick, forever.</summary>
    private static readonly TimeSpan LogRepeatWindow = TimeSpan.FromSeconds(10);

    private static readonly Dictionary<string, DateTime> LastLogged = new();
    private static readonly object LogGate = new();

    /// <summary>Written by the guard threads, read by the ping thread. <see cref="long"/> ticks
    /// rather than <see cref="DateTime"/> so the exchange is atomic on all architectures.</summary>
    private static long _explorerProgressTicks = DateTime.UtcNow.Ticks;

    private static long _terminalProgressTicks = DateTime.UtcNow.Ticks;

    private static string HeartbeatPath =>
        Path.Combine(Constants.UserDataDir, Constants.TrayHeartbeatFileName);

    public static void Start()
    {
        // IsBackground on all three: none must keep the process alive after the UI shuts down.
        var explorer = new Thread(RunExplorerGuard) { IsBackground = true, Name = "Spellbreaker explorer guard" };
        explorer.SetApartmentState(ApartmentState.STA); // the apartment Shell.Application expects
        explorer.Start();

        new Thread(RunTerminalGuard) { IsBackground = true, Name = "Spellbreaker terminal guard" }.Start();
        new Thread(RunHeartbeat) { IsBackground = true, Name = "Spellbreaker heartbeat" }.Start();
    }

    /// <summary>
    /// Liveness only. Pings whether or not a session is running: the heartbeat answers "is the
    /// tray alive", not "is it busy" — written only during a session it would be stale at the
    /// instant one started, and the watchdog would relaunch a healthy tray every time.
    /// </summary>
    private static void RunHeartbeat()
    {
        while (true)
        {
            if (Fresh(ref _explorerProgressTicks) && Fresh(ref _terminalProgressTicks))
                Heartbeat.Write(HeartbeatPath);

            Thread.Sleep(PingInterval);
        }

        static bool Fresh(ref long ticks)
        {
            var last = new DateTime(Interlocked.Read(ref ticks), DateTimeKind.Utc);
            return DateTime.UtcNow - last < GuardStuckAfter;
        }
    }

    private static void RunExplorerGuard()
    {
        while (true)
        {
            try
            {
                if (Store.LoadState() is { Running: true } state)
                {
                    var started = Stopwatch.StartNew();

                    // An empty frozen root list is None mode, i.e. "close every window" — not
                    // "no restriction". ExplorerGuard treats it that way; do not add a
                    // count-zero shortcut here.
                    ExplorerGuard.Enforce(state.FrozenExplorerAllowedRoots, Audit);

                    if (started.Elapsed > SlowPassThreshold)
                        Audit($"Explorer guard pass took {started.Elapsed.TotalSeconds:F1}s (Explorer busy?).");
                }
            }
            catch
            {
                // Never let a bad tick end the loop — that would silently drop enforcement
                // until the heartbeat lapsed.
            }

            // Progress is recorded after the pass, so a thread parked inside COM stops
            // advancing it and eventually lets the heartbeat lapse.
            Interlocked.Exchange(ref _explorerProgressTicks, DateTime.UtcNow.Ticks);
            Thread.Sleep(Constants.PollIntervalMs);
        }
    }

    /// <summary>
    /// Reports which shells are interactive during a None lock. This thread only ever
    /// <i>reports</i> — the service does the killing, because an unelevated tray cannot touch an
    /// elevated shell and because a relayed pid list has to be re-validated by the authority
    /// that acts on it. See <see cref="TerminalGuard"/>.
    /// </summary>
    private static void RunTerminalGuard()
    {
        var hadPids = false;

        while (true)
        {
            try
            {
                if (Store.LoadState() is { Running: true, Mode: LockMode.None } state)
                {
                    var pids = TerminalGuard.FindInteractiveShellPids(state.FrozenTerminalShellDenylist);

                    if (pids.Count > 0)
                    {
                        // Resent every tick while any candidate remains, not just when the set
                        // changes: the service ignores a report older than a few seconds, so a
                        // shell it could not kill on the first pass has to keep being named.
                        PipeClient.Send("TERM " + string.Join(",", pids), timeoutMs: 500);
                        hadPids = true;
                        Audit($"Interactive shell(s) found during none lock: {pids.Count} — reported for termination.");
                    }
                    else if (hadPids)
                    {
                        // One empty report on the way down, to retract the previous list
                        // promptly rather than letting it age out. Without it a pid that was
                        // just killed stays named for a few seconds, and a reused pid could be
                        // killed on the strength of a dead process's name.
                        PipeClient.Send("TERM ", timeoutMs: 500);
                        hadPids = false;
                    }
                }
                else
                {
                    hadPids = false;
                }
            }
            catch
            {
                // Same reasoning as the Explorer loop: a bad tick must not end the thread.
            }

            Interlocked.Exchange(ref _terminalProgressTicks, DateTime.UtcNow.Ticks);
            Thread.Sleep(Constants.PollIntervalMs);
        }
    }

    /// <summary>
    /// Relay an audit line to the service, which owns the log — the tray runs unelevated and
    /// DataDir is read-only for Users by design, so it cannot append there itself.
    /// </summary>
    private static void Audit(string message)
    {
        var now = DateTime.UtcNow;

        // Called from both guard threads now, so the dedupe table needs a lock.
        lock (LogGate)
        {
            if (LastLogged.TryGetValue(message, out var last) && now - last < LogRepeatWindow) return;

            // Each distinct folder path is its own key, so drop expired ones rather than
            // accumulating an entry per folder the user browses over a long session.
            foreach (var stale in LastLogged.Where(e => now - e.Value >= LogRepeatWindow).ToList())
                LastLogged.Remove(stale.Key);

            LastLogged[message] = now;
        }

        // Short timeout: this runs on a guard thread, so a wedged pipe must not stall
        // enforcement any longer than necessary.
        PipeClient.Send("LOG " + message, timeoutMs: 500);
    }
}
