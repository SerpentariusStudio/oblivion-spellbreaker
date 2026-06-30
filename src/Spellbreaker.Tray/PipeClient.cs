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
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", Constants.ControlPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(timeoutMs);

            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8);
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
    }
}
