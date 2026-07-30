namespace Spellbreaker.Core;

/// <summary>
/// The single place session rules live, so the service and any other caller enforce the
/// exact same invariants: deliberate, bounded duration; a folder chosen before a Folder lock;
/// deny early exit; freeze everything the guards act on at start.
/// </summary>
public static class SessionManager
{
    public sealed record StartResult(bool Ok, string Message, SessionState? State = null);

    /// <summary>
    /// Validate and start a session of <paramref name="minutes"/> in <paramref name="mode"/>.
    /// Out-of-range requests are <b>rejected, not clamped</b> — a fat-fingered "600" fails
    /// loudly instead of silently locking the user in.
    ///
    /// <para>A <see cref="LockMode.Folder"/> start requires a folder to have been picked
    /// already; without one there is nothing for the lock to allow, and it would be
    /// indistinguishable from None without saying so. A <see cref="LockMode.None"/> start needs
    /// nothing and is always available — going dark is never gated.</para>
    ///
    /// <para>Starting on top of a running session is refused, <i>except</i> that a None start
    /// may tighten a running Folder lock: that only ever adds enforcement, which is the same
    /// asymmetry the plan's change control uses. It extends the deadline when the new one is
    /// later and never pulls it in, so this cannot become an early exit.</para>
    /// </summary>
    public static StartResult Start(int minutes, LockMode mode)
    {
        if (minutes < Constants.MinSessionMinutes || minutes > Constants.MaxSessionMinutes)
        {
            return new StartResult(false,
                $"Rejected: duration must be {Constants.MinSessionMinutes}–{Constants.MaxSessionMinutes} minutes (got {minutes}).");
        }

        // Undecided describes an unfinished plan row, not a lock. There is nothing for it to
        // enforce, so starting one manually is a request with no meaning rather than a no-op.
        if (!mode.Locks())
            return new StartResult(false, $"Rejected: '{mode.ToWord()}' is not something to lock into.");

        var config = Store.LoadConfig();
        if (mode == LockMode.Folder && config.VsCodeAllowedRoots.Count == 0)
        {
            return new StartResult(false,
                "Rejected: pick the folder you're allowed to work in before locking in.");
        }

        var now = DateTime.UtcNow;
        var existing = Store.LoadState();
        if (existing.Running)
        {
            if (mode != LockMode.None || existing.Mode == LockMode.None)
            {
                return new StartResult(false,
                    $"A session is already active ({Describe(existing.Remaining)} left). There is no early exit.");
            }

            // Folder lock running, None requested: tighten in place.
            var tightened = existing.Tighten(LockMode.None);
            var extended = existing.Extend(now.AddMinutes(minutes));
            if (tightened || extended) Store.SaveState(existing);
            return new StartResult(true,
                $"Tightened to None until {existing.EndUtc!.Value.ToLocalTime():HH:mm} local. No early exit.",
                existing);
        }

        var roots = RootsFor(mode, config.VsCodeAllowedRoots);
        var state = new SessionState
        {
            Active = true,
            Mode = mode,
            StartedUtc = now,
            EndUtc = now.AddMinutes(minutes),
            DurationMinutes = minutes,
            // Freeze everything NOW; live config edits won't affect this session.
            FrozenDenylist = NormalizeAll(config.Denylist).ToList(),
            FrozenVsCodeAllowedRoots = roots,
            FrozenExplorerAllowedRoots = RootsFor(mode, config.ExplorerAllowedRoots),
            FrozenTerminalGuiDenylist = NormalizeAll(config.TerminalGuiDenylist).ToList(),
            FrozenTerminalShellDenylist = NormalizeAll(config.TerminalShellDenylist).ToList(),
            FrozenNoneModeDenylist = NormalizeAll(config.NoneModeDenylist).ToList(),
        };
        FreezeBlocks(state, roots);

        Store.SaveState(state);
        return new StartResult(true,
            $"Session started: {minutes} minute(s), {mode.ToWord()} mode. No early exit.", state);
    }

    /// <summary>
    /// Freeze the exe blocks belonging to <paramref name="roots"/> into
    /// <paramref name="state"/>, split into path-shaped and name-shaped entries so the enforcer does
    /// not have to re-classify them on every 500ms poll.
    ///
    /// <para>No-op unless the mode actually allows a folder: in None mode there is no folder whose
    /// blocks could apply, and everything they name is already forbidden.</para>
    /// </summary>
    public static void FreezeBlocks(SessionState state, IReadOnlyCollection<string> roots)
    {
        if (state.Mode != LockMode.Folder || roots.Count == 0) return;

        var (paths, names) = SplitBlockEntries(Store.LoadBlocks().Active.ForAll(roots));
        state.FrozenBlockedExePaths = paths;
        state.FrozenBlockedExeNames = names;
    }

    /// <summary>
    /// Classify block entries into path-shaped and name-shaped, the distinction being a directory
    /// separator: <c>…\release\songbird.exe</c> is a location, <c>songbird.exe</c> is an image name
    /// that matches wherever it lives. Kept separate from <see cref="FreezeBlocks"/> so the rule can
    /// be exercised without a blocks.json on disk.
    /// </summary>
    public static (List<string> Paths, List<string> Names) SplitBlockEntries(IEnumerable<string> entries)
    {
        var paths = new List<string>();
        var names = new List<string>();

        foreach (var entry in entries)
        {
            var text = entry.Trim();
            if (text.Length == 0) continue;

            if (text.Contains('\\') || text.Contains('/')) paths.Add(text);
            else names.Add(Normalize(text));
        }
        return (paths, names);
    }

    /// <summary>
    /// Freeze the allowlist for <paramref name="mode"/>. None keeps an empty list even if a
    /// folder happens to be on file — the mode is what decides, not leftover config.
    /// </summary>
    public static List<string> RootsFor(LockMode mode, IEnumerable<string> configured) =>
        mode == LockMode.None ? new List<string>() : new List<string>(configured);

    /// <summary>Strip an optional .exe and lower-case, for stable matching.</summary>
    public static string Normalize(string name)
    {
        name = name.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.ToLowerInvariant();
    }

    public static IEnumerable<string> NormalizeAll(IEnumerable<string> names) =>
        names.Select(Normalize).Where(n => n.Length > 0).Distinct();

    /// <summary>H:MM:SS once a lock runs an hour or longer (a nightly window), else MM:SS.</summary>
    public static string Describe(TimeSpan r) =>
        r.TotalHours >= 1
            ? $"{(int)r.TotalHours}:{r.Minutes:00}:{r.Seconds:00}"
            : $"{r.Minutes:00}:{r.Seconds:00}";
}
