using System.IO;
using System.IO.Pipes;
using System.Text;
using Spellbreaker.Core;

namespace Spellbreaker.Tray;

/// <summary>Thin client for the service's control pipe.</summary>
internal static class PipeClient
{
    public static string Send(string command, int timeoutMs = 2000)
    {
        NamedPipeClientStream? pipe = null;
        StreamWriter? writer = null;
        StreamReader? reader = null;
        try
        {
            pipe = new NamedPipeClientStream(
                ".", Constants.ControlPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);

            writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            reader = new StreamReader(pipe, Encoding.UTF8);
            writer.WriteLine(command);
            return reader.ReadLine() ?? "ERR No response.";
        }
        catch (TimeoutException)
        {
            return "ERR Service not reachable (is the Spellbreaker service running?).";
        }
        catch (Exception ex)
        {
            return "ERR " + ex.Message;
        }
        finally
        {
            // The service closes its end right after replying, which can race with our own
            // disposal here. That race must not turn an already-successful response above
            // into an error, so dispose defensively rather than via `using`.
            try { reader?.Dispose(); } catch { /* already closed */ }
            try { writer?.Dispose(); } catch { /* already closed */ }
            try { pipe?.Dispose(); } catch { /* already closed */ }
        }
    }
}
