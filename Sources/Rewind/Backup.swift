import AppKit
import CryptoKit

/// Settings → Saving → "Back up favourites": copies starred clips to another folder (a second drive, or one that Dropbox,
/// Google Drive and the like keep in sync). It only ever adds files there. (The Windows app's Backup.cs is the same.)
enum Backup {
    struct Problem: LocalizedError { let errorDescription: String? }
    static let unfinished = ".rewind-backup-"

    /// Copies one clip, unless its note says it's there already. Under a temporary name first, so a pulled drive can't
    /// leave half a clip that looks whole.
    static func copy(_ clip: URL, to folder: URL) throws {
        let fm = FileManager.default
        let note = SHA256.hash(data: Data(folder.standardizedFileURL.path.utf8)).prefix(8).map { String(format: "%02x", $0) }.joined()
        if ClipTags.get(clip, .backup) == note { return }
        // Never made here: with the drive unplugged, that would fill the main one instead.
        var isFolder: ObjCBool = false
        guard fm.fileExists(atPath: folder.path, isDirectory: &isFolder), isFolder.boolValue else {
            throw Problem(errorDescription: "\(folder.lastPathComponent) isn't there. Is its drive connected?")
        }
        guard !isSame(folder, clip.deletingLastPathComponent()) else { throw Problem(errorDescription: "That's the folder your clips are in.") }

        let name = clip.deletingPathExtension().lastPathComponent, ext = clip.pathExtension
        var dest = folder.appendingPathComponent(clip.lastPathComponent), n = 2
        while fm.fileExists(atPath: dest.path) {
            if fm.contentsEqual(atPath: clip.path, andPath: dest.path) { ClipTags.set(clip, .backup, note); return }
            dest = folder.appendingPathComponent("\(name) \(n).\(ext)"); n += 1
        }
        let tmp = folder.appendingPathComponent(unfinished + UUID().uuidString)
        do {
            try fm.copyItem(at: clip, to: tmp)
            let size = { (u: URL) in try fm.attributesOfItem(atPath: u.path)[.size] as? Int }
            guard try size(tmp) == size(clip) else { throw Problem(errorDescription: "The copy came out incomplete.") }
            try fm.moveItem(at: tmp, to: dest) // refuses to overwrite
        } catch {
            try? fm.removeItem(at: tmp)
            throw error
        }
        ClipTags.set(clip, .backup, note)
    }

    static func isSame(_ a: URL, _ b: URL) -> Bool {
        let id = { (u: URL) in try? u.resourceValues(forKeys: [.fileResourceIdentifierKey]).fileResourceIdentifier }
        guard let a = id(a), let b = id(b) else { return false }
        return a.isEqual(b)
    }

    @MainActor private static var running = false, again = false, told = false
    @MainActor private static var retry: Timer?

    /// Copies every favourite that isn't backed up yet. Waits while a game is in front, and tries again after a problem.
    @MainActor static func run() {
        let s = Settings.shared
        retry?.invalidate()
        guard s.backupFavorites, let folder = s.backupFolder else { return }
        guard !running else { again = true; return }
        running = true
        let dir = s.outputDirectory, busy = Controller.shared.router.recorder?.url, prefixes = s.appPrefixes
        Task {
            var problem: Error?, waiting = false
            let clips = await Task.detached(priority: .utility) {
                // Left by a drive pulled mid-copy.
                for f in (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? [] where f.lastPathComponent.hasPrefix(unfinished) {
                    try? FileManager.default.removeItem(at: f)
                }
                return ClipLibrary.recent(in: dir, excluding: busy, appPrefixes: prefixes, game: ClipLibrary.favoritesOnly, limit: .max).items
            }.value
            for clip in clips {
                if InputRecorder.isGameForLongReplay(NSWorkspace.shared.frontmostApplication, fullscreen: true) { waiting = true; break }
                do { try await Task.detached(priority: .utility) { try copy(clip.url, to: folder) }.value } catch { problem = error }
            }
            running = false
            if let problem {
                Log.error("backing up favourites", problem)
                if !told { Toast.show("Couldn't back up your favourites", "\(problem.localizedDescription) Rewind keeps trying.", icon: "externaldrive.fill.badge.exclamationmark", tint: .orange, duration: 8) }
                told = true
            } else if !waiting { told = false }
            if again { again = false; run() }
            else if waiting || problem != nil {
                retry = Timer.scheduledTimer(withTimeInterval: waiting ? 60 : 600, repeats: false) { _ in MainActor.assumeIsolated { run() } }
            }
        }
    }
}
