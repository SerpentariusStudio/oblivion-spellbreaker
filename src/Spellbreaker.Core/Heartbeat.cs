using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// Liveness ping written by the in-session guards (the tray's Explorer guard, the VS Code
/// guard extension) and read by the service's watchdogs. The guards have to run in the
/// interactive session — the service, isolated in session 0, cannot see the user's shell
/// or windows at all — so this file is how SYSTEM knows they are still alive and hasn't
/// been quietly disabled or killed.
/// </summary>
public static class Heartbeat
{
    /// <summary>
    /// Case-insensitive on purpose: the VS Code guard is JavaScript and writes camelCase
    /// (<c>lastSeenUtc</c>), while the C# writer below emits PascalCase. Binding must not
    /// depend on which side wrote the file — a mismatch here reads as "guard is dead" and
    /// silently triggers the watchdog's kill.
    /// </summary>
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>Ping. Best-effort: a failure here eventually trips the watchdog, which is
    /// the intended fallback rather than something to escalate.</summary>
    public static void Write(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = JsonSerializer.Serialize(new Payload { LastSeenUtc = DateTime.UtcNow });

            // Atomic, like Store.AtomicWrite — a watchdog reading mid-write would otherwise
            // see a truncated file and treat a live guard as dead. The temp name is
            // per-process: should two writers ever overlap, a shared temp path makes both
            // writes fail, which reads as a dead guard and is precisely the false alarm this
            // file exists to rule out.
            var tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // See summary.
        }
    }

    /// <summary>
    /// True if <paramref name="path"/> holds a ping newer than <paramref name="maxAge"/>.
    /// Missing, unreadable, corrupt, and undated files all count as stale — the watchdog
    /// must fail towards enforcement, never away from it.
    /// </summary>
    public static bool IsFresh(string? path, TimeSpan maxAge)
    {
        try
        {
            if (path is null || !File.Exists(path)) return false;

            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(path), ReadOptions);
            if (payload?.LastSeenUtc is not { } lastSeen) return false;

            // A JS-written "...Z" deserializes as Utc, but a value without an offset comes
            // back Unspecified — normalize so the comparison below can't drift by a timezone.
            if (lastSeen.Kind != DateTimeKind.Utc)
                lastSeen = DateTime.SpecifyKind(lastSeen, DateTimeKind.Utc);

            return DateTime.UtcNow - lastSeen < maxAge;
        }
        catch
        {
            return false;
        }
    }

    private sealed class Payload
    {
        [JsonPropertyName("lastSeenUtc")]
        public DateTime? LastSeenUtc { get; set; }
    }
}
