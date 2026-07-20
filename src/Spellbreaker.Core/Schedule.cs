using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// A recurring nightly lock window, expressed in <b>local</b> wall-clock time. The window
/// may wrap midnight (e.g. 22:00 → 06:00), which is the whole point: the block should
/// straddle the night. Times are local so "10pm" means 10pm on the wall, through clock
/// changes; the enforcer converts a concrete window's end to an absolute UTC instant when
/// it arms, so an in-progress lock is never affected by a later clock change.
/// </summary>
public sealed class NightlySchedule
{
    public bool Enabled { get; set; }

    /// <summary>Local time the nightly window opens (default 22:00).</summary>
    public TimeOnly StartLocal { get; set; } = new(22, 0);

    /// <summary>Local time the nightly window closes (default 06:00). Wraps midnight when ≤ Start.</summary>
    public TimeOnly EndLocal { get; set; } = new(6, 0);

    public NightlySchedule Clone() =>
        new() { Enabled = Enabled, StartLocal = StartLocal, EndLocal = EndLocal };

    public bool SameAs(NightlySchedule other) =>
        Enabled == other.Enabled && StartLocal == other.StartLocal && EndLocal == other.EndLocal;

    public static NightlySchedule DefaultNightly() =>
        new() { Enabled = true, StartLocal = new(22, 0), EndLocal = new(6, 0) };

    public override string ToString() =>
        Enabled ? $"nightly {StartLocal:HH\\:mm}–{EndLocal:HH\\:mm}" : "disabled";
}

/// <summary>
/// Persisted schedule state (SYSTEM-owned, ACL-locked like the session state). Holds the
/// schedule <see cref="Active"/> right now, plus any <see cref="Pending"/> change that is
/// waiting out the anti-impulse delay. The interactive user cannot edit this file directly
/// (Users have read-only on the data dir); changes go through the service, which enforces
/// the delay — so the schedule can't be switched off on a whim right before the window.
/// </summary>
public sealed class ScheduleState
{
    /// <summary>The schedule currently in force.</summary>
    public NightlySchedule Active { get; set; } = NightlySchedule.DefaultNightly();

    /// <summary>A staged change waiting out the delay; null when there is none.</summary>
    public NightlySchedule? Pending { get; set; }

    /// <summary>Absolute UTC instant <see cref="Pending"/> is allowed to take effect.</summary>
    public DateTime? PendingEffectiveUtc { get; set; }

    [JsonIgnore]
    public bool HasPending => Pending is not null && PendingEffectiveUtc is not null;

    public static ScheduleState Default() => new();
}

/// <summary>
/// Pure wall-clock math for deciding whether "now" is inside a nightly window and, if so,
/// when that concrete window ends. Kept separate and dependency-free so it is trivial to
/// reason about and unit-test — the midnight wrap is the only subtle part.
/// </summary>
public static class ScheduleMath
{
    /// <summary>
    /// If <paramref name="nowLocal"/> falls inside <paramref name="s"/>'s window, sets
    /// <paramref name="windowEndLocal"/> to the concrete local end instant of the window
    /// currently containing it and returns true. A window with equal start/end, or a
    /// disabled schedule, is never "inside".
    /// </summary>
    public static bool TryCurrentWindowEnd(NightlySchedule s, DateTime nowLocal, out DateTime windowEndLocal)
    {
        windowEndLocal = default;
        if (!s.Enabled || s.StartLocal == s.EndLocal) return false;

        var t = TimeOnly.FromDateTime(nowLocal);
        var today = nowLocal.Date;

        if (s.StartLocal < s.EndLocal)
        {
            // Same-day window, e.g. 09:00–11:00.
            if (t < s.StartLocal || t >= s.EndLocal) return false;
            windowEndLocal = today + s.EndLocal.ToTimeSpan();
            return true;
        }

        // Wraps midnight, e.g. 22:00–06:00 == [22:00, 24:00) ∪ [00:00, 06:00).
        if (t >= s.StartLocal)
        {
            // Evening portion — the window ends tomorrow morning.
            windowEndLocal = today.AddDays(1) + s.EndLocal.ToTimeSpan();
            return true;
        }
        if (t < s.EndLocal)
        {
            // Early-morning portion — the window ends later today.
            windowEndLocal = today + s.EndLocal.ToTimeSpan();
            return true;
        }
        return false;
    }
}
