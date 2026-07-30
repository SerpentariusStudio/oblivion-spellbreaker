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

    /// <summary>
    /// Defaults to <see cref="LockMode.Undecided"/> so a freshly added row enforces nothing until
    /// it is deliberately given a mode. The previous default was <see cref="LockMode.None"/>, which
    /// meant clicking "Add window" and walking away scheduled a blackout.
    /// </summary>
    public LockMode Mode { get; set; } = LockMode.Undecided;

    /// <summary>
    /// The folder this window confines you to, for <see cref="LockMode.Folder"/> rows. Required on
    /// those and rejected on the others by <see cref="WeeklyPlan.Validate"/>.
    ///
    /// <para>Each row carries its own, rather than sharing the manual pick in
    /// <see cref="Config.VsCodeAllowedRoots"/>. That pick is cleared at the end of every session by
    /// design, so a scheduled Folder window could essentially never find one waiting for it — the
    /// reason such windows used to arm as None instead.</para>
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>
    /// How long the window runs. Equal start/end is rejected at edit time rather than treated
    /// as 24h, so this is always in (0, 24h].
    /// </summary>
    [JsonIgnore]
    public TimeSpan Duration =>
        EndLocal > StartLocal
            ? EndLocal - StartLocal
            : TimeSpan.FromDays(1) - (StartLocal - EndLocal);

    public PlanEntry Clone() =>
        new() { Day = Day, StartLocal = StartLocal, EndLocal = EndLocal, Mode = Mode, Folder = Folder };

    public override string ToString()
    {
        var text = $"{ShortDay(Day)} {StartLocal:HH\\:mm}-{EndLocal:HH\\:mm} {Mode.ToWord()}";
        return Mode == LockMode.Folder && !string.IsNullOrWhiteSpace(Folder)
            ? text + $" ({Path.GetFileName(Folder.TrimEnd('\\', '/'))})"
            : text;
    }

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
    ///
    /// <para>A <see cref="LockMode.Folder"/> row <b>must</b> name a usable folder. Rejecting that
    /// here, at edit time, is what replaced arming it as None at run time: the mistake now fails
    /// loudly in the editor instead of quietly becoming a blackout hours later.</para>
    /// </summary>
    public string? Validate()
    {
        if (Entries.Count > MaxEntries)
            return $"Too many windows ({Entries.Count}); the limit is {MaxEntries}.";

        foreach (var e in Entries)
        {
            var where = $"{PlanEntry.ShortDay(e.Day)} {e.StartLocal:HH\\:mm}";
            if (e.StartLocal == e.EndLocal)
                return $"{PlanEntry.ShortDay(e.Day)}: start and end must differ ({e.StartLocal:HH\\:mm}).";
            if (!Enum.IsDefined(e.Day))
                return $"Invalid day of week: {(int)e.Day}.";
            if (!Enum.IsDefined(e.Mode))
                return $"Invalid mode on {where}.";

            if (e.Mode == LockMode.Folder)
            {
                if (RootsManager.ValidateFolder(e.Folder, out _) is { } problem)
                    return $"{where} (folder mode): {problem}";
            }
            else if (!string.IsNullOrWhiteSpace(e.Folder))
            {
                return $"{where} is {e.Mode.ToWord()} mode, which allows no folder — clear it.";
            }
        }
        return null;
    }

    /// <summary>
    /// Repair shapes that are legal JSON but not legal plans, in place. Today that is one case: a
    /// <see cref="LockMode.Folder"/> row with no folder, which is what every such row looks like in
    /// a plan written before rows had folders. Those become
    /// <see cref="LockMode.Undecided"/> — inert, and visible in the editor as needing a decision.
    ///
    /// <para>Called on load rather than on save, so an existing plan.json is fixed on the way in
    /// instead of being rejected wholesale (which would silently fall back to the default plan and
    /// discard the user's real schedule). Returns the entries it changed, for logging.</para>
    /// </summary>
    public List<PlanEntry> Normalize()
    {
        var changed = new List<PlanEntry>();
        foreach (var e in Entries)
        {
            if (e.Mode != LockMode.Folder || !string.IsNullOrWhiteSpace(e.Folder)) continue;
            e.Mode = LockMode.Undecided;
            changed.Add(e);
        }
        return changed;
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
    public static bool TryCurrentWindow(
        WeeklyPlan plan, DateTime nowLocal, out LockMode mode, out DateTime endLocal, out List<string> folders)
    {
        mode = LockMode.Folder;
        endLocal = default;
        folders = new List<string>();
        if (!plan.Enabled) return false;

        var found = false;
        var covering = new List<PlanEntry>();

        foreach (var (start, end, entry) in Occurrences(plan, nowLocal))
        {
            if (nowLocal < start || nowLocal >= end) continue;
            if (!entry.Mode.Locks()) continue; // Undecided rows are inert — see LockMode.Undecided

            mode = found ? LockModes.Strictest(mode, entry.Mode) : entry.Mode;
            if (!found || end > endLocal) endLocal = end;
            found = true;
            covering.Add(entry);
        }
        if (!found) return false;

        // Folders only mean anything if Folder is the mode that won: None allows none at all, and
        // leaving them populated would let a later read mistake the blackout for a Folder lock.
        if (mode == LockMode.Folder)
            folders = FoldersOf(covering);

        return true;
    }

    /// <summary>
    /// The union of the Folder-mode folders among <paramref name="entries"/>, de-duplicated. A
    /// union rather than an intersection because the guards already take a list of roots
    /// (<see cref="PathRules.IsUnder"/> tests against a collection), so two overlapping Folder
    /// windows naturally allow both of their folders for as long as they overlap.
    /// </summary>
    private static List<string> FoldersOf(IEnumerable<PlanEntry> entries) =>
        entries
            .Where(e => e.Mode == LockMode.Folder && !string.IsNullOrWhiteSpace(e.Folder))
            .Select(e => e.Folder!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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
            if (!entry.Mode.Locks()) continue; // nothing to warn about; nothing will arm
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
    /// The folders allowed at every minute of the week, parallel to
    /// <see cref="CoverageByMinute"/>. Only populated where the winning rank is Folder — at an
    /// unlocked or None minute there is no such thing as an allowed folder.
    /// </summary>
    public static List<string>?[] FoldersByMinute(WeeklyPlan plan)
    {
        var coverage = CoverageByMinute(plan);
        var folders = new List<string>?[MinutesPerWeek];
        if (!plan.Enabled) return folders;

        foreach (var entry in plan.Entries)
        {
            if (entry.Mode != LockMode.Folder || string.IsNullOrWhiteSpace(entry.Folder)) continue;
            if (entry.StartLocal == entry.EndLocal) continue;

            var startMinute = WeekIndex(entry.Day) * MinutesPerDay
                              + entry.StartLocal.Hour * 60 + entry.StartLocal.Minute;
            var length = (int)entry.Duration.TotalMinutes;

            for (var i = 0; i < length; i++)
            {
                var slot = (startMinute + i) % MinutesPerWeek;
                // A stricter window overlaps here and wins the minute outright, so this row's
                // folder is not allowed during it.
                if (coverage[slot] != (int)LockMode.Folder) continue;

                (folders[slot] ??= new List<string>()).Add(entry.Folder!);
            }
        }
        return folders;
    }

    /// <summary>
    /// True if <paramref name="candidate"/> is at least as strict as <paramref name="current"/>
    /// at <b>every</b> minute of the week — i.e. the change only ever adds enforcement. This is
    /// the exact test the plan's change control uses to decide immediate vs. delayed.
    ///
    /// <para>Rank alone is not enough once rows carry folders: swapping a Folder window's folder
    /// leaves every rank identical while changing what you are allowed to open, so a
    /// same-rank minute is additionally required to <b>narrow</b> — every folder the candidate
    /// allows must sit inside one the current plan already allowed. Pointing a window at a
    /// subfolder is therefore immediate; pointing it at a sibling, a parent, or anything unrelated
    /// waits out the delay, which is what stops a Folder night being defanged just before it
    /// opens.</para>
    /// </summary>
    public static bool IsAtLeastAsStrict(WeeklyPlan candidate, WeeklyPlan current)
    {
        var a = CoverageByMinute(candidate);
        var b = CoverageByMinute(current);

        List<string>?[]? aFolders = null, bFolders = null;

        for (var i = 0; i < MinutesPerWeek; i++)
        {
            if (a[i] < b[i]) return false;
            if (a[i] != b[i] || a[i] != (int)LockMode.Folder) continue;

            // Built lazily: most plans have no same-rank Folder minute to compare at all.
            aFolders ??= FoldersByMinute(candidate);
            bFolders ??= FoldersByMinute(current);

            var allowedNow = bFolders[i];
            var allowedThen = aFolders[i];
            if (allowedThen is null || allowedThen.Count == 0) continue; // allows nothing: stricter
            if (allowedNow is null || allowedNow.Count == 0) return false; // was nothing, now something

            if (allowedThen.Any(f => !PathRules.IsUnder(f, allowedNow))) return false;
        }
        return true;
    }

    /// <summary>Monday-first index, matching <see cref="CoverageByMinute"/>'s layout.</summary>
    private static int WeekIndex(DayOfWeek day) => ((int)day + 6) % 7;
}
