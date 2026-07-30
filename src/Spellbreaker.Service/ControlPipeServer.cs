using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// Hosts a local named pipe so the (non-elevated) tray UI can ask the service to act. The
/// service is the sole authority: it re-validates every request through
/// <see cref="SessionManager"/> / <see cref="PlanManager"/> / <see cref="RootsManager"/>, so
/// the UI cannot bypass the cap, the folder requirement, the plan's anti-impulse delay — or
/// end a session early, for which there is deliberately no command at all.
///
/// Protocol (one line each, UTF-8):
///   "START &lt;minutes&gt; [folder|none]"  -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "STATUS"                        -&gt;  "ACTIVE &lt;secondsRemaining&gt; &lt;mode&gt;" | "IDLE"
///   "ROOT"                          -&gt;  "OK &lt;folder&gt;" | "OK (none)"
///   "ROOT SET &lt;folder path&gt;"        -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "ROOT CLEAR"                    -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "PLAN" / "PLAN STATUS"          -&gt;  human-readable active (and any pending) plan
///   "PLAN SET &lt;one-line JSON&gt;"      -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "BLOCK" / "BLOCK STATUS"        -&gt;  human-readable active (and any pending) exe blocks
///   "BLOCK GET"                     -&gt;  the active blocks as one-line JSON, for the editor
///   "BLOCK SET &lt;one-line JSON&gt;"     -&gt;  "OK &lt;message&gt;" | "ERR &lt;message&gt;"
///   "TERM &lt;pid,pid,...&gt;"            -&gt;  "OK"   (tray's interactive-shell report)
///   "LOG &lt;text&gt;"                    -&gt;  "OK"   (audit relay from the tray's guards)
///
/// Note: there is deliberately no STOP, and no way to <i>weaken</i> the plan without the
/// built-in delay — the service applies <see cref="PlanManager"/>'s rules, not the UI.
/// </summary>
public sealed class ControlPipeServer : BackgroundService
{
    private static readonly JsonSerializerOptions PlanJsonOpts = new() { PropertyNameCaseInsensitive = true };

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
            return s.Running ? $"ACTIVE {(int)s.Remaining.TotalSeconds} {s.Mode.ToWord()}" : "IDLE";
        }

        // Each of these carries free-form text (a path, JSON, a pid list) that must not be
        // chopped up by a generic split, so they are routed on their prefix first.
        if (command.StartsWith("PLAN", StringComparison.OrdinalIgnoreCase))
            return DispatchPlan(command);

        if (command.StartsWith("BLOCK", StringComparison.OrdinalIgnoreCase))
            return DispatchBlock(command);

        if (command.StartsWith("ROOT", StringComparison.OrdinalIgnoreCase))
            return DispatchRoot(command);

        var parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);

        // The tray's terminal guard reports which shells own a visible window; only the tray can
        // see that (session 0 has no window station) and only we can kill an elevated one. The
        // report is re-validated before anything is killed — see TerminalEnforcer.
        if (parts.Length >= 1 && parts[0].Equals("TERM", StringComparison.OrdinalIgnoreCase))
        {
            // A bare "TERM" is a retraction: the tray is still watching and currently sees no
            // interactive shell. It must be accepted, not rejected as malformed — otherwise the
            // previous list ages out instead of being withdrawn.
            TerminalEnforcer.Report(parts.Length == 2 ? ParsePids(parts[1]) : Array.Empty<int>());
            return "OK";
        }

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
            return DispatchStart(parts[1]);

        return "ERR Unknown command.";
    }

    /// <summary>"START &lt;minutes&gt; [folder|none]" — mode defaults to folder when omitted.</summary>
    private static string DispatchStart(string arguments)
    {
        var tokens = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is < 1 or > 2)
            return "ERR Usage: START <minutes> [folder|none]";

        if (!int.TryParse(tokens[0], out var minutes))
            return "ERR Minutes must be a whole number.";

        var mode = LockMode.Folder;
        if (tokens.Length == 2 && !LockModes.TryParse(tokens[1], out mode))
            return "ERR Mode must be 'folder' or 'none'.";

        var result = SessionManager.Start(minutes, mode);
        Log.Write($"START {minutes} {mode.ToWord()} -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    private static string DispatchPlan(string command)
    {
        // Split into at most 3 tokens so a JSON payload keeps its internal spaces.
        var tokens = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var planState = Store.LoadPlan();

        if (tokens.Length == 1 || tokens[1].Equals("STATUS", StringComparison.OrdinalIgnoreCase))
        {
            var s = $"PLAN {planState.Active}";
            if (planState.HasPending)
                s += $"; pending '{planState.Pending}' at " +
                     $"{planState.PendingEffectiveUtc!.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
            return s;
        }

        if (tokens.Length != 3 || !tokens[1].Equals("SET", StringComparison.OrdinalIgnoreCase))
            return "ERR Usage: PLAN [STATUS] | PLAN SET <json>";

        WeeklyPlan? desired;
        try
        {
            desired = JsonSerializer.Deserialize<WeeklyPlan>(tokens[2], PlanJsonOpts);
        }
        catch (JsonException ex)
        {
            return "ERR Plan is not valid JSON: " + ex.Message;
        }
        if (desired is null) return "ERR Plan is empty.";

        var result = PlanManager.Request(planState, desired, DateTime.UtcNow);
        if (result.Ok) Store.SavePlan(planState);
        Log.Write($"PLAN SET '{desired}' -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    /// <summary>
    /// The per-folder exe blocks. Like <c>PLAN SET</c>, the whole map is submitted at once: the
    /// anti-impulse rule is applied to the change as a whole, and accepting per-entry removals would
    /// let an unblock slip through as a sequence of individually-innocent steps.
    /// </summary>
    private static string DispatchBlock(string command)
    {
        // Split into at most 3 tokens so a JSON payload keeps its internal spaces.
        var tokens = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var blockState = Store.LoadBlocks();

        if (tokens.Length == 1 || tokens[1].Equals("STATUS", StringComparison.OrdinalIgnoreCase))
        {
            var s = $"BLOCK {blockState.Active}";
            if (blockState.HasPending)
                s += $"; pending '{blockState.Pending}' at " +
                     $"{blockState.PendingEffectiveUtc!.Value.ToLocalTime():yyyy-MM-dd HH:mm}";
            return s;
        }

        // The editor needs the exact active set to edit against, which the human-readable summary
        // above deliberately isn't. The tray can read blocks.json directly, but going through the
        // pipe keeps it working if the data dir's ACL ever tightens further.
        if (tokens.Length == 2 && tokens[1].Equals("GET", StringComparison.OrdinalIgnoreCase))
            return "OK " + JsonSerializer.Serialize(blockState.Active);

        if (tokens.Length != 3 || !tokens[1].Equals("SET", StringComparison.OrdinalIgnoreCase))
            return "ERR Usage: BLOCK [STATUS] | BLOCK GET | BLOCK SET <json>";

        FolderBlocks? desired;
        try
        {
            desired = JsonSerializer.Deserialize<FolderBlocks>(tokens[2], PlanJsonOpts);
        }
        catch (JsonException ex)
        {
            return "ERR Blocks are not valid JSON: " + ex.Message;
        }
        if (desired is null) return "ERR Blocks are empty.";

        var result = BlockManager.Request(blockState, desired, DateTime.UtcNow);
        if (result.Ok) Store.SaveBlocks(blockState);
        Log.Write($"BLOCK SET '{desired}' -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    private static string DispatchRoot(string command)
    {
        // Split into at most 3 tokens so the folder path keeps any internal spaces.
        var tokens = command.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length == 1)
            return "OK " + (RootsManager.Current() ?? "(none)");

        if (tokens.Length == 2 && tokens[1].Equals("CLEAR", StringComparison.OrdinalIgnoreCase))
        {
            var cleared = RootsManager.ClearAllowedRoot();
            Log.Write($"ROOT CLEAR -> {(cleared.Ok ? "OK" : "ERR")}: {cleared.Message}");
            return (cleared.Ok ? "OK " : "ERR ") + cleared.Message;
        }

        if (tokens.Length != 3 || !tokens[1].Equals("SET", StringComparison.OrdinalIgnoreCase))
            return "ERR Usage: ROOT | ROOT SET <folder path> | ROOT CLEAR";

        var result = RootsManager.SetAllowedRoot(tokens[2].Trim());
        Log.Write($"ROOT SET {tokens[2]} -> {(result.Ok ? "OK" : "ERR")}: {result.Message}");
        return (result.Ok ? "OK " : "ERR ") + result.Message;
    }

    /// <summary>
    /// Parse a comma-separated pid list, dropping anything unparseable rather than failing the
    /// whole report — a malformed entry should cost one shell's enforcement for one tick, not
    /// all of it.
    /// </summary>
    private static int[] ParsePids(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => int.TryParse(t, out var pid) ? pid : -1)
            .Where(pid => pid > 0)
            .Distinct()
            .ToArray();
}
