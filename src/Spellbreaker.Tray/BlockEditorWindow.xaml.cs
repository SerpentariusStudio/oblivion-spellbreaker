using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using Spellbreaker.Core;
using WinForms = System.Windows.Forms;

namespace Spellbreaker.Tray;

/// <summary>
/// Editor for one folder's blocked executables. Scoped to a single folder because that is how the
/// blocks are keyed: the list belongs to the folder, not to the plan row or session that happens to
/// be using it, so every row pointing at that folder shares one list instead of drifting copies.
///
/// <para>Like the plan editor, this submits the <b>whole</b> block set in one call. The
/// anti-impulse rule is applied to the change as a whole (see <see cref="BlockManager"/>), and
/// accepting removals one at a time would let an unblock through as a sequence of individually
/// innocent steps.</para>
/// </summary>
public partial class BlockEditorWindow : Window
{
    private static readonly JsonSerializerOptions BlockJsonOpts = new() { WriteIndented = false };
    private static readonly JsonSerializerOptions ReadJsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly string _folder;
    private readonly ObservableCollection<string> _entries = new();

    /// <summary>
    /// The other folders' rules, kept verbatim so applying this window's changes cannot disturb
    /// them. Without this, submitting the whole set would delete every other folder's blocks — which
    /// <see cref="BlockManager"/> would correctly read as a mass unblock and stage for 24h.
    /// </summary>
    private List<FolderBlockRule> _otherRules = new();

    public BlockEditorWindow(string folder)
    {
        InitializeComponent();
        _folder = folder;
        Entries.ItemsSource = _entries;
        FolderText.Text = "Blocked while working in: " + folder;
        LoadFromService();
    }

    private void LoadFromService()
    {
        var response = PipeClient.Send("BLOCK GET", timeoutMs: 4000);
        if (!response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
        {
            Fail(response.Length > 4 ? response[4..] : response);
            return;
        }

        FolderBlocks? blocks;
        try
        {
            blocks = JsonSerializer.Deserialize<FolderBlocks>(response[3..], ReadJsonOpts);
        }
        catch (JsonException ex)
        {
            Fail("Could not read the current blocks: " + ex.Message);
            return;
        }
        blocks ??= new FolderBlocks();

        var key = FolderBlocks.Key(_folder);
        _otherRules = blocks.Rules.Where(r => FolderBlocks.Key(r.Folder) != key).ToList();

        _entries.Clear();
        foreach (var entry in blocks.For(_folder)) _entries.Add(entry);

        PendingText.Text = "";
        var status = PipeClient.Send("BLOCK STATUS");
        if (status.Contains("pending", StringComparison.OrdinalIgnoreCase))
            PendingText.Text = "A change is already staged: " + status;
    }

    private void OnAddFileClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        using var dlg = new WinForms.OpenFileDialog
        {
            Title = "Pick an executable to block while working in this folder",
            Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;

        Add(dlg.FileName);
    }

    private void OnAddNameClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            Fail("Type an image name first, e.g. songbird.exe.");
            return;
        }
        if (name.Contains('\\') || name.Contains('/'))
        {
            // Silently accepting it would work, but the two shapes mean different things and the
            // file picker is the right tool for a path — say so rather than blur the distinction.
            Fail("That looks like a path — use 'Add exe…' for those. A name has no slashes.");
            return;
        }

        Add(name);
        NameBox.Clear();
    }

    private void Add(string entry)
    {
        if (_entries.Contains(entry, StringComparer.OrdinalIgnoreCase))
        {
            Fail("That's already on the list.");
            return;
        }
        if (_entries.Count >= FolderBlocks.MaxExesPerRule)
        {
            Fail($"That's the limit ({FolderBlocks.MaxExesPerRule} per folder).");
            return;
        }
        _entries.Add(entry);
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        foreach (var entry in Entries.SelectedItems.Cast<string>().ToList())
            _entries.Remove(entry);
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        var blocks = new FolderBlocks { Rules = new List<FolderBlockRule>(_otherRules) };
        if (_entries.Count > 0)
        {
            blocks.Rules.Add(new FolderBlockRule
            {
                Folder = _folder,
                BlockedExes = _entries.ToList(),
            });
        }

        var response = PipeClient.Send(
            "BLOCK SET " + JsonSerializer.Serialize(blocks, BlockJsonOpts), timeoutMs: 4000);
        var message = response.Length > 4 ? response[4..] : response;

        if (response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
        {
            StatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            StatusText.Text = message;
            LoadFromService(); // reflect what the service actually stored, staged or not
        }
        else
        {
            Fail(message);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void Fail(string message)
    {
        StatusText.Foreground = System.Windows.Media.Brushes.IndianRed;
        StatusText.Text = message;
    }
}
