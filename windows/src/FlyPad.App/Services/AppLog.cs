// The app's log: one file a day in %APPDATA%\FlyPad\Logs, written off the UI thread.
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;

namespace FlyPad.Services;

internal static class AppLog
{
    private static readonly Channel<string> Lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    static AppLog() => _ = Task.Run(WriteLinesAsync);

    /// <summary>Queues one line; the writer adds the time. Never blocks and never throws.</summary>
    public static void Info(string line) =>
        Lines.Writer.TryWrite($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {line}");

    /// <summary>A line written by Debug builds only (timings, details).</summary>
    [Conditional("DEBUG")]
    public static void Detail(string line) => Info(line);

    private static async Task WriteLinesAsync()
    {
        await foreach (string line in Lines.Reader.ReadAllAsync())
        {
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDirectory);
                string file = Path.Combine(AppPaths.LogsDirectory,
                    $"flypad-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
                await File.AppendAllTextAsync(file, line + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Logging never stops the app.
            }
        }
    }
}
