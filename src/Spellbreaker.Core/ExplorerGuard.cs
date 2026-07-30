using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spellbreaker.Core;

/// <summary>
/// Closes any File Explorer window not browsing an allowed folder (or a subfolder of
/// one). Uses the <c>Shell.Application</c> COM object, which reports each window's real
/// folder path — unlike the window title, which Explorer often leaves ambiguous or
/// without a path at all. Reactive, like the rest of the enforcer: a window can be
/// visible for up to one poll tick before it closes.
///
/// <para><b>Must run in the interactive user's session</b> — hence it lives here in Core
/// and is driven by <c>Spellbreaker.Tray</c>, not by the service. <c>Shell.Application</c>
/// resolves its window collection from the Running Object Table of the <i>caller's own</i>
/// session, and Explorer registers in the user's. A LocalSystem service sits in session 0,
/// so it gets a perfectly valid COM object back and an unconditionally empty collection:
/// the guard appears to run and silently enforces nothing. Session 0 has no route to the
/// user's shell — <c>EnumWindows</c> on <c>CabinetWClass</c> fails the same way, since
/// window enumeration is likewise per-window-station. The service's role is instead to
/// keep the tray alive (see <c>TrayGuardWatchdog</c>).</para>
/// </summary>
public static class ExplorerGuard
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <param name="allowedRoots">The session's frozen roots. <b>An empty collection means
    /// "close every Explorer window"</b>, not "no restriction" — that is exactly what
    /// <see cref="LockMode.None"/> is, and callers must therefore only call this while a
    /// session is running. Getting this backwards would silently disable the whole guard on the
    /// nights it matters most.</param>
    /// <param name="log">Audit sink. The tray has no write access to the SYSTEM-owned log,
    /// so it relays through the service's control pipe.</param>
    public static void Enforce(IReadOnlyCollection<string> allowedRoots, Action<string>? log = null)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;

            // Two-phase: decide what to close while enumerating, then close afterwards —
            // mutating the live Shell.Application window collection mid-enumeration is asking
            // for trouble.
            var toClose = new List<(dynamic Window, string? Path)>();

            foreach (dynamic window in shell.Windows())
            {
                try
                {
                    long hwndRaw = window.HWND;
                    GetWindowThreadProcessId(new IntPtr(hwndRaw), out var pid);

                    using var proc = Process.GetProcessById((int)pid);
                    if (!proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                        continue; // some other Shell.Application client (e.g. a legacy IE window)

                    string? path = null;
                    try { path = (string?)window.Document.Folder.Self.Path; }
                    catch { /* virtual folder (This PC, Quick access, Network, ...) — no real path */ }

                    if (!PathRules.IsUnder(path, allowedRoots))
                        toClose.Add((window, path));
                }
                catch
                {
                    // This particular window is gone/inaccessible by the time we reached it.
                }
            }

            foreach (var (window, path) in toClose)
            {
                try
                {
                    window.Quit(); // closes only this one Explorer window
                    log?.Invoke($"Explorer window closed (path: '{path ?? "(virtual folder)"}').");
                }
                catch
                {
                    // Already closed by the user in the meantime — fine.
                }
            }
        }
        catch
        {
            // Shell.Application enumeration transiently failed (e.g. RPC busy) — retry next tick.
        }
    }
}
