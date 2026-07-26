using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// Authoritative state of the lock. Persisted to <see cref="Constants.StateFile"/> so
/// it survives reboot/logout: <see cref="EndUtc"/> is an absolute wall-clock time, so a
/// reboot mid-session simply resumes with the same deadline.
/// </summary>
public sealed class SessionState
{
    public bool Active { get; set; }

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

    [JsonIgnore]
    public TimeSpan Remaining =>
        EndUtc is { } end ? end - DateTime.UtcNow : TimeSpan.Zero;

    /// <summary>True once the deadline has passed (or there is no active session).</summary>
    [JsonIgnore]
    public bool Expired => !Active || EndUtc is null || DateTime.UtcNow >= EndUtc.Value;

    public static SessionState Idle() => new() { Active = false };
}
