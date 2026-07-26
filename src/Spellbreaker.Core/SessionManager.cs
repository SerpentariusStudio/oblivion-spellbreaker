namespace Spellbreaker.Core;

/// <summary>
/// The single place session rules live, so the service and any other caller enforce the
/// exact same invariants: deliberate, bounded duration; deny early exit; freeze the
/// denylist at start.
/// </summary>
public static class SessionManager
{
    public sealed record StartResult(bool Ok, string Message, SessionState? State = null);

    /// <summary>
    /// Validate and start a session of <paramref name="minutes"/>. Out-of-range requests
    /// are <b>rejected, not clamped</b> — a fat-fingered "600" fails loudly instead of
    /// silently locking the user in.
    /// </summary>
    public static StartResult Start(int minutes)
    {
        if (minutes < Constants.MinSessionMinutes || minutes > Constants.MaxSessionMinutes)
        {
            return new StartResult(false,
                $"Rejected: duration must be {Constants.MinSessionMinutes}–{Constants.MaxSessionMinutes} minutes (got {minutes}).");
        }

        var existing = Store.LoadState();
        if (existing is { Active: true } && !existing.Expired)
        {
            return new StartResult(false,
                $"A session is already active ({(int)existing.Remaining.TotalMinutes}m {existing.Remaining.Seconds}s left). There is no early exit.");
        }

        var now = DateTime.UtcNow;
        var config = Store.LoadConfig();
        var state = new SessionState
        {
            Active = true,
            StartedUtc = now,
            EndUtc = now.AddMinutes(minutes),
            DurationMinutes = minutes,
            // Freeze the denylist NOW; live config edits won't affect this session.
            FrozenDenylist = NormalizeAll(config.Denylist).ToList(),
            FrozenVsCodeAllowedRoots = new List<string>(config.VsCodeAllowedRoots),
            FrozenExplorerAllowedRoots = new List<string>(config.ExplorerAllowedRoots),
        };
        Store.SaveState(state);
        return new StartResult(true, $"Session started: {minutes} minute(s). No early exit.", state);
    }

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
}
