using System.Globalization;
using System.Text;

namespace FlyPad.Linux;

/// <summary>
/// The structured log: one line per event on stderr (the journal of the app's systemd unit), <c>event key=value ...</c>.
/// Fields are numbers, ids, scheme names and byte counts, never user text (a document's text, a file name, a link).
/// </summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static void Event(string name, params (string Key, object? Value)[] fields)
    {
        var line = new StringBuilder(name);
        foreach (var (key, value) in fields)
            line.Append(' ').Append(key).Append('=').Append(Convert.ToString(value, CultureInfo.InvariantCulture));
        lock (Gate)
        {
            Console.Error.WriteLine(line.ToString());
            Console.Error.Flush();
        }
    }
}
