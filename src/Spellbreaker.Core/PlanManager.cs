namespace Spellbreaker.Core;

/// <summary>
/// The single place the weekly plan's change-control rules live, mirroring
/// <see cref="SessionManager"/> for sessions. The governing principle matches the physical
/// commitment device: <b>you can always add enforcement now, but you can only remove it on a
/// delay</b> — so the plan can't be switched off, narrowed, shifted, or softened on an impulse
/// right before a window opens.
///
/// <para>With per-day windows and two modes, "does this change weaken anything?" is no longer
/// a glance at a boolean, so it is answered exactly: the two plans are compared minute by
/// minute across the whole week (<see cref="PlanMath.IsAtLeastAsStrict"/>). Tightening a
/// window, adding one, or raising Folder to None all land immediately; shortening, deleting,
/// shifting, or softening to Folder all wait out the delay. No judgement calls, no way to
/// smuggle a weakening past the check by pairing it with a tightening elsewhere — a single
/// weakened minute anywhere in the week is enough to stage the whole change.</para>
/// </summary>
public static class PlanManager
{
    public sealed record SetResult(bool Ok, string Message, bool Immediate);

    /// <summary>
    /// Apply a requested plan to <paramref name="st"/> (mutated in place). Immediate when the
    /// request is strictly-more-or-equal enforcement everywhere; otherwise staged behind
    /// <see cref="Constants.PlanChangeDelayHours"/>, and either way it never touches a window
    /// already armed — an armed window lives in the frozen session state, not here.
    /// </summary>
    public static SetResult Request(PlanState st, WeeklyPlan desired, DateTime nowUtc)
    {
        if (desired.Validate() is { } problem)
            return new SetResult(false, "Rejected: " + problem, false);

        if (SameAs(st.Active, desired) && !st.HasPending)
            return new SetResult(true, "No change — that is already the active plan.", true);

        if (PlanMath.IsAtLeastAsStrict(desired, st.Active))
        {
            st.Active = desired.Clone();
            // A staged weakening is dropped, not preserved: it was staged against a plan that
            // no longer exists, and silently applying it later would weaken a plan the user
            // never compared it against.
            var dropped = st.HasPending;
            st.Pending = null;
            st.PendingEffectiveUtc = null;
            return new SetResult(true,
                "Plan updated, effective now (nothing was weakened)." +
                (dropped ? " The previously staged change was discarded." : ""),
                true);
        }

        st.Pending = desired.Clone();
        st.PendingEffectiveUtc = nowUtc.AddHours(Constants.PlanChangeDelayHours);
        var effLocal = st.PendingEffectiveUtc.Value.ToLocalTime();
        return new SetResult(true,
            $"Change staged: it weakens the plan somewhere, so it takes effect " +
            $"{effLocal:yyyy-MM-dd HH:mm} (~{Constants.PlanChangeDelayHours}h). " +
            "Any window already running is unaffected.",
            false);
    }

    /// <summary>
    /// Promote a staged change once its effective time has passed. Returns true if
    /// <paramref name="st"/> was modified (and should be saved). Promotion only swaps which
    /// plan governs <i>future</i> arming; a session already armed has no early exit and is
    /// untouched, so this can never cut a running lock short.
    /// </summary>
    public static bool PromoteIfDue(PlanState st, DateTime nowUtc)
    {
        if (st.Pending is null || st.PendingEffectiveUtc is not { } eff || nowUtc < eff)
            return false;

        st.Active = st.Pending.Clone();
        st.Pending = null;
        st.PendingEffectiveUtc = null;
        return true;
    }

    /// <summary>
    /// Order-insensitive plan equality — the editor rebuilds the entry list from UI rows, so
    /// two identical plans routinely differ in list order and must not read as a change.
    /// </summary>
    public static bool SameAs(WeeklyPlan a, WeeklyPlan b)
    {
        if (a.Enabled != b.Enabled || a.Entries.Count != b.Entries.Count) return false;

        // The folder is part of the identity of a row: without it, repointing a window at a
        // different folder would read as "no change" and never be applied at all.
        static IEnumerable<(DayOfWeek, TimeOnly, TimeOnly, LockMode, string)> Key(WeeklyPlan p) =>
            p.Entries
                .Select(e => (e.Day, e.StartLocal, e.EndLocal, e.Mode,
                    Folder: (e.Folder ?? "").TrimEnd('\\', '/').ToLowerInvariant()))
                .OrderBy(t => t.Day).ThenBy(t => t.StartLocal).ThenBy(t => t.EndLocal)
                .ThenBy(t => t.Mode).ThenBy(t => t.Folder, StringComparer.Ordinal);

        return Key(a).SequenceEqual(Key(b));
    }
}
