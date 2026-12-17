namespace FlyPad.Core.Tests;

public class FileSyncTests
{
    [Fact]
    public void OwnWriteIsIgnored()
    {
        // The watcher's event for FlyPad's own write finds the bytes just written, which are the new baseline. Two arrays:
        // the file is read again.
        var baseline = "# Notes\r\nđã lưu\r\n"u8.ToArray();
        var written = "# Notes\r\nđã lưu\r\n"u8.ToArray();
        Assert.Equal(new FileSync.Decision.Ignore(), FileSync.Decide(baseline, new FileSync.Read.Bytes(written)));
    }

    [Fact]
    public void DifferentBytesReload()
    {
        var baseline = "hello\n"u8.ToArray();
        var changed = "hello\nhi\n"u8.ToArray();
        Assert.Equal(new FileSync.Decision.Reload("hello\nhi\n"), FileSync.Decide(baseline, new FileSync.Read.Bytes(changed)));
        // A file back after it went missing has no baseline: same bytes as before still reload.
        Assert.Equal(new FileSync.Decision.Reload("hello\n"), FileSync.Decide(null, new FileSync.Read.Bytes(baseline)));
    }

    [Fact]
    public void DeletedFileReportsMissing()
    {
        Assert.Equal(new FileSync.Decision.Missing(), FileSync.Decide("hello\n"u8.ToArray(), new FileSync.Read.NotFound()));
    }
}
