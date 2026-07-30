using System;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Spellbreaker.Core;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Spellbreaker.Tray;

public partial class MainWindow : Window
{
    /// <summary>How far ahead of a scheduled window to warn. Enough to save work and close
    /// things before a None window kills the editor and the terminals out from under you.</summary>
    private static readonly TimeSpan WarnAhead = TimeSpan.FromMinutes(5);

    private readonly DispatcherTimer _timer;
    private readonly WinForms.NotifyIcon _tray;
    private bool _exiting;

    /// <summary>The window start already warned about, so the balloon fires once per window
    /// rather than twice a second for the five minutes before it opens.</summary>
    private DateTime? _warnedFor;

    public MainWindow()
    {
        InitializeComponent();
        PositionTopRight();
        _tray = CreateTrayIcon();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();

        // The Explorer and terminal guards have to run from the user's session; see GuardLoop.
        // They keep running whether or not this window is visible, and are not stopped by
        // TryExit — the process going away is what the service's watchdog reacts to.
        GuardLoop.Start();
    }

    // ---- state reflection ----------------------------------------------------------

    private static bool SessionActive() => Store.LoadState().Running;

    private void Refresh()
    {
        var state = Store.LoadState();
        if (state.Running)
        {
            IdlePanel.Visibility = Visibility.Collapsed;
            LockedPanel.Visibility = Visibility.Visible;
            MinimizeButton.Visibility = Visibility.Visible;

            var text = SessionManager.Describe(state.Remaining);
            LockedHeader.Text = state.Mode == LockMode.None ? "LOCKED IN — NONE" : "LOCKED IN — FOLDER";
            Countdown.Text = text;
            LockedDetail.Text = state.Mode == LockMode.None
                ? "no folder, no terminal, no editor"
                : $"only {FolderLabel(state.FrozenVsCodeAllowedRoots.Count > 0 ? state.FrozenVsCodeAllowedRoots[0] : null)}";
            _tray.Text = $"Spellbreaker — locked {text} ({state.Mode.ToWord()})";
        }
        else
        {
            LockedPanel.Visibility = Visibility.Collapsed;
            MinimizeButton.Visibility = Visibility.Collapsed;
            IdlePanel.Visibility = Visibility.Visible;

            var root = RootsManager.Current();
            RootsInfo.Text = root is null ? "Allowed folder: (none)" : $"Allowed folder: {FolderLabel(root)}";
            PickFolderButton.IsEnabled = true;
            ClearFolderButton.IsEnabled = root is not null;
            BlockedExesButton.IsEnabled = root is not null;

            // Folder mode with nothing picked is not startable — that is the whole point of
            // clearing the pick at the end of every session, so make the reason visible rather
            // than only rejecting the click.
            StartButton.IsEnabled = !(FolderModeRadio.IsChecked == true && root is null);
            PlanInfo.Text = DescribePlan();
            _tray.Text = "Spellbreaker — idle";
        }

        WarnAboutUpcomingWindow();
    }

    /// <summary>Folder name alone, with the full path as a tooltip's worth of context in the log
    /// rather than in a 240px window.</summary>
    private static string FolderLabel(string? path) =>
        string.IsNullOrEmpty(path) ? "(none)" : Path.GetFileName(path.TrimEnd('\\', '/'));

    /// <summary>Read-only summary of the weekly plan for the idle panel.</summary>
    private static string DescribePlan()
    {
        var planState = Store.LoadPlan();
        var plan = planState.Active;

        string line;
        if (!plan.Enabled) line = "Weekly plan: off";
        else if (plan.Entries.Count == 0) line = "Weekly plan: empty";
        else if (PlanMath.TryNextWindowStart(plan, DateTime.Now, out var next, out var mode))
            line = $"Next lock: {mode.ToWord()} {next:ddd HH:mm}";
        else line = "Weekly plan: on";

        if (planState.HasPending)
            line += $"\n(staged change at {planState.PendingEffectiveUtc!.Value.ToLocalTime():MMM d HH:mm})";
        return line;
    }

    /// <summary>
    /// Balloon warning shortly before a scheduled window opens. Fires whatever the current
    /// state: a None window opening over a running Folder session is exactly when the warning
    /// matters most, since it is about to close the editor and the shells.
    /// </summary>
    private void WarnAboutUpcomingWindow()
    {
        var plan = Store.LoadPlan().Active;
        if (!PlanMath.TryNextWindowStart(plan, DateTime.Now, out var start, out var mode))
        {
            _warnedFor = null;
            return;
        }

        var until = start - DateTime.Now;
        if (until > WarnAhead || until < TimeSpan.Zero) return;
        if (_warnedFor == start) return;
        _warnedFor = start;

        var minutes = Math.Max(1, (int)Math.Ceiling(until.TotalMinutes));
        var detail = mode == LockMode.None
            ? "Folders, terminals and VS Code all close. Save your work."
            : "Only the allowed folder stays open.";
        _tray.ShowBalloonTip(8000, "Spellbreaker",
            $"{mode.ToWord()} lock starts in {minutes} min ({start:HH:mm}). {detail}",
            WinForms.ToolTipIcon.Warning);
    }

    // ---- the allowed folder ---------------------------------------------------------

    private void OnPickFolderClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Pick the one folder you're allowed to work in",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;

        Report(PipeClient.Send($"ROOT SET {dlg.SelectedPath}"));
        Refresh();
    }

    private void OnClearFolderClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        Report(PipeClient.Send("ROOT CLEAR"));
        Refresh();
    }

    /// <summary>
    /// Edit the blocked exes for the folder currently picked. Same folder-keyed list the weekly plan
    /// editor reaches, so a block set up for a scheduled window also applies to a manual session in
    /// that folder — and vice versa.
    /// </summary>
    private void OnBlockedExesClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        if (RootsManager.Current() is not { } folder)
        {
            StatusText.Text = "Pick a folder first — blocks belong to a folder.";
            return;
        }

        new BlockEditorWindow(folder) { Owner = this }.ShowDialog();
        Refresh();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        // Radio buttons fire Checked during InitializeComponent, before the panels exist.
        if (StatusText is null) return;
        StatusText.Text = "";
        Refresh();
    }

    // ---- start a session -----------------------------------------------------------

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";
        var mode = NoneModeRadio.IsChecked == true ? LockMode.None : LockMode.Folder;

        if (mode == LockMode.Folder && RootsManager.Current() is null)
        {
            StatusText.Text = "Pick a folder first — folder mode has nothing to allow without one.";
            return;
        }

        // Deliberate entry: explicit, in-range typed number. No default, no clamping.
        if (!int.TryParse(MinutesBox.Text.Trim(), out var minutes))
        {
            StatusText.Text = $"Type a number {Constants.MinSessionMinutes}–{Constants.MaxSessionMinutes}.";
            return;
        }
        if (minutes < Constants.MinSessionMinutes || minutes > Constants.MaxSessionMinutes)
        {
            StatusText.Text = $"Must be {Constants.MinSessionMinutes}–{Constants.MaxSessionMinutes}. No exceptions.";
            return;
        }

        var response = PipeClient.Send($"START {minutes} {mode.ToWord()}");
        if (response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
        {
            MinutesBox.Clear();
            Refresh();
        }
        else
        {
            Report(response);
        }
    }

    // ---- the weekly plan editor -----------------------------------------------------

    private void OnEditPlanClick(object sender, RoutedEventArgs e)
    {
        // Editable during a session on purpose: a plan change never touches a window that is
        // already armed (that lives in the frozen session state), and weakening one still waits
        // out the delay — so there is nothing to protect by hiding the editor while locked.
        var editor = new PlanEditorWindow { Owner = this };
        editor.ShowDialog();
        Refresh();
    }

    // ---- close / tray behavior -----------------------------------------------------

    /// <summary>
    /// Closing is blocked entirely while a session is active (no Alt+F4 escape). When
    /// idle, closing just hides to the tray — the app keeps running there.
    /// </summary>
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return; // a real shutdown from the tray menu

        e.Cancel = true;

        if (SessionActive())
        {
            StatusText.Text = "Locked in — can't close.";
            return; // stay visible, do nothing
        }

        Hide();
        _tray.ShowBalloonTip(1500, "Spellbreaker",
            "Still running in the tray. Click the icon to reopen.", WinForms.ToolTipIcon.Info);
    }

    /// <summary>
    /// Minimize-to-tray while locked. Distinct from <see cref="OnClosing"/>'s refusal to
    /// close during a session — hiding the window has no bearing on enforcement, which
    /// runs entirely in the service regardless of whether this countdown is visible.
    /// </summary>
    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _tray.ShowBalloonTip(1500, "Spellbreaker",
            "Still locked in — click the tray icon to bring the countdown back.", WinForms.ToolTipIcon.Info);
    }

    private WinForms.NotifyIcon CreateTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Show countdown", null, (_, _) => ShowFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => TryExit());

        var icon = new WinForms.NotifyIcon
        {
            Icon = BuildIcon(),
            Visible = true,
            Text = "Spellbreaker",
            ContextMenuStrip = menu,
        };
        icon.DoubleClick += (_, _) => ShowFromTray();
        return icon;
    }

    private void ShowFromTray()
    {
        PositionTopRight();
        Show();
        Activate();
        Topmost = true;
    }

    /// <summary>Exit is also refused during a session, for consistency with closing.</summary>
    private void TryExit()
    {
        if (SessionActive())
        {
            _tray.ShowBalloonTip(2000, "Spellbreaker",
                "Can't exit during a session — enforcement continues regardless.",
                WinForms.ToolTipIcon.Warning);
            return;
        }
        _exiting = true;
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    /// <summary>Generate a small accent-colored "S" icon at runtime (no .ico to ship).</summary>
    private static Drawing.Icon BuildIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x6A, 0xA6, 0xFF));
            g.FillEllipse(fill, 1, 1, 30, 30);
            using var font = new Drawing.Font("Segoe UI", 15, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            using var fmt = new Drawing.StringFormat
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center,
            };
            g.DrawString("S", font, Drawing.Brushes.White, new Drawing.RectangleF(0, 0, 32, 32), fmt);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    // ---- misc UI -------------------------------------------------------------------

    /// <summary>Show the service's reply, stripped of its OK/ERR prefix. Success is silent.</summary>
    private void Report(string response)
    {
        if (response.StartsWith("OK", StringComparison.OrdinalIgnoreCase)) { StatusText.Text = ""; return; }
        StatusText.Text = response.Length > 4 ? response[4..] : response;
    }

    private static readonly Regex NonDigit = new("[^0-9]", RegexOptions.Compiled);
    private void OnDigitsOnly(object sender, TextCompositionEventArgs e)
        => e.Handled = NonDigit.IsMatch(e.Text);

    private void OnDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void PositionTopRight()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 16;
        Top = wa.Top + 16;
    }
}
