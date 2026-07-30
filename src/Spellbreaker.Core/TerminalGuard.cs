using System.Runtime.InteropServices;

namespace Spellbreaker.Core;

/// <summary>
/// Finds the shells you could actually type into, so <see cref="LockMode.None"/> can kill
/// those and spare everything else. The distinction is load-bearing: <c>powershell.exe</c> and
/// <c>cmd.exe</c> are not only yours — scheduled tasks, silent installers and Windows
/// maintenance run them headlessly all day, and killing those indiscriminately would break the
/// machine rather than the habit. So a shell is a target only when its process family owns a
/// <b>visible window</b>.
///
/// <para><b>Must run in the interactive user's session</b> — hence it lives here in Core and is
/// driven by <c>Spellbreaker.Tray</c>, exactly like <see cref="ExplorerGuard"/>.
/// <c>EnumWindows</c> enumerates the caller's window station, and a LocalSystem service sits in
/// session 0: it would get an empty enumeration and silently conclude that every shell on the
/// machine is headless. The tray therefore identifies the candidates and the <i>service</i>
/// kills them — which also means an unelevated tray can still get an elevated shell closed,
/// since window enumeration (unlike sending it messages) is not blocked across integrity
/// levels.</para>
///
/// <para><b>What this does and does not catch on Windows 11 — measured, not assumed.</b> With
/// Windows Terminal as the default console host (the Win11 default), launching a shell hands the
/// console off to a long-lived <c>WindowsTerminal.exe</c> that is <i>neither an ancestor nor a
/// descendant</i> of the shell: the shell owns no window, its relay <c>conhost.exe</c> owns no
/// visible window either, and its conhost command line is byte-identical to that of a
/// <c>CreateNoWindow</c> background shell. From outside the process, an interactive Win11 shell
/// and a scheduled task's shell are therefore <b>indistinguishable</b> — so this method
/// deliberately flags neither, and returns nothing at all in that configuration.</para>
///
/// <para>That is not a gap, because it is not the path that closes an interactive shell. The
/// terminal emulator is killed by name from <see cref="Config.TerminalGuiDenylist"/>, which tears
/// down the console, and <b>a shell whose console is torn down exits</b> (verified directly: kill
/// a shell's console host and the shell goes with it). This method's job is the <i>other</i>
/// configuration — a classic <c>conhost</c> window, which does own a visible captioned window and
/// is not covered by the emulator list.</para>
///
/// <para>So: do not "fix" this by dropping the visible-window requirement to make it catch Win11
/// shells. That would kill every scheduled task, silent installer and maintenance script on the
/// machine, to no benefit — the emulator kill already closes what you can type into. And do not
/// remove the emulators from the GUI list on the assumption that this method covers them; on
/// Win11 it covers none of them.</para>
/// </summary>
public static class TerminalGuard
{
    /// <summary>
    /// PIDs of running processes named in <paramref name="shellNames"/> (normalized, no
    /// extension) that own a visible window, or have a descendant that does.
    ///
    /// <para>Descendants have to count because of how consoles are structured: for a classic
    /// console window the visible window belongs to <c>conhost.exe</c>, which is a <i>child</i> of
    /// the shell — <c>powershell.exe</c> itself owns no window at all. Checking only the process
    /// would therefore spare every classic console window.</para>
    ///
    /// <para><b>Ancestors deliberately do not count</b>, and that is the difference between this
    /// working and shredding the machine. Walking upward looks appealing — a shell inside Windows
    /// Terminal has the terminal's window above it — but it also flags any headless shell whose
    /// parent chain happens to reach something windowed, which is precisely the scheduled task /
    /// installer case that must be spared (it was flagging one in testing). It is also
    /// unnecessary: every terminal emulator is on
    /// <see cref="Config.TerminalGuiDenylist"/> and killed with its entire process tree, so the
    /// shells inside one — including a ConPTY child under <c>OpenConsole.exe</c>, which no
    /// downward walk from the shell would find — die with their terminal regardless.</para>
    /// </summary>
    public static List<int> FindInteractiveShellPids(IReadOnlyCollection<string> shellNames)
    {
        var hits = new List<int>();
        if (shellNames.Count == 0) return hits;

        try
        {
            var visible = VisibleWindowPids();
            if (visible.Count == 0) return hits;

            var processes = SnapshotProcesses();
            if (processes.Count == 0) return hits;

            var children = new Dictionary<int, List<int>>();
            foreach (var (pid, entry) in processes)
            {
                if (entry.ParentPid == pid) continue; // self-parented garbage; ignore the link
                if (!children.TryGetValue(entry.ParentPid, out var list))
                    children[entry.ParentPid] = list = new List<int>();
                list.Add(pid);
            }

            var wanted = new HashSet<string>(shellNames, StringComparer.OrdinalIgnoreCase);
            var self = Environment.ProcessId;

            foreach (var (pid, entry) in processes)
            {
                if (pid == self || pid <= 4) continue; // Idle/System are never shells
                if (!wanted.Contains(entry.NameNoExt)) continue;
                if (NeverKill.IsProtected(entry.NameNoExt)) continue;

                if (OwnsVisibleWindow(pid, children, visible))
                    hits.Add(pid);
            }
        }
        catch
        {
            // Enumeration failed transiently (a process vanished mid-walk, a snapshot was
            // refused). Report nothing rather than a partial answer; the next tick retries.
            return hits;
        }
        return hits;
    }

    private static bool OwnsVisibleWindow(
        int pid,
        Dictionary<int, List<int>> children,
        HashSet<int> visible)
    {
        if (visible.Contains(pid)) return true;

        // Descendants: the classic-console case, where conhost.exe holds the window below the
        // shell. Depth- and breadth-capped — a shell running a build can have a large subtree,
        // this walks on every poll, and a snapshot's parent links can in principle form a cycle
        // when a pid has been reused.
        var queue = new Queue<(int Pid, int Depth)>();
        queue.Enqueue((pid, 0));
        var seen = new HashSet<int> { pid };
        var examined = 0;

        while (queue.Count > 0 && examined++ < 512)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= 4) continue;
            if (!children.TryGetValue(current, out var kids)) continue;

            foreach (var kid in kids)
            {
                if (!seen.Add(kid)) continue;
                if (visible.Contains(kid)) return true;
                queue.Enqueue((kid, depth + 1));
            }
        }
        return false;
    }

    /// <summary>
    /// PIDs owning at least one visible top-level window with a caption. The caption test keeps
    /// out the invisible-but-WS_VISIBLE odds and ends; anything you can click into and type
    /// has a title.
    /// </summary>
    private static HashSet<int> VisibleWindowPids()
    {
        var pids = new HashSet<int>();
        EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd)) return true;
                if (GetWindowTextLength(hwnd) == 0) return true;
                GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != 0) pids.Add((int)pid);
            }
            catch
            {
                // Window died mid-enumeration; keep going.
            }
            return true;
        }, IntPtr.Zero);
        return pids;
    }

    private readonly record struct ProcEntry(string NameNoExt, int ParentPid);

    /// <summary>
    /// One machine-wide snapshot of pid → (image name, parent pid). Toolhelp32 rather than
    /// <c>Process.GetProcesses()</c> because parent pids are needed and .NET does not expose
    /// them, and because one snapshot beats opening a handle per process on a 500ms poll.
    /// </summary>
    private static Dictionary<int, ProcEntry> SnapshotProcesses()
    {
        var map = new Dictionary<int, ProcEntry>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandle) return map;

        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry)) return map;

            do
            {
                var name = entry.szExeFile ?? string.Empty;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    name = name[..^4];
                map[(int)entry.th32ProcessID] = new ProcEntry(name, (int)entry.th32ParentProcessID);
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return map;
    }

    // ---- interop ----------------------------------------------------------------------

    private const uint Th32csSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }
}
