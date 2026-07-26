using System.Threading;
using System.Windows;

namespace Spellbreaker.Tray;

public partial class App : System.Windows.Application
{
    /// <summary>
    /// Held for the process lifetime; never released explicitly, since the OS drops it when
    /// the process dies — including a kill, which is exactly when the next instance must be
    /// able to take over.
    /// </summary>
    private static Mutex? _singleInstance;

    /// <summary>
    /// Refuse to start if a tray is already running. The service relaunches the tray when
    /// its heartbeat goes stale (it hosts the Explorer guard), and the logon Run key starts
    /// one too — without this, those two paths can race and stack up duplicate tray icons.
    /// Local, not Global: one tray per interactive session is the correct scope.
    ///
    /// <para>The window is created here rather than by <c>StartupUri</c> so that losing the
    /// mutex race exits without ever showing UI.</para>
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\Spellbreaker.Tray", out var isFirst);
        if (!isFirst)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        new MainWindow().Show();
    }
}
