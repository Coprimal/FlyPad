namespace FlyPad.Linux.Services;

/// <summary>Work for the GLib main loop (the UI thread): posts from any thread, and one-shot timeouts.</summary>
internal static class Ui
{
    private const int PriorityDefaultIdle = 200;

    public static void Post(Action action) =>
        GLib.Functions.IdleAdd(PriorityDefaultIdle, () =>
        {
            Run(action, "ui action");
            return false;
        });

    /// <summary>Runs <paramref name="action"/> once after <paramref name="delay"/>; dispose the handle to cancel.</summary>
    public static IDisposable After(TimeSpan delay, Action action) => new Timeout(delay, action);

    private static void Run(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            Log.Event($"{what} failed", ("error", error.GetType().Name));
        }
    }

    private sealed class Timeout : IDisposable
    {
        private uint _source;

        public Timeout(TimeSpan delay, Action action)
        {
            _source = GLib.Functions.TimeoutAdd(0, (uint)Math.Max(1, delay.TotalMilliseconds), () =>
            {
                // The source ends with this return: a later Dispose must not remove it again.
                _source = 0;
                Run(action, "timer action");
                return false;
            });
        }

        public void Dispose()
        {
            if (_source == 0) return;
            GLib.Functions.SourceRemove(_source);
            _source = 0;
        }
    }
}
