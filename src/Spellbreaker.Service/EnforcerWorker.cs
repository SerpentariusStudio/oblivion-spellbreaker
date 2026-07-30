using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// The enforcer. Every <see cref="Constants.PollIntervalMs"/> it loads the authoritative
/// state and, while a session is active, terminates any running process whose image name
/// is on the frozen denylist (minus the never-kill guard), applies whatever the session's
/// <see cref="LockMode"/> forbids on top, and keeps the in-session guards alive. Handles
/// arming from the weekly plan, expiry, and resume across reboot.
/// </summary>
public sealed class EnforcerWorker : BackgroundService
{
    private bool _wasActive;
    private LockMode _lastMode;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.Write("Enforcer started.");

        // Make sure a plan exists on disk (default: every night 17:00–05:00 in None mode, or a
        // migration of a v1 schedule.json) so the tray can read and edit it.
        Store.SeedPlanIfMissing();

        // Resume semantics: if we come up (e.g. after a reboot) and a session is still
        // within its deadline, it stays locked. Reboot is not an escape hatch.
        var resumed = Store.LoadState();
        if (resumed.Running)
        {
            _wasActive = true;
            _lastMode = resumed.Mode;
            Log.Write($"Resumed active session ({resumed.Mode.ToWord()} mode), " +
                      $"{SessionManager.Describe(resumed.Remaining)} remaining.");
        }
        else if (RootsManager.Current() is { } stale)
        {
            // The pick belongs to the one session it was made for, so nothing should be on file
            // while idle. Normally the end-of-session clear handles that; this covers the cases
            // it cannot — an upgrade from a version that kept a default folder, or a crash
            // between the pick and the lock. Cheap, and it keeps "no folder by default" true
            // rather than nearly true.
            RootsManager.Clear();
            Log.Write($"Cleared a stale allowed folder left over while idle: {stale}");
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
        // The plan runs first: it may arm, tighten or extend the authoritative session before
        // we read it below, so a window enforces on this same tick.
        ApplyPlan();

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

        if (!_wasActive || _lastMode != state.Mode)
        {
            _wasActive = true;
            _lastMode = state.Mode;
            Log.Write($"Session active ({state.Mode.ToWord()} mode): " +
                      $"{SessionManager.Describe(state.Remaining)} remaining, " +
                      $"{state.FrozenDenylist.Count} denied process name(s), " +
                      $"allowed folder: {DescribeRoots(state)}.");
        }

        EnforceKills(state.FrozenDenylist);

        // None mode's extras: terminal emulators and VS Code die on sight, and the shells the
        // tray flagged as interactive get killed here where SYSTEM can reach elevated ones.
        TerminalEnforcer.Enforce(state);

        // Note the asymmetry: the folder restrictions are enforced by guards inside the
        // user's session (the tray for Explorer, the extension for VS Code), because
        // session 0 has no access to the desktop. All the service does here is make sure
        // those guards are still running.
        TrayGuardWatchdog.Enforce();
        VsCodeGuardWatchdog.Enforce(state);
    }

    /// <summary>
    /// The weekly scheduler. Promotes any due plan change, then — if the wall clock is inside
    /// one or more windows of the active plan — makes sure an unbreakable session is armed to
    /// cover them. The plan only ever <i>starts</i> or <i>tightens</i> a lock; once armed,
    /// enforcement runs off the ordinary frozen session state, so editing the plan mid-window,
    /// a reboot, or a clock change cannot cut the night short.
    /// </summary>
    private void ApplyPlan()
    {
        var planState = Store.LoadPlan();

        // A staged change becomes effective only after its delay — and even then it just
        // governs future arming, never a session already locked in for tonight.
        if (PlanManager.PromoteIfDue(planState, DateTime.UtcNow))
        {
            Store.SavePlan(planState);
            Log.Write($"Staged plan change now in effect: {planState.Active}.");
        }

        if (!PlanMath.TryCurrentWindow(planState.Active, DateTime.Now, out var mode, out var endLocal))
            return;

        var endUtc = DateTime.SpecifyKind(endLocal, DateTimeKind.Local).ToUniversalTime();
        var state = Store.LoadState();

        if (state.Running)
        {
            // Something is already locked (a manual session, or an earlier arming). Never
            // shorten or loosen it — but do tighten the mode and push the deadline out so it
            // can't end before the scheduled window does.
            var tightened = state.Tighten(mode);
            var extended = state.Extend(endUtc);
            if (!tightened && !extended) return;

            Store.SaveState(state);
            if (tightened)
                Log.Write($"Plan window tightened the active lock to {state.Mode.ToWord()} mode " +
                          $"until {state.EndUtc!.Value.ToLocalTime():HH:mm} local.");
            else
                Log.Write($"Plan window extends the active lock to {endUtc.ToLocalTime():HH:mm} local.");
            return;
        }

        ArmFromPlan(mode, endUtc);
    }

    /// <summary>
    /// Arm a window as a full session, freezing everything now.
    ///
    /// <para>A Folder window with no folder picked is armed as <see cref="LockMode.None"/>
    /// instead, and cannot be rescued mid-window. That is the deliberate fail-toward-enforcement
    /// choice: "Folder mode with nothing allowed" and "None" restrict the same folders, so the
    /// only question is whether the terminal stays open, and answering that with "yes, because
    /// you forgot to pick" would reward forgetting. Pick before the window opens.</para>
    /// </summary>
    private void ArmFromPlan(LockMode mode, DateTime endUtc)
    {
        var config = Store.LoadConfig();

        if (mode == LockMode.Folder && config.VsCodeAllowedRoots.Count == 0)
        {
            Log.Write("Plan window wanted folder mode but no folder was picked — arming as none mode.");
            mode = LockMode.None;
        }

        var armed = new SessionState
        {
            Active = true,
            Mode = mode,
            StartedUtc = DateTime.UtcNow,
            EndUtc = endUtc,
            DurationMinutes = Math.Max(1, (int)Math.Ceiling((endUtc - DateTime.UtcNow).TotalMinutes)),
            FrozenDenylist = SessionManager.NormalizeAll(config.Denylist).ToList(),
            FrozenVsCodeAllowedRoots = SessionManager.RootsFor(mode, config.VsCodeAllowedRoots),
            FrozenExplorerAllowedRoots = SessionManager.RootsFor(mode, config.ExplorerAllowedRoots),
            FrozenTerminalGuiDenylist = SessionManager.NormalizeAll(config.TerminalGuiDenylist).ToList(),
            FrozenTerminalShellDenylist = SessionManager.NormalizeAll(config.TerminalShellDenylist).ToList(),
            FrozenNoneModeDenylist = SessionManager.NormalizeAll(config.NoneModeDenylist).ToList(),
        };
        Store.SaveState(armed);
        Log.Write($"Plan armed: {mode.ToWord()} mode until {endUtc.ToLocalTime():ddd HH:mm} local, " +
                  $"{armed.FrozenDenylist.Count} denied name(s), allowed folder: {DescribeRoots(armed)}.");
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

    /// <summary>
    /// Return to idle. The picked folder is <b>cleared here</b>, so the next Folder lock has to
    /// be preceded by a fresh, deliberate choice rather than silently inheriting whatever was
    /// allowed last time. This is also the path a reboot across expiry takes — the state file
    /// comes back Active-but-expired and lands here — so the clear cannot be dodged by rebooting
    /// through the end of a session.
    /// </summary>
    private void EndSession(SessionState state)
    {
        state.Active = false;
        state.EndUtc = null;
        state.Mode = LockMode.Folder;
        state.FrozenDenylist.Clear();
        state.FrozenVsCodeAllowedRoots.Clear();
        state.FrozenExplorerAllowedRoots.Clear();
        state.FrozenTerminalGuiDenylist.Clear();
        state.FrozenTerminalShellDenylist.Clear();
        state.FrozenNoneModeDenylist.Clear();
        Store.SaveState(state);

        RootsManager.Clear();

        _wasActive = false;
        Log.Write("Session complete — config unfrozen, allowed folder cleared, back to idle.");
    }

    private static string DescribeRoots(SessionState state) =>
        state.FrozenVsCodeAllowedRoots.Count == 0
            ? "(none)"
            : string.Join(", ", state.FrozenVsCodeAllowedRoots);
}
