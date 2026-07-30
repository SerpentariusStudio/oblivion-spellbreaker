using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Windows;
using Spellbreaker.Core;
using WinForms = System.Windows.Forms;

namespace Spellbreaker.Tray;

/// <summary>
/// The weekly-plan editor. Edits a local copy and submits the whole plan in one go, because
/// that is the unit the anti-impulse rule is applied to: the service compares the submitted
/// plan against the active one minute by minute and decides immediate-or-staged for the change
/// as a whole (see <see cref="PlanManager"/>). Applying row by row would let a weakening edit
/// slip through as a sequence of individually-innocent steps.
///
/// <para>The editor is deliberately usable during a lock. It cannot shorten one: an armed
/// window lives in the frozen session state, not in the plan, and the delay still applies to
/// anything that weakens a future night.</para>
/// </summary>
public partial class PlanEditorWindow : Window
{
    /// <summary>
    /// One grid row. Strings rather than <see cref="TimeOnly"/>/<see cref="LockMode"/> so a
    /// half-typed "1" in the Start box is just an invalid row on Apply instead of a binding
    /// error the user cannot see or act on.
    ///
    /// <para><see cref="INotifyPropertyChanged"/> is needed for one reason: the folder is set from
    /// code-behind (a browse dialog) rather than typed into a cell, so without notification the grid
    /// would keep showing the old folder while the model held the new one.</para>
    /// </summary>
    public sealed class Row : INotifyPropertyChanged
    {
        private string? _folder;

        public string Day { get; set; } = "mon";
        public string Start { get; set; } = "17:00";
        public string End { get; set; } = "05:00";

        /// <summary>
        /// Defaults to undecided — a new row must be given a mode deliberately. It used to default
        /// to "none", which meant adding a row and leaving it scheduled a blackout.
        /// </summary>
        public string Mode { get; set; } = "undecided";

        public string? Folder
        {
            get => _folder;
            set
            {
                _folder = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Folder)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FolderLabel)));
            }
        }

        /// <summary>Leaf folder name for the cell; the full path is the cell's tooltip.</summary>
        public string FolderLabel =>
            string.IsNullOrWhiteSpace(Folder)
                ? "(none)"
                : System.IO.Path.GetFileName(Folder.TrimEnd('\\', '/'));

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static readonly JsonSerializerOptions PlanJsonOpts = new() { WriteIndented = false };

    private readonly ObservableCollection<Row> _rows = new();

    public PlanEditorWindow()
    {
        InitializeComponent();
        Rows.ItemsSource = _rows;
        LoadFromDisk();
    }

    /// <summary>
    /// Load the <b>active</b> plan, not a pending one. Showing the staged version would invite
    /// editing on top of a change that has not landed yet, and Apply compares against the
    /// active plan — so the two would disagree about what "no change" means.
    /// </summary>
    private void LoadFromDisk()
    {
        var planState = Store.LoadPlan();
        Fill(planState.Active);

        PendingText.Text = planState.HasPending
            ? $"A change is already staged: '{planState.Pending}' takes effect " +
              $"{planState.PendingEffectiveUtc!.Value.ToLocalTime():yyyy-MM-dd HH:mm}. " +
              "Applying a tightening change now discards it."
            : "";
    }

    private void Fill(WeeklyPlan plan)
    {
        EnabledBox.IsChecked = plan.Enabled;
        _rows.Clear();
        foreach (var day in PlanEntry.WeekOrder)
        {
            foreach (var entry in plan.ForDay(day))
            {
                _rows.Add(new Row
                {
                    Day = PlanEntry.ShortDay(entry.Day),
                    Start = entry.StartLocal.ToString("HH\\:mm"),
                    End = entry.EndLocal.ToString("HH\\:mm"),
                    Mode = entry.Mode.ToWord(),
                    Folder = entry.Folder,
                });
            }
        }
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        Rows.CommitEdit();
        if (_rows.Count >= WeeklyPlan.MaxEntries)
        {
            StatusText.Text = $"That's the limit ({WeeklyPlan.MaxEntries} windows).";
            return;
        }
        StatusText.Text = "";
        _rows.Add(new Row());
        Rows.SelectedItem = _rows[^1];
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        Rows.CommitEdit();
        StatusText.Text = "";
        foreach (var row in Rows.SelectedItems.Cast<Row>().ToList())
            _rows.Remove(row);
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        Fill(WeeklyPlan.DefaultPlan());
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        // Without this, the cell being edited right now is still uncommitted and its new value
        // would be silently dropped from the submitted plan.
        Rows.CommitEdit();
        StatusText.Text = "";

        if (!TryBuildPlan(out var plan, out var problem))
        {
            StatusText.Text = problem;
            return;
        }

        var json = JsonSerializer.Serialize(plan, PlanJsonOpts);
        var response = PipeClient.Send("PLAN SET " + json, timeoutMs: 4000);

        var message = response.Length > 4 ? response[4..] : response;
        if (response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
        {
            StatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            StatusText.Text = message;
            LoadFromDisk(); // reflect what the service actually stored, staged or not
        }
        else
        {
            StatusText.Foreground = System.Windows.Media.Brushes.IndianRed;
            StatusText.Text = message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ---- per-row folder and blocks ---------------------------------------------------

    /// <summary>
    /// Pick the folder for the row whose "…" button was clicked. Reached from the cell template, so
    /// the row comes from the button's DataContext rather than the grid's selection — clicking a
    /// button inside a cell does not necessarily select that row first.
    /// </summary>
    private void OnPickRowFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row) return;
        StatusText.Text = "";

        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Pick the folder this window confines you to",
            UseDescriptionForTitle = true,
            SelectedPath = string.IsNullOrWhiteSpace(row.Folder) ? "" : row.Folder,
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;

        row.Folder = dlg.SelectedPath;

        // Picking a folder is only meaningful for a folder-mode row, and doing it is a clear
        // statement of intent — so promote an undecided row rather than making the user set the mode
        // separately and wonder why the folder had no effect.
        if (!string.Equals(row.Mode, "folder", StringComparison.OrdinalIgnoreCase))
        {
            row.Mode = "folder";
            Rows.Items.Refresh();
            StatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            StatusText.Text = "Row switched to folder mode, since it now names a folder.";
        }
    }

    private void OnClearRowFolderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row) return;
        StatusText.Text = "";
        row.Folder = null;
    }

    /// <summary>
    /// Edit the blocked-exe list for the selected row's folder. Keyed by folder, so this is the same
    /// list every other row (and every manual session) pointing at that folder will see.
    /// </summary>
    private void OnBlockedExesClick(object sender, RoutedEventArgs e)
    {
        Rows.CommitEdit();
        StatusText.Foreground = System.Windows.Media.Brushes.IndianRed;
        StatusText.Text = "";

        if (Rows.SelectedItem is not Row row)
        {
            StatusText.Text = "Select a row first — blocks belong to that row's folder.";
            return;
        }
        if (string.IsNullOrWhiteSpace(row.Folder))
        {
            StatusText.Text = "That row has no folder yet — pick one, then set its blocked exes.";
            return;
        }

        new BlockEditorWindow(row.Folder) { Owner = this }.ShowDialog();
    }

    /// <summary>
    /// Turn the grid into a <see cref="WeeklyPlan"/>, reporting the first bad row rather than
    /// silently skipping it — a dropped row is a night that quietly stops being enforced.
    /// </summary>
    private bool TryBuildPlan(out WeeklyPlan plan, out string problem)
    {
        plan = new WeeklyPlan { Enabled = EnabledBox.IsChecked == true, Entries = new List<PlanEntry>() };
        problem = "";

        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            if (!PlanEntry.TryParseDay(row.Day, out var day))
            {
                problem = $"Row {i + 1}: '{row.Day}' is not a day (mon…sun).";
                return false;
            }
            if (!TryParseHm(row.Start, out var start))
            {
                problem = $"Row {i + 1}: start '{row.Start}' must be HH:mm (24-hour).";
                return false;
            }
            if (!TryParseHm(row.End, out var end))
            {
                problem = $"Row {i + 1}: end '{row.End}' must be HH:mm (24-hour).";
                return false;
            }
            if (!LockModes.TryParse(row.Mode, out var mode))
            {
                problem = $"Row {i + 1}: mode must be 'undecided', 'folder' or 'none'.";
                return false;
            }
            if (start == end)
            {
                problem = $"Row {i + 1}: start and end must differ (a zero-length window means nothing).";
                return false;
            }
            if (mode == LockMode.Folder && string.IsNullOrWhiteSpace(row.Folder))
            {
                // The whole point of the Undecided mode: this used to be accepted and then armed as
                // a blackout hours later. Now it cannot leave the editor.
                problem = $"Row {i + 1}: folder mode needs a folder — pick one with '…', " +
                          "or set the row to undecided.";
                return false;
            }
            if (mode != LockMode.Folder && !string.IsNullOrWhiteSpace(row.Folder))
            {
                problem = $"Row {i + 1}: {mode.ToWord()} mode allows no folder — clear it with '✕'.";
                return false;
            }

            plan.Entries.Add(new PlanEntry
            {
                Day = day,
                StartLocal = start,
                EndLocal = end,
                Mode = mode,
                Folder = mode == LockMode.Folder ? row.Folder!.Trim() : null,
            });
        }

        if (plan.Validate() is { } invalid) { problem = invalid; return false; }
        return true;
    }

    private static bool TryParseHm(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), "HH\\:mm", out time) ||
        TimeOnly.TryParseExact(text?.Trim(), "H\\:mm", out time);
}
