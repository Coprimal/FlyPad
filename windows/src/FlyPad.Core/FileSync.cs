// What an open real file's tab does after its file changed on disk. Pure: the caller reads the file and keeps the baseline.
namespace FlyPad.Core;

public static class FileSync
{
    /// <summary>The file as read again after a watcher event.</summary>
    public abstract record Read
    {
        private Read() { }

        /// <summary>Record equality compares the array reference, not the bytes.</summary>
        public sealed record Bytes(byte[] Data) : Read;

        public sealed record NotFound : Read;

        /// <summary>Over <see cref="TextFile.MaxBytes"/> (not read).</summary>
        public sealed record TooLarge : Read;

        public sealed record Unreadable : Read;
    }

    public abstract record Decision
    {
        private Decision() { }

        /// <summary>The disk holds the baseline: FlyPad's own write, or a change that left the bytes as they were.</summary>
        public sealed record Ignore : Decision;

        /// <summary>Someone else changed the file: the tab takes this text.</summary>
        public sealed record Reload(string Text) : Decision;

        /// <summary>The file is gone (deleted, or moved away): the tab keeps its text but is never written.</summary>
        public sealed record Missing : Decision;

        /// <summary>
        /// The new content cannot be edited (not UTF-8, too large, unreadable): the tab loses its editor and is never
        /// written, so the next autosave can never overwrite what the other app wrote.
        /// </summary>
        public sealed record Unavailable(UnavailableReason Reason) : Decision;
    }

    /// <param name="baseline">
    /// The bytes FlyPad last read or wrote for the tab; null when it has none (the file was missing or unavailable), so any
    /// readable content reloads.
    /// </param>
    /// <param name="read">The file as it is now.</param>
    public static Decision Decide(byte[]? baseline, Read read)
    {
        switch (read)
        {
            case Read.NotFound:
                return new Decision.Missing();
            case Read.TooLarge:
                return new Decision.Unavailable(UnavailableReason.TooLarge);
            case Read.Bytes(var data):
                // A null baseline is not an empty one: an empty file without a baseline reloads.
                if (baseline is not null && data.AsSpan().SequenceEqual(baseline)) return new Decision.Ignore();
                return TextFile.Decode(data) is { } text
                    ? new Decision.Reload(text)
                    : new Decision.Unavailable(UnavailableReason.NotUtf8);
            default:
                return new Decision.Unavailable(UnavailableReason.Unreadable);
        }
    }
}
