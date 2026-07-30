using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Windows;
using Spellbreaker.Core;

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
    /// </summary>
    public sealed class Row
    {
        public string Day { get; set; } = "mon";
        public string Start { get; set; } = "17:00";
        public string End { get; set; } = "05:00";
        public string Mode { get; set; } = "none";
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
                problem = $"Row {i + 1}: mode must be 'folder' or 'none'.";
                return false;
            }
            if (start == end)
            {
                problem = $"Row {i + 1}: start and end must differ (a zero-length window means nothing).";
                return false;
            }

            plan.Entries.Add(new PlanEntry { Day = day, StartLocal = start, EndLocal = end, Mode = mode });
        }

        if (plan.Validate() is { } invalid) { problem = invalid; return false; }
        return true;
    }

    private static bool TryParseHm(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), "HH\\:mm", out time) ||
        TimeOnly.TryParseExact(text?.Trim(), "H\\:mm", out time);
}
