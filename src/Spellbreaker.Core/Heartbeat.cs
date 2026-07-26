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

    /// <summary>Retries for a read that failed outright, to ride out the writer's replace
    /// window. Cheap: only a genuinely absent heartbeat pays the full cost.</summary>
    private const int ReadRetries = 3;

    private const int ReadRetryDelayMs = 25;

    /// <summary>
    /// True if <paramref name="path"/> holds a ping newer than <paramref name="maxAge"/>.
    /// Missing, unreadable, corrupt, and undated files all count as stale — the watchdog
    /// must fail towards enforcement, never away from it.
    ///
    /// <para>A read that <i>fails</i> is not the same as a ping that is <i>old</i>, and this
    /// distinction is load-bearing. <see cref="Write"/> replaces the file every couple of
    /// seconds, and during that replacement a concurrent open briefly fails — the file is
    /// momentarily absent or locked. Measured at roughly 1% of reads while a guard was
    /// pinging perfectly, which was enough to make the service kill and relaunch a healthy
    /// tray every few seconds. So a failed read is retried rather than believed; only a
    /// timestamp that is genuinely old, or a file that stays unreadable, counts as stale.</para>
    ///
    /// <para>Callers should <b>also</b> require several consecutive stale results before
    /// acting — see the watchdogs. Retrying here narrows the window; debouncing there is what
    /// closes it.</para>
    /// </summary>
    public static bool IsFresh(string? path, TimeSpan maxAge)
    {
        if (path is null) return false;

        for (var attempt = 0; ; attempt++)
        {
            if (TryReadLastSeen(path, out var lastSeen))
                return DateTime.UtcNow - lastSeen < maxAge;

            if (attempt >= ReadRetries) return false;
            Thread.Sleep(ReadRetryDelayMs);
        }
    }

    /// <summary>
    /// One-line snapshot for logging, so a watchdog can record <i>why</i> it concluded a guard
    /// was dead rather than leaving it to be inferred from timestamps afterwards. Distinguishes
    /// the cases that look identical in the boolean: wrong path, absent file, unreadable file,
    /// and a genuinely old ping. Never throws.
    /// </summary>
    public static string Describe(string? path)
    {
        if (path is null) return "path=<null>";
        try
        {
            if (!File.Exists(path)) return $"path='{path}' exists=False";

            var raw = File.ReadAllText(path).Trim();
            return TryReadLastSeen(path, out var lastSeen)
                ? $"path='{path}' age={(DateTime.UtcNow - lastSeen).TotalSeconds:F1}s content={raw}"
                : $"path='{path}' unreadable content={raw}";
        }
        catch (Exception ex)
        {
            return $"path='{path}' error={ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>Reads the ping timestamp. False means "could not tell" — absent, locked,
    /// corrupt or undated — never "the guard is old".</summary>
    private static bool TryReadLastSeen(string path, out DateTime lastSeenUtc)
    {
        lastSeenUtc = default;
        try
        {
            if (!File.Exists(path)) return false;

            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(path), ReadOptions);
            if (payload?.LastSeenUtc is not { } lastSeen) return false;

            // A JS-written "...Z" deserializes as Utc, but a value without an offset comes
            // back Unspecified — normalize so the comparison above can't drift by a timezone.
            lastSeenUtc = lastSeen.Kind == DateTimeKind.Utc
                ? lastSeen
                : DateTime.SpecifyKind(lastSeen, DateTimeKind.Utc);
            return true;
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
