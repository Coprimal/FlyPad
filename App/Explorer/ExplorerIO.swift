// The Explorer sidebar's disk work: listing folders, New File / New Folder, copy and trash. Rename and move are not
// here: they go through `TabStore.relocate`, which re-paths the tabs.
import Foundation
import os

/// Runs the Explorer's disk work on one serial queue off the main thread; every completion comes back on the main
/// queue. Holds no state besides the queue, hence plain `Sendable`. Nothing here ever replaces an existing entry.
final class ExplorerIO: Sendable {
    enum Failure: Error, Equatable, Sendable {
        /// The folder, source or parent is not there.
        case missing
        /// New File / New Folder: an entry of that name exists already.
        case exists
        /// The name is not a plain single path component (`ExplorerPaths.validName` would change or refuse it).
        case invalidName
        /// `ExplorerPaths.copyCheck` refused the copy.
        case refused(ExplorerPaths.Refusal)
        /// Any other error (unreadable, permissions, disk full…).
        case failed
    }

    private let queue = DispatchQueue(label: "com.math2it.flypad.explorer", qos: .userInitiated)

    /// `folder`'s entries, dotfiles included (`FileTree.merge` hides and sorts). A symlink to a folder counts as a
    /// folder (it can be expanded, as in Finder and VS Code); a broken symlink is a file.
    func list(_ folder: String, done: @escaping @MainActor @Sendable (Result<[FileTree.Entry], Failure>) -> Void) {
        queue.async {
            let result: Result<[FileTree.Entry], Failure>
            do {
                result = .success(try Self.entries(of: folder))
            } catch {
                Log.io.error("list failed path=\(folder, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                result = .failure(Self.failure(error))
            }
            Self.report(result, done)
        }
    }

    /// Creates the empty file `name` in `folder` (`O_CREAT | O_EXCL`: an existing name fails, never truncated). Done
    /// with the new path.
    func createFile(named name: String, in folder: String,
                    done: @escaping @MainActor @Sendable (Result<String, Failure>) -> Void) {
        queue.async {
            let result: Result<String, Failure>
            if let path = Self.childPath(folder, name) {
                let fd = open(path, O_CREAT | O_EXCL | O_WRONLY | O_CLOEXEC, 0o666)
                if fd >= 0 {
                    close(fd)
                    Log.io.notice("created file path=\(path, privacy: .public)")
                    result = .success(path)
                } else {
                    let code = errno
                    Log.io.error("create file failed path=\(path, privacy: .public) errno=\(code, privacy: .public)")
                    result = .failure(code == EEXIST ? .exists : code == ENOENT ? .missing : .failed)
                }
            } else {
                result = .failure(.invalidName)
            }
            Self.report(result, done)
        }
    }

    /// Creates the folder `name` in `folder` (no intermediate folders; an existing name fails). Done with the new path.
    func createFolder(named name: String, in folder: String,
                      done: @escaping @MainActor @Sendable (Result<String, Failure>) -> Void) {
        queue.async {
            let result: Result<String, Failure>
            if let path = Self.childPath(folder, name) {
                do {
                    try FileManager.default.createDirectory(atPath: path, withIntermediateDirectories: false)
                    Log.io.notice("created folder path=\(path, privacy: .public)")
                    result = .success(path)
                } catch {
                    Log.io.error(
                        "create folder failed path=\(path, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                    result = .failure(Self.failure(error))
                }
            } else {
                result = .failure(.invalidName)
            }
            Self.report(result, done)
        }
    }

    /// Copies `source` (a folder recursively) into `targetFolder` under `root`, after `ExplorerPaths.copyCheck`. Keeps
    /// the name when it is free in the target (compared ignoring case), else takes `ExplorerPaths.copyName`; never
    /// overwrites. Done with the new path.
    func copy(_ source: String, into targetFolder: String, root: String,
              done: @escaping @MainActor @Sendable (Result<String, Failure>) -> Void) {
        queue.async {
            let result: Result<String, Failure>
            if let refusal = ExplorerPaths.copyCheck(source: source, targetFolder: targetFolder, root: root) {
                Log.io.notice(
                    "copy refused from=\(source, privacy: .public) to=\(targetFolder, privacy: .public) reason=\(String(describing: refusal), privacy: .public)")
                result = .failure(.refused(refusal))
            } else {
                result = Self.copy(source, into: targetFolder)
            }
            Self.report(result, done)
        }
    }

    /// Moves `path` to the Trash. `done(true)` once trashed.
    func trash(_ path: String, done: @escaping @MainActor @Sendable (Bool) -> Void) {
        queue.async {
            let ok: Bool
            do {
                try FileManager.default.trashItem(at: URL(fileURLWithPath: path), resultingItemURL: nil)
                Log.io.notice("trashed path=\(path, privacy: .public)")
                ok = true
            } catch {
                Log.io.error("trash failed path=\(path, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
                ok = false
            }
            Self.report(ok, done)
        }
    }

    // MARK: - Helpers

    private static func entries(of folder: String) throws -> [FileTree.Entry] {
        let keys: [URLResourceKey] = [.isDirectoryKey, .isSymbolicLinkKey]
        let urls = try FileManager.default.contentsOfDirectory(at: URL(fileURLWithPath: folder, isDirectory: true),
                                                               includingPropertiesForKeys: keys)
        return urls.map { url in
            let values = try? url.resourceValues(forKeys: Set(keys))
            var isDirectory = values?.isDirectory ?? false
            if values?.isSymbolicLink == true { isDirectory = Self.isFolder(url.path) }
            return FileTree.Entry(name: url.lastPathComponent, isDirectory: isDirectory)
        }
    }

    private static func copy(_ source: String, into targetFolder: String) -> Result<String, Failure> {
        let manager = FileManager.default
        var sourceIsDirectory: ObjCBool = false
        guard manager.fileExists(atPath: source, isDirectory: &sourceIsDirectory) else {
            Log.io.error("copy failed from=\(source, privacy: .public) reason=missing")
            return .failure(.missing)
        }
        do {
            let taken = Set(try manager.contentsOfDirectory(atPath: targetFolder))
            let name = (source as NSString).lastPathComponent
            let free = !taken.contains { $0.lowercased() == name.lowercased() }
            let newName = free ? name : ExplorerPaths.copyName(name, taken: taken,
                                                               isDirectory: sourceIsDirectory.boolValue)
            let target = (targetFolder as NSString).appendingPathComponent(newName)
            // Fails when `target` exists (a race with another app): never overwrites.
            try manager.copyItem(atPath: source, toPath: target)
            Log.io.notice("copied from=\(source, privacy: .public) to=\(target, privacy: .public)")
            return .success(target)
        } catch {
            Log.io.error(
                "copy failed from=\(source, privacy: .public) to=\(targetFolder, privacy: .public) reason=\(Self.describe(error), privacy: .public)")
            return .failure(failure(error))
        }
    }

    /// `name` inside `folder`, or nil when `name` is not a plain single path component.
    private static func childPath(_ folder: String, _ name: String) -> String? {
        guard ExplorerPaths.validName(name) == name else {
            Log.io.error("create refused folder=\(folder, privacy: .public) reason=invalidName")
            return nil
        }
        return (folder as NSString).appendingPathComponent(name)
    }

    /// `stat` follows symlinks.
    private static func isFolder(_ path: String) -> Bool {
        var info = stat()
        return stat(path, &info) == 0 && info.st_mode & S_IFMT == S_IFDIR
    }

    private static func failure(_ error: Error) -> Failure {
        let error = error as NSError
        if error.domain == NSCocoaErrorDomain {
            switch error.code {
            case NSFileNoSuchFileError, NSFileReadNoSuchFileError: return .missing
            case NSFileWriteFileExistsError: return .exists
            default: break
            }
        }
        if error.domain == NSPOSIXErrorDomain {
            switch Int32(error.code) {
            case ENOENT: return .missing
            case EEXIST: return .exists
            default: break
            }
        }
        return .failed
    }

    /// A short reason for the log (no user text: errors carry paths and codes only).
    private static func describe(_ error: Error) -> String {
        let error = error as NSError
        return "\(error.domain)#\(error.code)"
    }

    private static func report<T: Sendable>(_ value: T, _ done: @escaping @MainActor @Sendable (T) -> Void) {
        DispatchQueue.main.async { MainActor.assumeIsolated { done(value) } }
    }
}
