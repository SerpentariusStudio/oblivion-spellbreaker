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
