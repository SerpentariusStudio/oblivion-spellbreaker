namespace Spellbreaker.Core;

/// <summary>
/// Shared "is this path inside one of these allowed roots" check, used by the Explorer
/// guard (and mirrored in the VS Code guard extension, which can't share this code
/// directly since it runs in Node.js — keep the two in sync if this logic changes).
/// </summary>
public static class PathRules
{
    /// <summary>
    /// True if <paramref name="path"/> is exactly one of <paramref name="roots"/> or a
    /// descendant of one. Comparison is case-insensitive (NTFS paths are case-preserving,
    /// not case-sensitive). A null/empty path (e.g. a virtual shell folder with no real
    /// filesystem location) never matches.
    /// </summary>
    public static bool IsUnder(string? path, IEnumerable<string> roots)
    {
        if (string.IsNullOrEmpty(path)) return false;

        var normalizedPath = NormalizeRoot(path);
        return roots
            .Select(NormalizeRoot)
            .Any(root => normalizedPath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                         normalizedPath.StartsWith(root + Path.DirectorySeparatorChar,
                             StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Trim a trailing separator so "E:\Foo\" and "E:\Foo" compare equal.</summary>
    private static string NormalizeRoot(string root) =>
        root.TrimEnd('\\', '/');
}
