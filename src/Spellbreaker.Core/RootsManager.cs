namespace Spellbreaker.Core;

/// <summary>
/// Owns the one allowed folder. Mirrors <see cref="SessionManager"/>'s validate-then-apply
/// shape.
///
/// <para>There is <b>no default folder</b>, and the pick is <b>cleared every time a session
/// ends</b>. Both are deliberate: the allowlist is a decision you make immediately before each
/// Folder-mode lock, not a setting that quietly persists and gets reused out of habit. The
/// consequence — a manual Folder session cannot start until you have picked something — is the
/// point, not a side effect.</para>
/// </summary>
public static class RootsManager
{
    public sealed record SetResult(bool Ok, string Message);

    /// <summary>
    /// Replace the allowed folder with <paramref name="path"/>. Exactly one folder is allowed,
    /// so this overwrites rather than accumulates. Rejected while a session is active: the
    /// allowlist is frozen at arm time, and in None mode no folder may be chosen at all.
    /// </summary>
    public static SetResult SetAllowedRoot(string path)
    {
        if (Store.LoadState() is { Running: true } state)
        {
            return new SetResult(false, state.Mode == LockMode.None
                ? "No folder can be chosen during a None lock."
                : "Can't change the allowed folder during an active session.");
        }

        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return new SetResult(false, $"Invalid path: {ex.Message}"); }

        if (!Directory.Exists(full))
            return new SetResult(false, $"Folder does not exist: {full}");

        // A drive root would allow the whole disk, which is indistinguishable from having no
        // restriction at all — the one shape of "allowed folder" that defeats the feature.
        if (Path.GetPathRoot(full)?.TrimEnd('\\') == full.TrimEnd('\\'))
            return new SetResult(false, $"'{full}' is a whole drive — pick a folder inside it.");

        var config = Store.LoadConfig();
        config.VsCodeAllowedRoots = new List<string> { full };
        config.ExplorerAllowedRoots = new List<string> { full };
        Store.SaveConfig(config);
        return new SetResult(true, $"Allowed folder: {full}");
    }

    /// <summary>
    /// Forget the picked folder. Called by the user while idle, and by the enforcer every time
    /// a session ends — so the next Folder lock always demands a fresh, deliberate choice.
    /// </summary>
    public static SetResult ClearAllowedRoot()
    {
        if (Store.LoadState() is { Running: true })
            return new SetResult(false, "Can't change the allowed folder during an active session.");

        Clear();
        return new SetResult(true, "No folder is allowed now. Pick one before locking in.");
    }

    /// <summary>
    /// Unconditional clear, for the enforcer's end-of-session path. Bypasses the active-session
    /// check above because the session has just ended by definition — and because failing to
    /// clear here would leave a stale pick that the next lock silently reuses.
    /// </summary>
    public static void Clear()
    {
        var config = Store.LoadConfig();
        if (config.VsCodeAllowedRoots.Count == 0 && config.ExplorerAllowedRoots.Count == 0) return;

        config.VsCodeAllowedRoots.Clear();
        config.ExplorerAllowedRoots.Clear();
        Store.SaveConfig(config);
    }

    /// <summary>The picked folder, or null when none has been chosen.</summary>
    public static string? Current()
    {
        var config = Store.LoadConfig();
        return config.VsCodeAllowedRoots.FirstOrDefault();
    }
}
