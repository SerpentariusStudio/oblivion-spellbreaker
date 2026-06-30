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

        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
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
}
