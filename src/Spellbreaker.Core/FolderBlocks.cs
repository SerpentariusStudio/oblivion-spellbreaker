using System.Text.Json.Serialization;

namespace Spellbreaker.Core;

/// <summary>
/// The executables forbidden while a particular folder is the allowed one. This is the
/// cross-project block: working in <c>rust-training</c> should not let you run
/// <c>songbird-tiny</c>'s built binary, and vice versa — the folder restriction alone cannot stop
/// that, because a finished .exe does not need its source folder open to run.
///
/// <para>Keyed by folder rather than by plan row, so a list is written once and every lock that
/// allows that folder inherits it — the weekly plan's Monday and Thursday rows pointing at the same
/// folder share one list instead of two copies that can drift apart.</para>
/// </summary>
public sealed class FolderBlockRule
{
    /// <summary>The allowed folder these blocks apply to. Matched exactly (case-insensitively),
    /// not by containment: this is a key, not a path rule.</summary>
    public string Folder { get; set; } = "";

    /// <summary>
    /// What to kill. Two shapes, distinguished by whether the entry contains a directory
    /// separator:
    /// <list type="bullet">
    /// <item>a <b>path</b> (<c>E:\Programs\songbird-tiny\shell\target\release\songbird.exe</c>) —
    /// matches that executable, or everything beneath it if it names a directory;</item>
    /// <item>a bare <b>name</b> (<c>songbird.exe</c>) — matches that image wherever it lives.</item>
    /// </list>
    /// </summary>
    public List<string> BlockedExes { get; set; } = new();

    public FolderBlockRule Clone() =>
        new() { Folder = Folder, BlockedExes = new List<string>(BlockedExes) };
}

/// <summary>
/// Every folder's block list. A flat list rather than a dictionary so the JSON stays diff-friendly
/// and the editor can round-trip it without key-escaping concerns.
/// </summary>
public sealed class FolderBlocks
{
    public List<FolderBlockRule> Rules { get; set; } = new();

    /// <summary>Cap on rules and on entries per rule, to keep the file and the log bounded.</summary>
    public const int MaxRules = 64;
    public const int MaxExesPerRule = 64;

    public FolderBlocks Clone() => new() { Rules = Rules.Select(r => r.Clone()).ToList() };

    /// <summary>Trailing-separator- and case-insensitive folder key.</summary>
    public static string Key(string? folder) =>
        (folder ?? "").Trim().TrimEnd('\\', '/').ToLowerInvariant();

    /// <summary>
    /// The blocked executables for <paramref name="folder"/>, or an empty list when that folder has
    /// no rule. Union across duplicate rules for the same folder, so a hand-edited file with two
    /// entries for one folder blocks both sets rather than silently honouring only the first.
    /// </summary>
    public List<string> For(string? folder)
    {
        var key = Key(folder);
        if (key.Length == 0) return new List<string>();

        return Rules
            .Where(r => Key(r.Folder) == key)
            .SelectMany(r => r.BlockedExes)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The blocked executables for all of <paramref name="folders"/> combined.</summary>
    public List<string> ForAll(IEnumerable<string> folders) =>
        folders.SelectMany(For).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public string? Validate()
    {
        if (Rules.Count > MaxRules)
            return $"Too many folders with block lists ({Rules.Count}); the limit is {MaxRules}.";

        foreach (var rule in Rules)
        {
            if (Key(rule.Folder).Length == 0)
                return "A block list has no folder.";
            if (rule.BlockedExes.Count > MaxExesPerRule)
                return $"{rule.Folder}: too many blocked exes ({rule.BlockedExes.Count}); " +
                       $"the limit is {MaxExesPerRule}.";
        }
        return null;
    }

    public override string ToString()
    {
        var withEntries = Rules.Where(r => r.BlockedExes.Count > 0).ToList();
        if (withEntries.Count == 0) return "no exe blocks";
        return string.Join("; ", withEntries.Select(r =>
            $"{Path.GetFileName(r.Folder.TrimEnd('\\', '/'))}: {r.BlockedExes.Count} blocked"));
    }
}

/// <summary>
/// Persisted block state, shaped exactly like <see cref="PlanState"/> — SYSTEM-owned, with an
/// <see cref="Active"/> set and any <see cref="Pending"/> change waiting out the anti-impulse
/// delay. Same reasoning, same structure: adding a block is adding enforcement and lands now,
/// removing one is taking enforcement away and waits.
/// </summary>
public sealed class BlockState
{
    public FolderBlocks Active { get; set; } = new();

    public FolderBlocks? Pending { get; set; }

    public DateTime? PendingEffectiveUtc { get; set; }

    [JsonIgnore]
    public bool HasPending => Pending is not null && PendingEffectiveUtc is not null;

    public static BlockState Default() => new();
}
