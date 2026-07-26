using System.Diagnostics;
using System.Runtime.InteropServices;
using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>
/// Closes any File Explorer window not browsing an allowed folder (or a subfolder of
/// one). Uses the <c>Shell.Application</c> COM object, which reports each window's real
/// folder path — unlike the window title, which Explorer often leaves ambiguous or
/// without a path at all. Reactive, like the rest of the enforcer: a window can be
/// visible for up to one poll tick before it closes.
/// </summary>
public static class ExplorerGuard
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static void Enforce(IReadOnlyCollection<string> allowedRoots)
    {
        if (allowedRoots.Count == 0) return;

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
                    Log.Write($"Explorer window closed (path: '{path ?? "(virtual folder)"}').");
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
