using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// Authoritative state of the lock. Persisted to <see cref="Constants.StateFile"/> so
/// it survives reboot/logout: <see cref="EndUtc"/> is an absolute wall-clock time, so a
/// reboot mid-session simply resumes with the same deadline.
///
/// <para>Everything the guards act on is <i>frozen</i> here at arm time. A running lock is
/// therefore fully described by this file alone — editing config.json or the weekly plan
/// mid-session changes nothing until the next arm.</para>
/// </summary>
public sealed class SessionState
{
    public bool Active { get; set; }

    /// <summary>
    /// How restrictive this lock is. Only ever moves toward <see cref="LockMode.None"/> —
    /// see <see cref="Tighten"/>; nothing in the system loosens a live session.
    /// </summary>
    public LockMode Mode { get; set; } = LockMode.Folder;

    /// <summary>Absolute UTC instant the session ends. Null when idle.</summary>
    public DateTime? EndUtc { get; set; }

    public DateTime? StartedUtc { get; set; }

    public int DurationMinutes { get; set; }

    /// <summary>
    /// Denylist snapshot taken at session start. This — not the live config — is what
    /// the enforcer uses, so editing config.json mid-session changes nothing.
    /// </summary>
    public List<string> FrozenDenylist { get; set; } = new();

    /// <summary>Snapshot of <see cref="Config.VsCodeAllowedRoots"/> at session start.</summary>
    public List<string> FrozenVsCodeAllowedRoots { get; set; } = new();

    /// <summary>Snapshot of <see cref="Config.ExplorerAllowedRoots"/> at session start.</summary>
    public List<string> FrozenExplorerAllowedRoots { get; set; } = new();

    /// <summary>
    /// Snapshot of <see cref="Config.TerminalGuiDenylist"/>. Only consulted in
    /// <see cref="LockMode.None"/>.
    /// </summary>
    public List<string> FrozenTerminalGuiDenylist { get; set; } = new();

    /// <summary>
    /// Snapshot of <see cref="Config.TerminalShellDenylist"/>. Only consulted in
    /// <see cref="LockMode.None"/>, and only for processes the tray reports as owning a
    /// visible window (see <c>TerminalGuard</c>).
    /// </summary>
    public List<string> FrozenTerminalShellDenylist { get; set; } = new();

    /// <summary>
    /// Snapshot of <see cref="Config.NoneModeDenylist"/> — names killed outright in
    /// <see cref="LockMode.None"/> on top of the ordinary denylist (VS Code, by default).
    /// </summary>
    public List<string> FrozenNoneModeDenylist { get; set; } = new();

    /// <summary>
    /// Blocked executables named by <b>full path</b>, resolved at arm time from the allowed
    /// folder's rules (see <see cref="FolderBlocks"/>). Matched with
    /// <see cref="PathRules.IsUnder"/>, so an entry naming a directory blocks everything beneath it.
    /// Empty in <see cref="LockMode.None"/> — there is no allowed folder, and nothing runs anyway.
    /// </summary>
    public List<string> FrozenBlockedExePaths { get; set; } = new();

    /// <summary>
    /// Blocked executables named by <b>image name</b> (normalized, no extension), for entries
    /// written without a path. Matched exactly like <see cref="FrozenDenylist"/>.
    /// </summary>
    public List<string> FrozenBlockedExeNames { get; set; } = new();

    [JsonIgnore]
    public TimeSpan Remaining =>
        EndUtc is { } end ? end - DateTime.UtcNow : TimeSpan.Zero;

    /// <summary>True once the deadline has passed (or there is no active session).</summary>
    [JsonIgnore]
    public bool Expired => !Active || EndUtc is null || DateTime.UtcNow >= EndUtc.Value;

    [JsonIgnore]
    public bool Running => Active && !Expired;

    /// <summary>
    /// Move to <paramref name="mode"/> if it is stricter, returning true when something
    /// changed. The one-way ratchet: a lock can be tightened by an opening plan window or a
    /// manual blackout, but nothing — not a plan edit, not a reboot — loosens it before it
    /// expires.
    /// </summary>
    public bool Tighten(LockMode mode)
    {
        if (mode <= Mode) return false;
        Mode = mode;
        if (mode == LockMode.None)
        {
            // None means "no folder is allowed", so the frozen roots go with it. Leaving them
            // populated would let a later read mistake this for a Folder lock.
            FrozenVsCodeAllowedRoots.Clear();
            FrozenExplorerAllowedRoots.Clear();

            // The per-folder blocks go too: they belong to a folder that is no longer allowed, and
            // None already forbids strictly more than any of them did.
            FrozenBlockedExePaths.Clear();
            FrozenBlockedExeNames.Clear();
        }
        return true;
    }

    /// <summary>Push the deadline out if <paramref name="endUtc"/> is later. Never pulls it in.</summary>
    public bool Extend(DateTime endUtc)
    {
        if (EndUtc is { } current && current >= endUtc) return false;
        EndUtc = endUtc;
        return true;
    }

    public static SessionState Idle() => new() { Active = false };
}
