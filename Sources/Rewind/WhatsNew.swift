import SwiftUI

/// What changed since the version used before, from the CHANGELOG.md inside the app. The overlay shows it the first
/// time it opens after an update.
struct ReleaseNotes: Equatable { let version: String; let lines: [String] }

enum WhatsNew {
    @MainActor static func pending() -> [ReleaseNotes] {
        guard let url = Bundle.main.url(forResource: "CHANGELOG", withExtension: "md"),
              let text = try? String(contentsOf: url, encoding: .utf8) else { return [] }
        return notes(in: text, after: Settings.shared.notesSeen, upTo: Updater.shared.currentVersion, skip: "Windows: ", strip: "Mac: ")
    }

    /// The versions after `seen` (nil: only `current`), newest first, without the lines for the other system.
    static func notes(in changelog: String, after seen: String?, upTo current: String, skip: String, strip: String) -> [ReleaseNotes] {
        changelog.replacingOccurrences(of: "\r", with: "").components(separatedBy: "\n## ").dropFirst().compactMap { section in
            let rows = section.components(separatedBy: "\n")
            let version = String(rows[0].prefix { $0 != " " })
            guard version.first?.isNumber == true, !Updater.isNewer(version, than: current),
                  seen.map({ Updater.isNewer(version, than: $0) }) ?? (version == current) else { return nil }
            let lines = rows.filter { $0.hasPrefix("- ") }.map { String($0.dropFirst(2)) }.filter { !$0.hasPrefix(skip) }
                .map { line in
                    guard line.hasPrefix(strip) else { return line }
                    let rest = line.dropFirst(strip.count)
                    return rest.prefix(1).uppercased() + rest.dropFirst()
                }
            return lines.isEmpty ? nil : ReleaseNotes(version: version, lines: lines)
        }
    }
}

struct WhatsNewView: View {
    let notes: [ReleaseNotes]
    let done: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top) {
                Text("What's new in Rewind \(notes.first?.version ?? "")").font(.system(size: 22, weight: .bold))
                Spacer()
                CircleButton(icon: "xmark", action: done).help("Close (Esc)")
            }
            .padding(20)
            ViewThatFits(in: .vertical) {
                list
                ScrollView { list }.scrollIndicatorsFlash(onAppear: true) // or it looks like that's all
            }
            .frame(maxHeight: 420)
            HStack {
                Spacer()
                Button(action: done) {
                    Text("Got it").font(.system(size: 13, weight: .semibold)).padding(.horizontal, 16).padding(.vertical, 8)
                        .background(RoundedRectangle(cornerRadius: 8).fill(Theme.accent.opacity(0.3)))
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
            .padding(20)
        }
        .frame(width: 560)
        .background(RoundedRectangle(cornerRadius: 16).fill(Color(hex: 0x1A1A19)))
        .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(Theme.line))
    }

    private var list: some View {
        VStack(alignment: .leading, spacing: 10) {
            ForEach(notes, id: \.version) { release in
                if notes.count > 1 {
                    Text(release.version).font(.system(size: 13, weight: .semibold)).foregroundStyle(Theme.muted)
                        .padding(.top, release == notes.first ? 0 : 10)
                }
                ForEach(release.lines, id: \.self) { line in
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Text("•").foregroundStyle(Theme.accent)
                        Text((try? AttributedString(markdown: line)) ?? AttributedString(line)).fixedSize(horizontal: false, vertical: true)
                    }
                    .font(.system(size: 14))
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 20)
    }
}
