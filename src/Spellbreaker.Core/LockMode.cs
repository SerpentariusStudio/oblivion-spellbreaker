namespace Spellbreaker.Core;

/// <summary>
/// How restrictive a lock is. The numeric values are the <b>strictness ordering</b> and are
/// relied on directly (<c>&gt;</c> means stricter), so do not reorder or renumber them —
/// both the overlap rule ("strictest wins") and the plan's change control ("a change that is
/// strictly more enforcement applies immediately") are comparisons on these values.
/// </summary>
public enum LockMode
{
    /// <summary>
    /// Nothing is enforced — a plan row you have not finished deciding on. It is <b>inert</b>: it
    /// never arms, never warns, and contributes nothing to the plan's coverage.
    ///
    /// <para>This exists because the alternative bit us. A row whose mode was set but whose folder
    /// was not used to arm as <see cref="None"/> ("don't reward forgetting"), which meant a
    /// half-finished Thursday row silently became a seven-hour blackout. The worst outcome of an
    /// unfinished row should be a lock that visibly didn't happen, not one that surprised you —
    /// so incompleteness gets its own state rather than being rounded up to the strictest one.</para>
    ///
    /// <para>Rank 0 deliberately coincides with <see cref="LockModes.Rank"/>'s value for "no window
    /// at all": to the plan's coverage math, an Undecided row and an empty slot are the same thing.
    /// Softening a real window to Undecided is therefore a weakening like any other, and waits out
    /// the anti-impulse delay — it is not an escape hatch.</para>
    /// </summary>
    Undecided = 0,

    /// <summary>
    /// Denylisted apps are killed and VS Code/Explorer are confined to the single allowed
    /// folder. Terminals are fully allowed — this is a workable state, just a narrow one.
    /// </summary>
    Folder = 1,

    /// <summary>
    /// Nothing is allowed: no folder can be chosen or opened, every Explorer window is
    /// closed, VS Code is killed outright, and interactive terminals are killed. This is the
    /// nightly state.
    /// </summary>
    None = 2,
}

public static class LockModes
{
    /// <summary>The stricter of two modes. Locks only ever move in this direction.</summary>
    public static LockMode Strictest(LockMode a, LockMode b) => a > b ? a : b;

    /// <summary>
    /// Strictness of an <i>optional</i> mode, where null means "not locked at all". Used by
    /// the plan's minute-by-minute comparison, where most minutes are uncovered.
    /// </summary>
    public static int Rank(LockMode? mode) => mode is null ? 0 : (int)mode;

    /// <summary>Parses "undecided"/"folder"/"none" from the control pipe and the plan file.</summary>
    public static bool TryParse(string? text, out LockMode mode)
    {
        mode = LockMode.None;
        if (string.IsNullOrWhiteSpace(text)) return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "undecided": mode = LockMode.Undecided; return true;
            case "folder": mode = LockMode.Folder; return true;
            case "none": mode = LockMode.None; return true;
            default: return false;
        }
    }

    public static string ToWord(this LockMode mode) => mode switch
    {
        LockMode.Undecided => "undecided",
        LockMode.Folder => "folder",
        _ => "none",
    };

    /// <summary>
    /// True for a mode that actually arms something. Only <see cref="LockMode.Undecided"/> fails
    /// this, and every path that reads a plan row has to check it — an inert row must not arm,
    /// warn, or count toward coverage.
    /// </summary>
    public static bool Locks(this LockMode mode) => mode != LockMode.Undecided;
}
