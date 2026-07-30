using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// One recurring lock window in the weekly plan, expressed in <b>local</b> wall-clock time.
/// A window may wrap midnight (17:00 → 05:00 is the default night), which is the whole point:
/// the block should straddle the night. It belongs to the day it <i>starts</i> on — a Monday
/// 17:00–05:00 entry runs into Tuesday morning and is still "Monday's".
///
/// <para>Times are local so "5pm" means 5pm on the wall through clock changes; the enforcer
/// converts a concrete occurrence's end to an absolute UTC instant when it arms, so a lock
/// already running is never affected by a later clock change.</para>
/// </summary>
public sealed class PlanEntry
{
    public DayOfWeek Day { get; set; }

    public TimeOnly StartLocal { get; set; }

    /// <summary>Local end time. Wraps into the next day when ≤ <see cref="StartLocal"/>.</summary>
    public TimeOnly EndLocal { get; set; }

    public LockMode Mode { get; set; } = LockMode.None;

    /// <summary>
    /// How long the window runs. Equal start/end is rejected at edit time rather than treated
    /// as 24h, so this is always in (0, 24h].
    /// </summary>
    [JsonIgnore]
    public TimeSpan Duration =>
        EndLocal > StartLocal
            ? EndLocal - StartLocal
            : TimeSpan.FromDays(1) - (StartLocal - EndLocal);

    public PlanEntry Clone() => new() { Day = Day, StartLocal = StartLocal, EndLocal = EndLocal, Mode = Mode };

    public override string ToString() =>
        $"{ShortDay(Day)} {StartLocal:HH\\:mm}-{EndLocal:HH\\:mm} {Mode.ToWord()}";

    public static string ShortDay(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "mon",
        DayOfWeek.Tuesday => "tue",
        DayOfWeek.Wednesday => "wed",
        DayOfWeek.Thursday => "thu",
        DayOfWeek.Friday => "fri",
        DayOfWeek.Saturday => "sat",
        _ => "sun",
    };

    public static bool TryParseDay(string? text, out DayOfWeek day)
    {
        day = DayOfWeek.Monday;
        if (string.IsNullOrWhiteSpace(text)) return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "mon" or "monday": day = DayOfWeek.Monday; return true;
            case "tue" or "tues" or "tuesday": day = DayOfWeek.Tuesday; return true;
            case "wed" or "weds" or "wednesday": day = DayOfWeek.Wednesday; return true;
            case "thu" or "thur" or "thurs" or "thursday": day = DayOfWeek.Thursday; return true;
            case "fri" or "friday": day = DayOfWeek.Friday; return true;
            case "sat" or "saturday": day = DayOfWeek.Saturday; return true;
            case "sun" or "sunday": day = DayOfWeek.Sunday; return true;
            default: return false;
        }
    }

    /// <summary>Monday-first order, for display. <see cref="DayOfWeek"/> itself starts at Sunday.</summary>
    public static readonly DayOfWeek[] WeekOrder =
    {
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    };
}

/// <summary>
/// The whole week's worth of scheduled locks: a flat list of <see cref="PlanEntry"/>, any
/// number per day. Overlaps are legal and resolve to the strictest mode (see
/// <see cref="PlanMath"/>), so there is no need to hand-partition the day.
/// </summary>
public sealed class WeeklyPlan
{
    /// <summary>Master switch. Disabled means nothing is ever armed from the plan.</summary>
    public bool Enabled { get; set; } = true;

    public List<PlanEntry> Entries { get; set; } = new();

    /// <summary>Cap on entries, purely to keep the editor and the log bounded.</summary>
    public const int MaxEntries = 7 * 8;

    public WeeklyPlan Clone() => new()
    {
        Enabled = Enabled,
        Entries = Entries.Select(e => e.Clone()).ToList(),
    };

    public IEnumerable<PlanEntry> ForDay(DayOfWeek day) =>
        Entries.Where(e => e.Day == day).OrderBy(e => e.StartLocal);

    /// <summary>
    /// The default plan: every night 17:00–05:00 in <see cref="LockMode.None"/>. Daytime is
    /// left unlocked — that is what manual Folder sessions are for.
    /// </summary>
    public static WeeklyPlan DefaultPlan() => new()
    {
        Enabled = true,
        Entries = PlanEntry.WeekOrder
            .Select(d => new PlanEntry
            {
                Day = d,
                StartLocal = new TimeOnly(17, 0),
                EndLocal = new TimeOnly(5, 0),
                Mode = LockMode.None,
            })
            .ToList(),
    };

    /// <summary>
    /// Rejects a plan that cannot be enforced coherently. Deliberately permissive about
    /// overlaps — "strictest wins" handles those — and strict about zero-length windows,
    /// which would otherwise silently mean either "never" or "always".
    /// </summary>
    public string? Validate()
    {
        if (Entries.Count > MaxEntries)
            return $"Too many windows ({Entries.Count}); the limit is {MaxEntries}.";

        foreach (var e in Entries)
        {
            if (e.StartLocal == e.EndLocal)
                return $"{PlanEntry.ShortDay(e.Day)}: start and end must differ ({e.StartLocal:HH\\:mm}).";
            if (!Enum.IsDefined(e.Day))
                return $"Invalid day of week: {(int)e.Day}.";
            if (!Enum.IsDefined(e.Mode))
                return $"Invalid mode on {PlanEntry.ShortDay(e.Day)} {e.StartLocal:HH\\:mm}.";
        }
        return null;
    }

    public override string ToString()
    {
        if (!Enabled) return "plan disabled";
        if (Entries.Count == 0) return "plan empty (nothing scheduled)";
        return string.Join("; ", PlanEntry.WeekOrder
            .Select(d => (Day: d, Windows: ForDay(d).ToList()))
            .Where(x => x.Windows.Count > 0)
            .Select(x => $"{PlanEntry.ShortDay(x.Day)} " + string.Join(",", x.Windows.Select(w =>
                $"{w.StartLocal:HH\\:mm}-{w.EndLocal:HH\\:mm} {w.Mode.ToWord()}"))));
    }
}

/// <summary>
/// Persisted plan state (SYSTEM-owned, ACL-locked like the session state). Holds the plan
/// <see cref="Active"/> right now, plus any <see cref="Pending"/> change waiting out the
/// anti-impulse delay. The interactive user cannot edit this file directly (Users have
/// read-only on the data dir); changes go through the service, which enforces the delay — so
/// the plan can't be weakened on a whim right before a window opens.
/// </summary>
public sealed class PlanState
{
    public WeeklyPlan Active { get; set; } = WeeklyPlan.DefaultPlan();

    /// <summary>A staged change waiting out the delay; null when there is none.</summary>
    public WeeklyPlan? Pending { get; set; }

    /// <summary>Absolute UTC instant <see cref="Pending"/> is allowed to take effect.</summary>
    public DateTime? PendingEffectiveUtc { get; set; }

    [JsonIgnore]
    public bool HasPending => Pending is not null && PendingEffectiveUtc is not null;

    public static PlanState Default() => new();
}

/// <summary>
/// Pure wall-clock math over a <see cref="WeeklyPlan"/>. Kept separate and dependency-free so
/// it is trivial to reason about: the midnight wrap and the week wrap are the only subtle
/// parts, and both are handled here rather than at every call site.
/// </summary>
public static class PlanMath
{
    private const int MinutesPerDay = 24 * 60;

    /// <summary>Minutes in a week — the resolution of the strictness comparison below.</summary>
    public const int MinutesPerWeek = 7 * MinutesPerDay;

    /// <summary>
    /// What the plan asks for at <paramref name="nowLocal"/>. When any window covers that
    /// instant, <paramref name="mode"/> is the <b>strictest</b> mode among them and
    /// <paramref name="endLocal"/> is the <b>latest</b> end among them.
    ///
    /// <para>Taking the latest end across <i>all</i> covering windows (not just the strictest
    /// one) is what makes "a lock only tightens" true: once a strict window has engaged, an
    /// overlapping looser window can only push the deadline out, never hand back the looser
    /// mode partway through. A planned loosening therefore doesn't happen mid-lock — that is
    /// the chosen semantics, not an oversight.</para>
    /// </summary>
    public static bool TryCurrentWindow(WeeklyPlan plan, DateTime nowLocal, out LockMode mode, out DateTime endLocal)
    {
        mode = LockMode.Folder;
        endLocal = default;
        if (!plan.Enabled) return false;

        var found = false;
        foreach (var (start, end, entry) in Occurrences(plan, nowLocal))
        {
            if (nowLocal < start || nowLocal >= end) continue;

            mode = found ? LockModes.Strictest(mode, entry.Mode) : entry.Mode;
            if (!found || end > endLocal) endLocal = end;
            found = true;
        }
        return found;
    }

    /// <summary>
    /// The next window to <i>open</i> at or after <paramref name="nowLocal"/>, for the tray's
    /// advance warning. Ignores windows already running — you don't need warning about a lock
    /// you are already inside.
    /// </summary>
    public static bool TryNextWindowStart(WeeklyPlan plan, DateTime nowLocal, out DateTime startLocal, out LockMode mode)
    {
        startLocal = default;
        mode = LockMode.Folder;
        if (!plan.Enabled) return false;

        var found = false;
        // Two weeks of candidates: one to cover "later this week", one so a Monday-only plan
        // still finds next Monday when asked on a Sunday.
        foreach (var (start, _, entry) in Occurrences(plan, nowLocal, daysBack: 1, daysForward: 14))
        {
            if (start < nowLocal) continue;
            if (found && start > startLocal) continue;

            // Same instant, two windows: warn about the stricter one.
            if (found && start == startLocal) { mode = LockModes.Strictest(mode, entry.Mode); continue; }

            startLocal = start;
            mode = entry.Mode;
            found = true;
        }
        return found;
    }

    /// <summary>
    /// Concrete (start, end) instants for every entry, over a window of dates around
    /// <paramref name="nowLocal"/>. <paramref name="daysBack"/> defaults to 1 because an entry
    /// that started <i>yesterday</i> can still be running now — that is what a midnight wrap
    /// means.
    /// </summary>
    private static IEnumerable<(DateTime Start, DateTime End, PlanEntry Entry)> Occurrences(
        WeeklyPlan plan, DateTime nowLocal, int daysBack = 1, int daysForward = 1)
    {
        for (var offset = -daysBack; offset <= daysForward; offset++)
        {
            var date = nowLocal.Date.AddDays(offset);
            foreach (var entry in plan.Entries)
            {
                if (date.DayOfWeek != entry.Day) continue;
                var start = date + entry.StartLocal.ToTimeSpan();
                yield return (start, start + entry.Duration, entry);
            }
        }
    }

    /// <summary>
    /// Strictness of the plan at every minute of the week, as ranks (0 = unlocked,
    /// 1 = Folder, 2 = None). Index 0 is Monday 00:00. A window that wraps past Sunday
    /// midnight wraps around to Monday, since the plan repeats weekly.
    /// </summary>
    public static int[] CoverageByMinute(WeeklyPlan plan)
    {
        var coverage = new int[MinutesPerWeek];
        if (!plan.Enabled) return coverage;

        foreach (var entry in plan.Entries)
        {
            if (entry.StartLocal == entry.EndLocal) continue; // invalid; Validate() rejects it

            var startMinute = WeekIndex(entry.Day) * MinutesPerDay
                              + entry.StartLocal.Hour * 60 + entry.StartLocal.Minute;
            var length = (int)entry.Duration.TotalMinutes;
            var rank = (int)entry.Mode;

            for (var i = 0; i < length; i++)
            {
                var slot = (startMinute + i) % MinutesPerWeek;
                if (coverage[slot] < rank) coverage[slot] = rank;
            }
        }
        return coverage;
    }

    /// <summary>
    /// True if <paramref name="candidate"/> is at least as strict as <paramref name="current"/>
    /// at <b>every</b> minute of the week — i.e. the change only ever adds enforcement. This is
    /// the exact test the plan's change control uses to decide immediate vs. delayed.
    /// </summary>
    public static bool IsAtLeastAsStrict(WeeklyPlan candidate, WeeklyPlan current)
    {
        var a = CoverageByMinute(candidate);
        var b = CoverageByMinute(current);
        for (var i = 0; i < MinutesPerWeek; i++)
            if (a[i] < b[i]) return false;
        return true;
    }

    /// <summary>Monday-first index, matching <see cref="CoverageByMinute"/>'s layout.</summary>
    private static int WeekIndex(DayOfWeek day) => ((int)day + 6) % 7;
}
