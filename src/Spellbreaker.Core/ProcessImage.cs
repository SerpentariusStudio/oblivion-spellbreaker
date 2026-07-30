using System.Runtime.InteropServices;
using System.Text;

namespace Spellbreaker.Core;

/// <summary>
/// Resolves a running process's executable path, for the per-folder exe blocks — the one rule in
/// the system that matches on <i>where</i> a binary lives rather than what it is called, since
/// <c>songbird.exe</c> is fine in one project's folder and forbidden in another's.
///
/// <para><c>Process.MainModule.FileName</c> is not usable here: it enumerates the target's modules,
/// which fails outright across a 32/64-bit boundary and throws for anything the caller cannot open
/// for <c>VM_READ</c>. <c>QueryFullProcessImageName</c> needs only
/// <c>PROCESS_QUERY_LIMITED_INFORMATION</c>, which a LocalSystem service holds against essentially
/// every process including elevated ones, and it answers cross-bitness.</para>
/// </summary>
public static class ProcessImage
{
    /// <summary>
    /// The full path of <paramref name="pid"/>'s executable, or false when it cannot be read — a
    /// protected process, or one that exited between enumeration and this call. A failure is
    /// <b>never</b> treated as a match by callers: refusing to kill something we could not identify
    /// is the safe direction for a tool that kills processes.
    /// </summary>
    public static bool TryGetPath(int pid, out string path)
    {
        path = "";
        if (pid <= 4) return false; // Idle/System have no image path to read

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            if (!QueryFullProcessImageName(handle, 0, buffer, ref size)) return false;

            path = buffer.ToString(0, size);
            return path.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // ---- interop ----------------------------------------------------------------------

    private const int ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode,
        EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(
        IntPtr process, int flags, StringBuilder buffer, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
