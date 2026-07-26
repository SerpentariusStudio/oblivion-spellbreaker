using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Spellbreaker.Service;

/// <summary>
/// The service's only bridge to the logged-in user. Running as LocalSystem in session 0 it
/// can enumerate and kill processes machine-wide, but it cannot see the user's desktop,
/// shell or windows — so anything that must touch those runs in the user's session and the
/// service reaches it through here: resolving who is logged in, and starting a process in
/// their session when a guard has to be brought back up.
///
/// <para>Single-user assumption throughout: "the user" is whoever owns the active console
/// session, which is how a service conventionally identifies the interactive user on a
/// personal machine. With nobody logged in, every method here returns null/false and callers
/// are expected to simply do nothing — there is no desktop to guard.</para>
/// </summary>
internal static class InteractiveSession
{
    /// <summary>Active console session id, or null when nobody is logged into the console.</summary>
    public static uint? ConsoleSessionId()
    {
        var id = WTSGetActiveConsoleSessionId();
        return id == 0xFFFFFFFF ? null : id;
    }

    /// <summary>Username of the interactive user, or null if there isn't one.</summary>
    public static string? UserName()
    {
        if (ConsoleSessionId() is not { } sessionId) return null;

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

    /// <summary>
    /// Start <paramref name="exePath"/> in the interactive user's session, as that user.
    /// A service cannot do this with <see cref="Process.Start(string)"/> — that would land
    /// in session 0 with no visible desktop — so it runs the standard
    /// duplicate-the-user-token dance instead.
    /// </summary>
    public static bool TryLaunch(string exePath)
    {
        if (ConsoleSessionId() is not { } sessionId) return false;

        var userToken = IntPtr.Zero;
        var primaryToken = IntPtr.Zero;
        var environment = IntPtr.Zero;

        try
        {
            if (!WTSQueryUserToken(sessionId, out userToken)) return false;

            if (!DuplicateTokenEx(userToken, MaximumAllowed, IntPtr.Zero,
                    SecurityImpersonation, TokenPrimary, out primaryToken))
                return false;

            // Without the user's environment block the child inherits SYSTEM's, so things
            // like %LOCALAPPDATA% — where the tray writes its heartbeat — would resolve to
            // the wrong profile and the watchdog would never see the ping it just restored.
            if (!CreateEnvironmentBlock(out environment, primaryToken, false))
                environment = IntPtr.Zero;

            var startupInfo = new StartupInfo
            {
                cb = Marshal.SizeOf<StartupInfo>(),
                lpDesktop = @"winsta0\default", // the interactive desktop; blank gets no UI
            };

            var created = CreateProcessAsUser(
                primaryToken,
                exePath,
                null,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                CreateUnicodeEnvironment,
                environment,
                Path.GetDirectoryName(exePath),
                ref startupInfo,
                out var processInfo);

            if (!created) return false;

            CloseHandle(processInfo.hProcess);
            CloseHandle(processInfo.hThread);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (userToken != IntPtr.Zero) CloseHandle(userToken);
        }
    }

    // ---- interop ----------------------------------------------------------------------

    private const int WtsUserNameClass = 5; // WTS_INFO_CLASS.WTSUserName
    private const uint MaximumAllowed = 0x02000000;
    private const int SecurityImpersonation = 2; // SECURITY_IMPERSONATION_LEVEL
    private const int TokenPrimary = 1;          // TOKEN_TYPE
    private const uint CreateUnicodeEnvironment = 0x00000400;

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// <c>CharSet.Unicode</c> is load-bearing, not decoration. Without it the marshaller
    /// defaults to ANSI and binds <c>WTSQuerySessionInformationA</c>, which writes single-byte
    /// text — and <see cref="UserName"/> reads the buffer back with
    /// <see cref="Marshal.PtrToStringUni"/>. "Admin" then came back as "摁業n" (the bytes
    /// <c>41 64</c>, <c>6D 69</c>, <c>6E 00</c> reinterpreted as UTF-16), so every path built
    /// from the username pointed at a directory that does not exist. Both guards read their
    /// heartbeat as permanently missing and killed a healthy tray and VS Code on every session.
    /// </summary>
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, uint sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(
        IntPtr hToken, string? lpApplicationName, string? lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }
}
