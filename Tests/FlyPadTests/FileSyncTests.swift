import Foundation
import Testing

@Suite struct FileSyncTests {
    @Test func ownWriteIsIgnored() {
        // The watcher's event for FlyPad's own write finds the bytes just written, which are the new baseline.
        let written = Data("# Notes\r\nđã lưu\r\n".utf8)
        #expect(FileSync.decide(baseline: written, read: .bytes(written)) == .ignore)
    }

    @Test func differentBytesReload() {
        let baseline = Data("hello\n".utf8)
        let changed = Data("hello\nhi\n".utf8)
        #expect(FileSync.decide(baseline: baseline, read: .bytes(changed)) == .reload("hello\nhi\n"))
        // A file back after it went missing has no baseline: same bytes as before still reload.
        #expect(FileSync.decide(baseline: nil, read: .bytes(baseline)) == .reload("hello\n"))
    }

    @Test func deletedFileReportsMissing() {
        #expect(FileSync.decide(baseline: Data("hello\n".utf8), read: .notFound) == .missing)
    }
}
