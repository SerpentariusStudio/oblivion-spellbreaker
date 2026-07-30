namespace Spellbreaker.Core;

/// <summary>
/// Change control for the per-folder exe blocks, mirroring <see cref="PlanManager"/> for the weekly
/// plan. The governing principle is the same one the whole tool is built on: <b>you can always add
/// enforcement now, but you can only remove it on a delay</b>.
///
/// <para>Blocks need their own rules because they are invisible to the plan's minute-by-minute
/// strictness check: deleting <c>songbird.exe</c> from a folder's list changes no window, no mode
/// and no folder, so <see cref="PlanMath.IsAtLeastAsStrict"/> would wave it through. Without this,
/// the blocks would be the one part of the system you could switch off on an impulse.</para>
/// </summary>
public static class BlockManager
{
    public sealed record SetResult(bool Ok, string Message, bool Immediate);

    /// <summary>
    /// Apply a requested block set to <paramref name="st"/> (mutated in place). Immediate when it
    /// blocks at least everything the active set blocks; otherwise staged behind
    /// <see cref="Constants.BlockChangeDelayHours"/>. Never affects a session already armed — its
    /// blocks are frozen in the session state, like everything else the guards act on.
    /// </summary>
    public static SetResult Request(BlockState st, FolderBlocks desired, DateTime nowUtc)
    {
        if (desired.Validate() is { } problem)
            return new SetResult(false, "Rejected: " + problem, false);

        if (SameAs(st.Active, desired) && !st.HasPending)
            return new SetResult(true, "No change — those are already the active blocks.", true);

        if (IsAtLeastAsStrict(desired, st.Active))
        {
            st.Active = desired.Clone();
            // A staged relaxation is dropped rather than kept: it was staged against a set that no
            // longer exists, and applying it later would unblock something the user never compared
            // it against.
            var dropped = st.HasPending;
            st.Pending = null;
            st.PendingEffectiveUtc = null;
            return new SetResult(true,
                "Blocks updated, effective now (nothing was unblocked)." +
                (dropped ? " The previously staged change was discarded." : ""),
                true);
        }

        st.Pending = desired.Clone();
        st.PendingEffectiveUtc = nowUtc.AddHours(Constants.BlockChangeDelayHours);
        var effLocal = st.PendingEffectiveUtc.Value.ToLocalTime();
        return new SetResult(true,
            $"Change staged: it unblocks something, so it takes effect " +
            $"{effLocal:yyyy-MM-dd HH:mm} (~{Constants.BlockChangeDelayHours}h). " +
            "Any session already running keeps the blocks it started with.",
            false);
    }

    /// <summary>
    /// Promote a staged change once its effective time has passed. Returns true if
    /// <paramref name="st"/> was modified (and should be saved).
    /// </summary>
    public static bool PromoteIfDue(BlockState st, DateTime nowUtc)
    {
        if (st.Pending is null || st.PendingEffectiveUtc is not { } eff || nowUtc < eff)
            return false;

        st.Active = st.Pending.Clone();
        st.Pending = null;
        st.PendingEffectiveUtc = null;
        return true;
    }

    /// <summary>
    /// True if <paramref name="candidate"/> blocks everything <paramref name="current"/> blocks, for
    /// every folder. Adding folders or entries passes; dropping either one does not.
    ///
    /// <para>Compared per folder rather than as one flat set, because moving a block from one
    /// folder to another unblocks it where it used to apply — that is a relaxation even though the
    /// total number of entries is unchanged.</para>
    /// </summary>
    public static bool IsAtLeastAsStrict(FolderBlocks candidate, FolderBlocks current)
    {
        foreach (var folder in Folders(current))
        {
            var before = current.For(folder);
            if (before.Count == 0) continue;

            var after = new HashSet<string>(candidate.For(folder), StringComparer.OrdinalIgnoreCase);
            if (before.Any(e => !after.Contains(e))) return false;
        }
        return true;
    }

    /// <summary>Order-insensitive equality, so a reordered editor round-trip is not a change.</summary>
    public static bool SameAs(FolderBlocks a, FolderBlocks b)
    {
        var keys = Folders(a).Union(Folders(b), StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var folder in keys)
        {
            var left = a.For(folder).OrderBy(e => e, StringComparer.OrdinalIgnoreCase);
            var right = b.For(folder).OrderBy(e => e, StringComparer.OrdinalIgnoreCase);
            if (!left.SequenceEqual(right, StringComparer.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static IEnumerable<string> Folders(FolderBlocks blocks) =>
        blocks.Rules.Select(r => r.Folder).Distinct(StringComparer.OrdinalIgnoreCase);
}
