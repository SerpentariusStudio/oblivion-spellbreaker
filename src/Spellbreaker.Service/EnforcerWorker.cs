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
        Store.SeedBlocksIfMissing();

        // A plan written before rows carried folders has Folder rows with no folder. Those used to
        // arm as None — a blackout nobody asked for — and are now inert Undecided rows instead.
        // Rewrite them once here so the file matches what is being enforced.
        foreach (var entry in Store.MigratePlanIfNeeded())
            Log.Write($"Plan entry '{entry}' had folder mode with no folder — now undecided (inert). " +
                      "Pick a folder for it in the weekly plan editor.");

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

        // The cross-project block: binaries that are fine in general but not while *this* folder is
        // the one you're confined to. Folder mode only — None has no allowed folder.
        EnforceBlockedExes(state);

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

        // Blocks are staged and promoted on the same terms as the plan, so a due unblock lands here
        // rather than needing its own timer.
        var blockState = Store.LoadBlocks();
        if (BlockManager.PromoteIfDue(blockState, DateTime.UtcNow))
        {
            Store.SaveBlocks(blockState);
            Log.Write($"Staged exe-block change now in effect: {blockState.Active}.");
        }

        if (!PlanMath.TryCurrentWindow(
                planState.Active, DateTime.Now, out var mode, out var endLocal, out var folders))
            return;

        var endUtc = DateTime.SpecifyKind(endLocal, DateTimeKind.Local).ToUniversalTime();
        var state = Store.LoadState();

        if (state.Running)
        {
            // Something is already locked (a manual session, or an earlier arming). Never
            // shorten or loosen it — but do tighten the mode and push the deadline out so it
            // can't end before the scheduled window does.
            //
            // The running lock's frozen folder is deliberately left alone. A window whose mode ties
            // with it would otherwise swap out from under you what you are allowed to have open
            // mid-session, which is either a loosening or a surprise — and the frozen state is
            // supposed to be the complete description of a lock already in force.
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

        ArmFromPlan(mode, endUtc, folders);
    }

    /// <summary>
    /// Arm a window as a full session, freezing everything now.
    ///
    /// <para>The folders come from the <b>plan rows themselves</b> (<see cref="PlanEntry.Folder"/>),
    /// not from the manual pick in config.json. The manual pick is cleared at the end of every
    /// session by design, so a scheduled Folder window could essentially never find one waiting —
    /// which is why such windows used to arm as None, blacking out a day that was meant to be
    /// workable.</para>
    ///
    /// <para>A Folder window that still has no usable folder here (a hand-edited plan file, or a
    /// folder deleted since it was chosen) is <b>skipped, not downgraded</b>. Arming a surprise
    /// blackout is the worse failure: an absent lock is visible in the tray and costs an unenforced
    /// window, whereas a blackout nobody chose costs the day's work. Validation rejects this shape
    /// at edit time, so reaching it means the file was changed behind the editor's back.</para>
    /// </summary>
    private void ArmFromPlan(LockMode mode, DateTime endUtc, List<string> planFolders)
    {
        var config = Store.LoadConfig();

        var roots = new List<string>();
        if (mode == LockMode.Folder)
        {
            roots = planFolders.Where(f => Directory.Exists(f)).ToList();
            if (roots.Count == 0)
            {
                Log.Write("Plan window wanted folder mode but names no usable folder " +
                          $"({(planFolders.Count == 0 ? "none set" : string.Join(", ", planFolders))}) — " +
                          "skipping the window rather than arming a blackout. Fix it in the weekly plan editor.");
                return;
            }
        }

        var armed = new SessionState
        {
            Active = true,
            Mode = mode,
            StartedUtc = DateTime.UtcNow,
            EndUtc = endUtc,
            DurationMinutes = Math.Max(1, (int)Math.Ceiling((endUtc - DateTime.UtcNow).TotalMinutes)),
            FrozenDenylist = SessionManager.NormalizeAll(config.Denylist).ToList(),
            FrozenVsCodeAllowedRoots = new List<string>(roots),
            FrozenExplorerAllowedRoots = new List<string>(roots),
            FrozenTerminalGuiDenylist = SessionManager.NormalizeAll(config.TerminalGuiDenylist).ToList(),
            FrozenTerminalShellDenylist = SessionManager.NormalizeAll(config.TerminalShellDenylist).ToList(),
            FrozenNoneModeDenylist = SessionManager.NormalizeAll(config.NoneModeDenylist).ToList(),
        };
        SessionManager.FreezeBlocks(armed, roots);

        Store.SaveState(armed);
        Log.Write($"Plan armed: {mode.ToWord()} mode until {endUtc.ToLocalTime():ddd HH:mm} local, " +
                  $"{armed.FrozenDenylist.Count} denied name(s), allowed folder: {DescribeRoots(armed)}, " +
                  $"{armed.FrozenBlockedExePaths.Count + armed.FrozenBlockedExeNames.Count} exe block(s).");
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
    /// The per-folder exe block. Kills binaries that are perfectly fine in general but not while
    /// this particular folder is the one you're confined to — the folder restriction alone cannot
    /// stop them, since a built .exe does not need its source folder open to run.
    ///
    /// <para>Path entries are matched with <see cref="PathRules.IsUnder"/>, giving "this exact
    /// executable, or anything beneath this directory" from one rule. A process whose path cannot be
    /// read is left alone: refusing to kill something we could not identify is the safe direction.</para>
    /// </summary>
    private static void EnforceBlockedExes(SessionState state)
    {
        if (state.FrozenBlockedExePaths.Count == 0 && state.FrozenBlockedExeNames.Count == 0) return;

        var names = new HashSet<string>(state.FrozenBlockedExeNames, StringComparer.OrdinalIgnoreCase);
        var paths = state.FrozenBlockedExePaths;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var name = proc.ProcessName; // already without ".exe"
                if (NeverKill.IsProtected(name)) continue;

                string reason;
                if (names.Contains(name))
                {
                    reason = "name";
                }
                else if (paths.Count > 0 &&
                         ProcessImage.TryGetPath(proc.Id, out var image) &&
                         PathRules.IsUnder(image, paths))
                {
                    reason = "path";
                }
                else
                {
                    continue;
                }

                proc.Kill(entireProcessTree: true);
                Log.Write($"Blocked (folder-exe by {reason}): {name} (pid {proc.Id}).");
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
        state.FrozenBlockedExePaths.Clear();
        state.FrozenBlockedExeNames.Clear();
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
