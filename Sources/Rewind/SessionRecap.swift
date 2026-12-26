import SwiftUI

/// Everything saved while a game was open, shown when it closes.
struct Recap: Equatable { let game: String; let clips: [ClipItem] }

/// Settings → Add-ons → Session recap: the clips from the game you just closed, to keep or delete.
struct RecapView: View {
    let recap: Recap
    let done: () -> Void
    @ObservedObject private var lib = ClipLibrary.shared
    @State private var out: Set<URL> = []

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 4) {
                    Text("\(recap.game) session").font(.system(size: 22, weight: .bold))
                    Text("You saved \(recap.clips.count) clip\(recap.clips.count == 1 ? "" : "s"). Untick the ones you don't want.")
                        .font(.system(size: 13)).foregroundStyle(Theme.muted)
                }
                Spacer()
                CircleButton(icon: "xmark", action: done).help("Keep them all (Esc)")
            }
            .padding(20)
            ScrollView {
                LazyVStack(spacing: 0) { ForEach(recap.clips) { row($0) } }.padding(.horizontal, 20)
            }
            .frame(maxHeight: 420).fixedSize(horizontal: false, vertical: recap.clips.count <= 6)
            HStack {
                Spacer()
                Button {
                    let bad = recap.clips.filter { out.contains($0.url) }
                    done()
                    if !bad.isEmpty { lib.trash(bad) }
                } label: {
                    Text(out.isEmpty ? "Keep all" : "Delete \(out.count), keep \(recap.clips.count - out.count)")
                        .font(.system(size: 13, weight: .semibold)).padding(.horizontal, 16).padding(.vertical, 8)
                        .background(RoundedRectangle(cornerRadius: 8).fill(out.isEmpty ? Theme.accent.opacity(0.3) : Theme.record.opacity(0.35)))
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
            .padding(20)
        }
        .frame(width: 560)
        .background(RoundedRectangle(cornerRadius: 16).fill(Color(hex: 0x1A1A19)))
        .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(Theme.line))
        .task { for c in recap.clips { await lib.ensureLoaded(c) } }
    }

    private func row(_ c: ClipItem) -> some View {
        let keep = !out.contains(c.url)
        return HStack(spacing: 14) {
            Button { if keep { out.insert(c.url) } else { out.remove(c.url) } } label: {
                Image(systemName: keep ? "checkmark.circle.fill" : "circle").font(.system(size: 18))
                    .foregroundStyle(keep ? Theme.accent : Theme.muted).contentShape(Rectangle())
            }
            .buttonStyle(.plain).help(keep ? "Keeping it" : "Deleting it").accessibilityLabel("Keep \(c.displayName)")
            Button { done(); ClipPreview.shared.open(c) } label: {
                HStack(spacing: 14) {
                    ZStack {
                        Color.white.opacity(0.06)
                        if let t = lib.thumbs[c.url] { Image(nsImage: t).resizable().aspectRatio(contentMode: .fill) }
                    }
                    .frame(width: 96, height: 54).clipped().cornerRadius(6)
                    VStack(alignment: .leading, spacing: 3) {
                        Text(c.displayName).font(.system(size: 14, weight: .semibold)).lineLimit(1).strikethrough(!keep)
                        Text(lib.details(c)).font(.system(size: 12)).foregroundStyle(Theme.muted).lineLimit(1)
                    }
                    Spacer(minLength: 0)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain).help("Watch it")
            StarButton(item: c, size: 14)
        }
        .padding(.vertical, 8).opacity(keep ? 1 : 0.5)
    }
}
