namespace Spellbreaker.Core;

/// <summary>
/// The single place the schedule's change-control rules live, mirroring
/// <see cref="SessionManager"/> for sessions. The governing principle matches the physical
/// commitment device: <b>you can always add enforcement now, but you can only remove it on
/// a delay</b> — so a schedule can't be switched off, narrowed, or shifted on an impulse
/// right before the window opens.
/// </summary>
public static class ScheduleManager
{
    public sealed record SetResult(bool Ok, string Message, bool Immediate);

    /// <summary>
    /// Apply a requested schedule to <paramref name="st"/> (mutated in place). Enabling a
    /// disabled schedule takes effect immediately (strictly more enforcement); any other
    /// change that could reduce enforcement — disabling, or changing the times while
    /// enabled — is staged with the anti-impulse delay and does not affect a window that is
    /// already (or about to be) armed for tonight.
    /// </summary>
    public static SetResult Request(ScheduleState st, NightlySchedule desired, DateTime nowUtc)
    {
        if (desired.Enabled && desired.StartLocal == desired.EndLocal)
            return new SetResult(false, "Rejected: start and end times must differ.", false);

        if (st.Active.SameAs(desired) && !st.HasPending)
            return new SetResult(true, $"No change — schedule is already {desired}.", true);

        // Turning the schedule ON from OFF only adds enforcement, so it is safe to apply now.
        var isPureEnable = !st.Active.Enabled && desired.Enabled;
        if (isPureEnable)
        {
            st.Active = desired.Clone();
            st.Pending = null;
            st.PendingEffectiveUtc = null;
            return new SetResult(true, $"Schedule enabled ({desired.StartLocal:HH\\:mm}–{desired.EndLocal:HH\\:mm}), effective now.", true);
        }

        // Everything else could weaken enforcement — stage it behind the delay.
        st.Pending = desired.Clone();
        st.PendingEffectiveUtc = nowUtc.AddHours(Constants.ScheduleChangeDelayHours);
        var effLocal = st.PendingEffectiveUtc.Value.ToLocalTime();
        return new SetResult(true,
            $"Change staged: '{desired}' takes effect {effLocal:yyyy-MM-dd HH:mm} " +
            $"(~{Constants.ScheduleChangeDelayHours}h). Any window already running is unaffected.",
            false);
    }

    /// <summary>
    /// Promote a staged change once its effective time has passed. Returns true if
    /// <paramref name="st"/> was modified (and should be saved). Promotion only swaps which
    /// schedule governs <i>future</i> arming; a session already armed for tonight has no
    /// early exit and is untouched, so this can never cut a running lock short.
    /// </summary>
    public static bool PromoteIfDue(ScheduleState st, DateTime nowUtc)
    {
        if (st.Pending is null || st.PendingEffectiveUtc is not { } eff || nowUtc < eff)
            return false;

        st.Active = st.Pending.Clone();
        st.Pending = null;
        st.PendingEffectiveUtc = null;
        return true;
    }
}
