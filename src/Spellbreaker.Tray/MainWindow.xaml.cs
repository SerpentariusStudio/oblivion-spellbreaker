using System.ComponentModel;
using System.IO;
using System.Linq;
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
    private readonly DispatcherTimer _timer;
    private readonly WinForms.NotifyIcon _tray;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();
        PositionTopRight();
        _tray = CreateTrayIcon();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();

        // The Explorer guard has to run from the user's session; see GuardLoop. It keeps
        // running whether or not this window is visible, and is not stopped by TryExit —
        // the process going away is what the service's watchdog reacts to.
        GuardLoop.Start();
    }

    // ---- state reflection ----------------------------------------------------------

    private bool SessionActive()
    {
        var s = Store.LoadState();
        return s is { Active: true } && !s.Expired;
    }

    private void Refresh()
    {
        var state = Store.LoadState();
        if (state is { Active: true } && !state.Expired)
        {
            IdlePanel.Visibility = Visibility.Collapsed;
            LockedPanel.Visibility = Visibility.Visible;
            MinimizeButton.Visibility = Visibility.Visible;
            var text = FormatCountdown(state.Remaining);
            Countdown.Text = text;
            _tray.Text = $"Spellbreaker — locked {text}";
        }
        else
        {
            LockedPanel.Visibility = Visibility.Collapsed;
            MinimizeButton.Visibility = Visibility.Collapsed;
            IdlePanel.Visibility = Visibility.Visible;
            SchedInfo.Text = DescribeSchedule();
            RootsInfo.Text = DescribeRoots();
            _tray.Text = "Spellbreaker — idle";
        }
    }

    /// <summary>MM:SS for short sessions, H:MM:SS once a lock runs an hour or longer (e.g. a nightly window).</summary>
    private static string FormatCountdown(TimeSpan r) =>
        r.TotalHours >= 1
            ? $"{(int)r.TotalHours}:{r.Minutes:00}:{r.Seconds:00}"
            : $"{r.Minutes:00}:{r.Seconds:00}";

    /// <summary>Read-only view of the nightly schedule for the idle panel.</summary>
    private static string DescribeSchedule()
    {
        var sched = Store.LoadSchedule();
        var line = sched.Active.Enabled
            ? $"Nightly lock: {sched.Active.StartLocal:HH\\:mm}–{sched.Active.EndLocal:HH\\:mm}"
            : "Nightly lock: off";
        if (sched.HasPending)
            line += $"\n(change to '{sched.Pending}' at {sched.PendingEffectiveUtc!.Value.ToLocalTime():MMM d HH:mm})";
        return line;
    }

    /// <summary>Read-only view of the current whitelist for the idle panel.</summary>
    private static string DescribeRoots()
    {
        var config = Store.LoadConfig();
        var defaultName = Path.GetFileName(Config.DefaultAllowedRoot.TrimEnd('\\'));
        var extra = config.VsCodeAllowedRoots.FirstOrDefault(r =>
            !string.Equals(r, Config.DefaultAllowedRoot, StringComparison.OrdinalIgnoreCase));
        return extra is null
            ? $"Whitelist: {defaultName} only"
            : $"Whitelist: {defaultName} + {Path.GetFileName(extra.TrimEnd('\\'))}";
    }

    private void OnPickFolderClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "Pick an extra folder to allow in VS Code / Explorer",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return;

        var response = PipeClient.Send($"ROOT SET {dlg.SelectedPath}");
        StatusText.Text = response.StartsWith("OK", StringComparison.OrdinalIgnoreCase)
            ? ""
            : (response.Length > 4 ? response[4..] : response);
        Refresh();
    }

    // ---- start a session -----------------------------------------------------------

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "";

        // Deliberate entry: explicit, in-range typed number. No default, no clamping.
        if (!int.TryParse(MinutesBox.Text.Trim(), out var minutes))
        {
            StatusText.Text = "Type a number 1–10.";
            return;
        }
        if (minutes < Constants.MinSessionMinutes || minutes > Constants.MaxSessionMinutes)
        {
            StatusText.Text = $"Must be {Constants.MinSessionMinutes}–{Constants.MaxSessionMinutes}. No exceptions.";
            return;
        }

        var response = PipeClient.Send($"START {minutes}");
        if (response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
        {
            MinutesBox.Clear();
            Refresh();
        }
        else
        {
            StatusText.Text = response.Length > 4 ? response[4..] : response;
        }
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
