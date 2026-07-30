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

    /// <summary>Parses "folder"/"none" from the control pipe and the plan file.</summary>
    public static bool TryParse(string? text, out LockMode mode)
    {
        mode = LockMode.None;
        if (string.IsNullOrWhiteSpace(text)) return false;

        switch (text.Trim().ToLowerInvariant())
        {
            case "folder": mode = LockMode.Folder; return true;
            case "none": mode = LockMode.None; return true;
            default: return false;
        }
    }

    public static string ToWord(this LockMode mode) => mode == LockMode.Folder ? "folder" : "none";
}
