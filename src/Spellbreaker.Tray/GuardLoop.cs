using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Spellbreaker.Core;

namespace Spellbreaker.Tray;

/// <summary>
/// Runs the in-session guards the service cannot run itself. The service is LocalSystem in
/// session 0 and has no access to the interactive user's shell, so <see cref="ExplorerGuard"/>
/// is driven from here — the tray is already launched into the user's session at logon.
///
/// <para>Also pings <see cref="Constants.TrayHeartbeatFileName"/> every tick, which is what
/// makes this enforceable rather than merely cooperative: if the tray is killed or wedges,
/// the service's <c>TrayGuardWatchdog</c> sees the ping go stale and relaunches it.</para>
///
/// <para>Deliberately its own thread rather than the UI's <c>DispatcherTimer</c>:
/// <c>Shell.Application</c> calls are synchronous cross-process COM into explorer.exe, and a
/// hung Explorer would otherwise freeze the countdown window. It's an STA thread because
/// that is the apartment <c>Shell.Application</c> expects.</para>
/// </summary>
internal static class GuardLoop
{
    /// <summary>How often to ping. Decoupled from the (much faster) enforcement tick so the
    /// always-on heartbeat isn't rewriting a file twice a second for the life of the machine;
    /// still well inside the watchdog's staleness threshold.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(2);

    /// <summary>Don't repeat an identical audit line more often than this. A window that
    /// refuses to close would otherwise emit one log entry per tick, forever.</summary>
    private static readonly TimeSpan LogRepeatWindow = TimeSpan.FromSeconds(10);

    private static readonly Dictionary<string, DateTime> LastLogged = new();

    private static string HeartbeatPath =>
        Path.Combine(Constants.UserDataDir, Constants.TrayHeartbeatFileName);

    public static void Start()
    {
        var thread = new Thread(Run)
        {
            IsBackground = true, // must not keep the process alive after the UI shuts down
            Name = "Spellbreaker guard",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void Run()
    {
        var lastPing = DateTime.MinValue;

        while (true)
        {
            try
            {
                // Ping whether or not a session is running. The heartbeat answers "is the
                // tray alive", not "is it busy" — if it were written only during a session
                // it would always be stale at the moment one started, and the watchdog would
                // relaunch a perfectly healthy tray every single time.
                //
                // Ping first, too: enforcement below can block on COM, and going quiet while
                // wedged is exactly the case the watchdog exists to catch.
                if (DateTime.UtcNow - lastPing >= PingInterval)
                {
                    Heartbeat.Write(HeartbeatPath);
                    lastPing = DateTime.UtcNow;
                }

                var state = Store.LoadState();
                if (state is { Active: true } && !state.Expired)
                    ExplorerGuard.Enforce(state.FrozenExplorerAllowedRoots, Audit);
            }
            catch
            {
                // Never let a bad tick end the loop — that would silently drop enforcement
                // until the watchdog noticed the heartbeat go stale.
            }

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
        if (LastLogged.TryGetValue(message, out var last) && now - last < LogRepeatWindow) return;

        // Each distinct folder path is its own key, so drop expired ones rather than
        // accumulating an entry per folder the user browses over a long session.
        foreach (var stale in LastLogged.Where(e => now - e.Value >= LogRepeatWindow).ToList())
            LastLogged.Remove(stale.Key);

        LastLogged[message] = now;

        // Short timeout: a wedged pipe must not stall the heartbeat above into staleness.
        PipeClient.Send("LOG " + message, timeoutMs: 500);
    }
}
