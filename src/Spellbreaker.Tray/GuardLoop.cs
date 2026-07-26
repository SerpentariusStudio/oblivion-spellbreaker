using System.Collections.Generic;
using System.Diagnostics;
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
/// <para>Deliberately its own thread rather than the UI's <c>DispatcherTimer</c>:
/// <c>Shell.Application</c> calls are synchronous cross-process COM into explorer.exe, and a
/// hung Explorer would otherwise freeze the countdown window. It's an STA thread because
/// that is the apartment <c>Shell.Application</c> expects.</para>
///
/// <para>Two threads, not one. The heartbeat that <c>TrayGuardWatchdog</c> watches has to
/// keep flowing while the guard thread is parked inside a slow COM call — closing windows
/// makes Explorer briefly unresponsive, and pings written from the guard thread itself
/// stalled behind exactly that, so the service killed and relaunched a tray that was
/// working fine. The ping thread only touches a small file, so it cannot block; to keep the
/// heartbeat honest it stops pinging if the guard thread stops making progress entirely,
/// which is the real "wedged" case the watchdog exists to catch.</para>
/// </summary>
internal static class GuardLoop
{
    /// <summary>How often to ping. Well inside the watchdog's staleness threshold, while not
    /// rewriting a file twice a second for the life of the machine.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the guard thread may make no progress before the tray declares itself
    /// unhealthy and lets the heartbeat lapse. Generous on purpose: this must sit well above
    /// the worst legitimate COM stall, since the penalty is being killed and relaunched.
    /// A tray that is killed outright still stops pinging instantly, so tampering is caught
    /// just as fast as before — only genuine slowness is forgiven.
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

    /// <summary>Written by the guard thread, read by the ping thread. <see cref="long"/> ticks
    /// rather than <see cref="DateTime"/> so the exchange is atomic on all architectures.</summary>
    private static long _lastProgressTicks = DateTime.UtcNow.Ticks;

    private static string HeartbeatPath =>
        Path.Combine(Constants.UserDataDir, Constants.TrayHeartbeatFileName);

    public static void Start()
    {
        // IsBackground on both: neither must keep the process alive after the UI shuts down.
        var guard = new Thread(RunGuard) { IsBackground = true, Name = "Spellbreaker guard" };
        guard.SetApartmentState(ApartmentState.STA); // the apartment Shell.Application expects
        guard.Start();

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
            var lastProgress = new DateTime(Interlocked.Read(ref _lastProgressTicks), DateTimeKind.Utc);
            if (DateTime.UtcNow - lastProgress < GuardStuckAfter)
                Heartbeat.Write(HeartbeatPath);

            Thread.Sleep(PingInterval);
        }
    }

    private static void RunGuard()
    {
        while (true)
        {
            try
            {
                var state = Store.LoadState();
                if (state is { Active: true } && !state.Expired)
                {
                    var started = Stopwatch.StartNew();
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
            Interlocked.Exchange(ref _lastProgressTicks, DateTime.UtcNow.Ticks);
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

        // Short timeout: this runs on the guard thread, so a wedged pipe must not stall
        // enforcement any longer than necessary.
        PipeClient.Send("LOG " + message, timeoutMs: 500);
    }
}
