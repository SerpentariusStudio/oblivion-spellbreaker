namespace Spellbreaker.Core;

/// <summary>
/// Applies a picked "extra" folder on top of <see cref="Config.DefaultAllowedRoot"/> to both
/// the VS Code and Explorer allowlists. Mirrors <see cref="SessionManager"/>'s
/// validate-then-apply shape.
/// </summary>
public static class RootsManager
{
    public sealed record SetResult(bool Ok, string Message);

    /// <summary>
    /// Replace any previously picked extra root with <paramref name="path"/>. Rejected while
    /// a session is active, since the allowlist is frozen at session start and an edit here
    /// would otherwise silently do nothing until the next session.
    /// </summary>
    public static SetResult SetExtraRoot(string path)
    {
        var state = Store.LoadState();
        if (state is { Active: true } && !state.Expired)
            return new SetResult(false, "Can't change the whitelist during an active session.");

        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return new SetResult(false, $"Invalid path: {ex.Message}"); }

        if (!Directory.Exists(full))
            return new SetResult(false, $"Folder does not exist: {full}");

        var roots = new List<string> { Config.DefaultAllowedRoot };
        if (!string.Equals(full, Config.DefaultAllowedRoot, StringComparison.OrdinalIgnoreCase))
            roots.Add(full);

        var config = Store.LoadConfig();
        config.VsCodeAllowedRoots = new List<string>(roots);
        config.ExplorerAllowedRoots = new List<string>(roots);
        Store.SaveConfig(config);
        return new SetResult(true, $"Whitelist now: {string.Join(", ", roots)}");
    }
}
