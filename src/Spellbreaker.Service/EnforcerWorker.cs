using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// The enforcer. Every <see cref="Constants.PollIntervalMs"/> it loads the authoritative
/// state and, while a session is active, terminates any running process whose image name
/// is on the frozen denylist (minus the never-kill guard). Handles expiry and resume.
/// </summary>
public sealed class EnforcerWorker : BackgroundService
{
    private bool _wasActive;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.Write("Enforcer started.");

        // Make sure a schedule exists on disk (default: nightly 22:00–06:00) so the tray
        // can read it and the operator can see what's in force.
        Store.SeedScheduleIfMissing();

        // Resume semantics: if we come up (e.g. after a reboot) and a session is still
        // within its deadline, it stays locked. Reboot is not an escape hatch.
        var resumed = Store.LoadState();
        if (resumed is { Active: true } && !resumed.Expired)
        {
            _wasActive = true;
            Log.Write($"Resumed active session, {FormatRemaining(resumed.Remaining)} remaining.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Write($"Tick error: {ex.Message}");
            }

            await Task.Delay(Constants.PollIntervalMs, stoppingToken).ContinueWith(_ => { });
        }
    }

    private void Tick()
    {
        // The nightly scheduler runs first: it may arm (or extend) the authoritative
        // session before we read it below, so a scheduled window enforces on this same tick.
        ApplySchedule();

        var state = Store.LoadState();

        if (!state.Active)
        {
            if (_wasActive) { _wasActive = false; Log.Write("Idle."); }
            return;
        }

        // Expiry — the one and only way out.
        if (state.Expired)
        {
            EndSession(state);
            return;
        }

        if (!_wasActive)
        {
            _wasActive = true;
            Log.Write($"Session active: {FormatRemaining(state.Remaining)} remaining, " +
                      $"{state.FrozenDenylist.Count} denied process name(s).");
        }

        EnforceKills(state.FrozenDenylist);

        // Note the asymmetry: the folder restrictions are enforced by guards inside the
        // user's session (the tray for Explorer, the extension for VS Code), because
        // session 0 has no access to the desktop. All the service does here is make sure
        // those guards are still running.
        TrayGuardWatchdog.Enforce(state.FrozenExplorerAllowedRoots);
        VsCodeGuardWatchdog.Enforce(state.FrozenVsCodeAllowedRoots);
    }

    /// <summary>
    /// Nightly scheduler. Promotes any due schedule change, then — if the wall clock is
    /// inside the active window — makes sure an unbreakable session is armed to cover it.
    /// The window only <i>starts</i> the lock; once armed, enforcement runs off the ordinary
    /// session state (frozen denylist, no early exit, absolute UTC end), so disabling the
    /// schedule mid-window, a reboot, or a clock change cannot cut the night short.
    /// </summary>
    private void ApplySchedule()
    {
        var schedule = Store.LoadSchedule();

        // A staged change becomes effective only after its delay — and even then it just
        // governs future arming, never a session already locked in for tonight.
        if (ScheduleManager.PromoteIfDue(schedule, DateTime.UtcNow))
        {
            Store.SaveSchedule(schedule);
            Log.Write($"Scheduled change now in effect: {schedule.Active}.");
        }

        if (!ScheduleMath.TryCurrentWindowEnd(schedule.Active, DateTime.Now, out var endLocal))
            return;

        var endUtc = DateTime.SpecifyKind(endLocal, DateTimeKind.Local).ToUniversalTime();
        var state = Store.LoadState();

        if (state is { Active: true } && !state.Expired)
        {
            // Something is already locked (a manual session, or an earlier arming). Never
            // shorten it — but do extend it so it can't end before the scheduled window does.
            if (state.EndUtc is { } current && current < endUtc)
            {
                state.EndUtc = endUtc;
                Store.SaveState(state);
                Log.Write($"Nightly window extends the active lock to {endUtc.ToLocalTime():HH:mm} local.");
            }
            return;
        }

        // Idle inside the window → arm it as a full session, freezing the denylist now.
        var config = Store.LoadConfig();
        var armed = new SessionState
        {
            Active = true,
            StartedUtc = DateTime.UtcNow,
            EndUtc = endUtc,
            DurationMinutes = Math.Max(1, (int)Math.Ceiling((endUtc - DateTime.UtcNow).TotalMinutes)),
            FrozenDenylist = SessionManager.NormalizeAll(config.Denylist).ToList(),
            FrozenVsCodeAllowedRoots = new List<string>(config.VsCodeAllowedRoots),
            FrozenExplorerAllowedRoots = new List<string>(config.ExplorerAllowedRoots),
        };
        Store.SaveState(armed);
        Log.Write($"Nightly schedule armed: locked until {endUtc.ToLocalTime():HH:mm} local, " +
                  $"{armed.FrozenDenylist.Count} denied name(s).");
    }

    private static void EnforceKills(IReadOnlyCollection<string> frozenDenylist)
    {
        if (frozenDenylist.Count == 0) return;
        var deny = new HashSet<string>(frozenDenylist, StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var name = proc.ProcessName; // already without ".exe"
                if (NeverKill.IsProtected(name)) continue;
                if (!deny.Contains(name)) continue;

                proc.Kill(entireProcessTree: true);
                Log.Write($"Blocked: {name} (pid {proc.Id}).");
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

    private void EndSession(SessionState state)
    {
        state.Active = false;
        state.EndUtc = null;
        state.FrozenDenylist.Clear();
        Store.SaveState(state);
        _wasActive = false;
        Log.Write("Session complete — config unfrozen, back to idle.");
    }

    private static string FormatRemaining(TimeSpan t) =>
        $"{(int)t.TotalMinutes}m {t.Seconds:00}s";
}
