using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// Hosts a local named pipe so the (non-elevated) tray UI can ask the service to START a
/// session. The service is the sole authority: it re-validates every request through
/// <see cref="SessionManager"/>, so the UI cannot bypass the cap or end a session early —
/// there is deliberately no STOP command.
///
/// Protocol (one line each, UTF-8):
///   "START &lt;minutes&gt;"  -&gt;  "OK &lt;message&gt;"  |  "ERR &lt;message&gt;"
///   "STATUS"            -&gt;  "ACTIVE &lt;secondsRemaining&gt;"  |  "IDLE"
///   "SCHED"             -&gt;  human-readable active (and any pending) schedule
///   "SCHED SET on HH:mm HH:mm" | "SCHED SET off"  -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "ROOT SET &lt;folder path&gt;" -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "LOG &lt;text&gt;"        -&gt;  "OK"   (audit relay from the tray's in-session guards)
///
/// Note: there is deliberately no STOP, and no way to <i>weaken</i> the schedule without the
/// built-in delay — the service applies <see cref="ScheduleManager"/>'s rules, not the UI.
/// </summary>
public sealed class ControlPipeServer : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Log.Write($"Control pipe listening on \\\\.\\pipe\\{Constants.ControlPipeName}");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var server = CreateServer();
                await server.WaitForConnectionAsync(stoppingToken);
                await HandleClientAsync(server);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Write($"Pipe error: {ex.Message}");
                await Task.Delay(500, stoppingToken).ContinueWith(_ => { });
            }
        }
    }

    private static NamedPipeServerStream CreateServer()
    {
        // Allow any authenticated user to connect (the tray runs unelevated), while the
        // service stays the only thing that can act on a request.
        var security = new PipeSecurity();
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        security.AddAccessRule(new PipeAccessRule(
            users,
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            Constants.ControlPipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            pipeSecurity: security);
    }

    private static async Task HandleClientAsync(NamedPipeServerStream server)
    {
        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(server, new UTF8Encoding(false)) { AutoFlush = true };

        var line = await reader.ReadLineAsync();
        if (line is null) return;

        var response = Dispatch(line.Trim());
        await writer.WriteLineAsync(response);
        try { server.WaitForPipeDrain(); } catch { /* client already gone */ }
    }

    private static string Dispatch(string command)
    {
        if (command.Equals("STATUS", StringComparison.OrdinalIgnoreCase))
        {
            var s = Store.LoadState();
            return s is { Active: true } && !s.Expired
                ? $"ACTIVE {(int)s.Remaining.TotalSeconds}"
                : "IDLE";
        }

        if (command.StartsWith("SCHED", StringComparison.OrdinalIgnoreCase))
            return DispatchSchedule(command);

        // Handled before the generic split below since a folder path can contain spaces.
        if (command.StartsWith("ROOT ", StringComparison.OrdinalIgnoreCase))
            return DispatchRoot(command);

        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

        // The tray's in-session guards run unelevated and cannot append to the SYSTEM-owned
        // log, so they relay audit lines here. Tagged as relayed: unlike everything else in
        // the log this text originates outside the service, and nothing acts on it.
        if (parts.Length == 2 && parts[0].Equals("LOG", StringComparison.OrdinalIgnoreCase))
        {
            var text = parts[1].Length > 300 ? parts[1][..300] : parts[1];
            Log.Write("[tray] " + text);
            return "OK";
        }

        if (parts.Length == 2 && parts[0].Equals("START", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(parts[1], out var minutes))
                return "ERR Minutes must be a whole number.";

            var result = SessionManager.Start(minutes);
            Log.Write($"START {minutes} -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
            return (result.Ok ? "OK " : "ERR ") + result.Message;
        }

        return "ERR Unknown command.";
    }

    private static string DispatchSchedule(string command)
    {
        // "SCHED" / "SCHED STATUS" — report the active (and any pending) schedule.
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var schedule = Store.LoadSchedule();

        if (tokens.Length == 1 || tokens[1].Equals("STATUS", StringComparison.OrdinalIgnoreCase))
        {
            var s = $"SCHED {schedule.Active}";
            if (schedule.HasPending)
                s += $"; pending '{schedule.Pending}' at {schedule.PendingEffectiveUtc!.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
            return s;
        }

        if (!tokens[1].Equals("SET", StringComparison.OrdinalIgnoreCase))
            return "ERR Usage: SCHED [STATUS] | SCHED SET on HH:mm HH:mm | SCHED SET off";

        // "SCHED SET off"
        if (tokens.Length >= 3 && tokens[2].Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            var desired = schedule.Active.Clone();
            desired.Enabled = false;
            return ApplyScheduleChange(schedule, desired);
        }

        // "SCHED SET on HH:mm HH:mm"
        if (tokens.Length == 5 && tokens[2].Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseHm(tokens[3], out var start) || !TryParseHm(tokens[4], out var end))
                return "ERR Times must be HH:mm (24-hour), e.g. SCHED SET on 22:00 06:00.";

            var desired = new NightlySchedule { Enabled = true, StartLocal = start, EndLocal = end };
            return ApplyScheduleChange(schedule, desired);
        }

        return "ERR Usage: SCHED SET on HH:mm HH:mm | SCHED SET off";
    }

    private static string ApplyScheduleChange(ScheduleState schedule, NightlySchedule desired)
    {
        var result = ScheduleManager.Request(schedule, desired, DateTime.UtcNow);
        if (result.Ok) Store.SaveSchedule(schedule);
        Log.Write($"SCHED SET {desired} -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    private static string DispatchRoot(string command)
    {
        // Split into at most 3 tokens so the folder path keeps any internal spaces.
        var tokens = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 3 || !tokens[1].Equals("SET", StringComparison.OrdinalIgnoreCase))
            return "ERR Usage: ROOT SET <folder path>";

        var result = RootsManager.SetExtraRoot(tokens[2].Trim());
        Log.Write($"ROOT SET {tokens[2]} -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    private static bool TryParseHm(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", out time) || TimeOnly.TryParse(text, out time);
}
