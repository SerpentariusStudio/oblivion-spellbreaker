using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Spellbreaker.Service;

/// <summary>
/// Backstop for the VS Code guard extension (<c>vscode-extension/spellbreaker-guard</c>),
/// which does the real per-window/per-tab enforcement from inside VS Code. An extension
/// can be turned off from the Extensions panel in a few clicks — much lower friction than
/// this project's usual bar — so this watchdog closes the gap: the extension pings a
/// heartbeat file roughly once a second while a session is active, and if <c>Code.exe</c>
/// is running but the ping has gone stale (extension disabled, uninstalled, or VS Code
/// simply doesn't have it installed), the whole window gets killed. Disabling the guard
/// becomes self-defeating rather than a clean escape.
/// </summary>
public static class VsCodeGuardWatchdog
{
    /// <summary>Grace period after Code.exe first appears before a heartbeat is required, to
    /// cover normal extension-activation latency on a fresh launch.</summary>
    private const int GraceSeconds = 20;

    /// <summary>How old a heartbeat may be (the extension pings ~every 1s) before it's stale.</summary>
    private const int StaleAfterSeconds = 10;

    private static DateTime? _firstSeenUtc;

    public static void Enforce(IReadOnlyCollection<string> allowedRoots)
    {
        if (allowedRoots.Count == 0) return;

        var codeProcesses = Process.GetProcessesByName("Code");
        try
        {
            if (codeProcesses.Length == 0)
            {
                _firstSeenUtc = null; // nothing running — next launch gets a fresh grace period
                return;
            }

            _firstSeenUtc ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _firstSeenUtc.Value < TimeSpan.FromSeconds(GraceSeconds))
                return; // fresh launch — give the extension a chance to activate and ping once

            if (IsHeartbeatFresh()) return;

            foreach (var proc in codeProcesses)
            {
                try { proc.Kill(entireProcessTree: true); }
                catch { /* already gone */ }
            }
            Log.Write("VS Code guard heartbeat lost (extension disabled/missing?) — window(s) closed.");
            _firstSeenUtc = null;
        }
        finally
        {
            foreach (var p in codeProcesses) p.Dispose();
        }
    }

    private static bool IsHeartbeatFresh()
    {
        try
        {
            var path = HeartbeatPath();
            if (path is null || !File.Exists(path)) return false;

            var heartbeat = JsonSerializer.Deserialize<Heartbeat>(File.ReadAllText(path));
            if (heartbeat?.LastSeenUtc is not { } lastSeen) return false;

            return DateTime.UtcNow - lastSeen < TimeSpan.FromSeconds(StaleAfterSeconds);
        }
        catch
        {
            return false; // unreadable/corrupt — treated as stale, same as a missing file
        }
    }

    /// <summary>
    /// The heartbeat lives under the interactive user's own profile (user-writable, unlike
    /// the SYSTEM-owned data dir) — resolved via the active console session, which is the
    /// standard way for a SYSTEM service to find "the logged-in user" on a single-user
    /// machine. Returns null if there's no console session to resolve.
    /// </summary>
    private static string? HeartbeatPath()
    {
        var user = GetActiveConsoleUserName();
        return string.IsNullOrEmpty(user)
            ? null
            : Path.Combine(@"C:\Users", user, "AppData", "Local", "Spellbreaker", "vscode-heartbeat.json");
    }

    private sealed class Heartbeat
    {
        public DateTime? LastSeenUtc { get; set; }
    }

    // ---- WTS interop: resolve the interactive (console) user's name -------------------

    private const int WtsUserNameClass = 5; // WTS_INFO_CLASS.WTSUserName

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, uint sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    private static string? GetActiveConsoleUserName()
    {
        var sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF) return null; // no one logged into the console right now

        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsUserNameClass, out var buffer, out _))
            return null;

        try
        {
            var name = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }
}
