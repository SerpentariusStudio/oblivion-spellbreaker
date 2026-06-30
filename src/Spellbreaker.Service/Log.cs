using Spellbreaker.Core;

namespace Spellbreaker.Service;

/// <summary>Tiny append-only file log shared by the service components.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        Console.WriteLine(line);
        try
        {
            lock (Gate)
            {
                Store.EnsureDataDir();
                File.AppendAllText(Constants.LogFile, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never take the enforcer down.
        }
    }
}
