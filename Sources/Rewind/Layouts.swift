import AppKit
import SwiftUI

// The Console, Sidebar and Text overlay layouts. Classic and Split live in Overlay.swift.

// MARK: - Shared pieces

/// What's being captured, as short lines: "Display 1", "2048×1280 · 120 fps", "HEVC · 33 Mbps".
@MainActor
private func captureLines() -> [String] {
    let c = Controller.shared, s = Settings.shared
    guard c.isCapturing, !c.captureInfo.isEmpty else { return ["Not capturing"] }
    let parts = c.captureInfo.components(separatedBy: " · ")
    var lines = [parts[0]]
    var i = 1
    while i < parts.count { lines.append(parts[i..<min(i + 2, parts.count)].joined(separator: " · ")); i += 2 }
    lines.append(s.systemAudio ? (s.microphone ? "System audio + mic" : "System audio") : (s.microphone ? "Microphone" : "No sound"))
    return lines
}

/// Plain text that acts as a button: brighter on hover.
private struct TextButton: View {
    let title: String
    var color: Color
    var underline = false
    let action: () -> Void
    @State private var hover = false

    var body: some View {
        Button(action: action) {
            Text(title).underline(underline, color: color.opacity(0.5))
                .foregroundStyle(color.opacity(hover ? 1 : 0.78))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// The selected clip, or a hint when there are none.
private struct Media: View {
    let item: ClipItem?
    let empty: Color
    @ObservedObject private var preview = ClipPreview.shared

    var body: some View {
        ZStack {
            Color.black
            if let item {
                if item.isVideo {
                    MarkedPlayer()
                } else if let image = NSImage(contentsOf: item.url) {
                    Image(nsImage: image).resizable().interpolation(.high).aspectRatio(contentMode: .fit)
                }
            } else {
                Text("Clips and screenshots you save show up here.").font(.system(size: 13)).foregroundStyle(empty)
            }
        }
    }
}

/// A settings tab's pages, one under the other.
private struct TabPages: View {
    let tab: SettingsTab

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(tab.pages) { page in
                if tab.pages.count > 1 { SettingsGroupTitle(title: page.title) }
                SettingsPageView(page: page)
            }
        }
    }
}

private extension Hotkey {
    @MainActor var shown: String? { Theme.showHotkeys && isSet ? display : nil }
}

// MARK: - Console

/// One solid panel: actions and capture details on the left; the clip, its details and a filmstrip on the right.
struct ConsoleLayout: View {
    let close: () -> Void
    @ObservedObject private var c = Controller.shared
    @ObservedObject private var s = Settings.shared
    @ObservedObject private var lib = ClipLibrary.shared
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var state = OverlayState.shared
    @ObservedObject private var sharer = ClipSharer.shared
    @ObservedObject private var addons = AddonStore.shared

    static let bg = Color(hex: 0x0F100F), line = Color(hex: 0x2A2B29), faint = Color(hex: 0x1F201E)
    static let dim = Color(hex: 0x7D7E79), soft = Color(hex: 0xB5B6B1)
    private let sideWidth: CGFloat = 270, thumb = CGSize(width: 150, height: 94)

    private var screen: CGSize { NSScreen.main?.frame.size ?? CGSize(width: 1440, height: 900) }

    var body: some View {
        let width = min(1200, screen.width - 100), height = min(740, screen.height - 110)
        HStack(spacing: 0) {
            if let page = state.settings {
                settingsSide(page).frame(width: sideWidth)
                Rectangle().fill(Self.line).frame(width: 1)
                settingsMain(page)
            } else {
                TimelineView(.periodic(from: .now, by: 1)) { _ in side }.frame(width: sideWidth)
                Rectangle().fill(Self.line).frame(width: 1)
                main(width: width - sideWidth - 1)
            }
        }
        .frame(width: width, height: height)
        .background(Self.bg.opacity(0.97))
        .clipShape(RoundedRectangle(cornerRadius: 6))
        .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(Self.line))
        .shadow(color: .black.opacity(0.45), radius: 30, y: 12)
        .onAppear(perform: preview.selectNewestIfNeeded)
        .onChange(of: lib.items) { preview.selectNewestIfNeeded() }
    }

    private var hr: some View { Rectangle().fill(Self.line).frame(height: 1) }

    private var side: some View {
        VStack(spacing: 0) {
            HStack {
                Text(Theme.brand).font(.system(size: 15, weight: .semibold))
                Spacer()
                if let k = s.hotkey(.toggleOverlay).shown { Text(k).font(.system(size: 12, design: .monospaced)).foregroundStyle(Self.dim) }
            }
            .padding(.horizontal, 18).frame(height: 52)
            hr
            ConsoleRow(title: c.replayActive ? "Save replay" : Theme.replayTitle,
                       sub: c.replayActive ? "● \(formatDuration(c.bufferedSeconds)) buffered" : "Off · click to turn on",
                       subColor: c.replayActive ? Theme.accent : Self.dim,
                       hoverSub: c.replayActive ? "Right-click to turn off" : nil,
                       key: (c.replayActive ? s.hotkey(.saveReplay) : s.hotkey(.toggleReplay)).shown,
                       on: c.replayActive, tint: Theme.accent,
                       action: { c.replayActive ? c.saveReplay() : c.startReplay() }, right: { c.toggleReplay() })
            if !c.longerSaves().isEmpty {
                SaveMoreMenu().font(.system(size: 13)).foregroundStyle(Self.soft)
                    .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 18).padding(.vertical, 10)
                    .overlay(alignment: .bottom) { Rectangle().fill(Self.faint).frame(height: 1) }
            }
            ConsoleRow(title: c.recording ? "Stop recording" : Theme.recordTitle,
                       sub: c.recording ? "● \(formatDuration(Date().timeIntervalSince(c.recordingStart ?? Date())))" : "Not recording",
                       subColor: c.recording ? Theme.record : Self.dim,
                       key: s.hotkey(.toggleRecording).shown, on: c.recording, tint: Theme.record,
                       action: { c.toggleRecording() }, right: { c.toggleRecording() })
            ConsoleRow(title: Theme.screenshotTitle, sub: nil, subColor: Self.dim, key: s.hotkey(.screenshot).shown,
                       on: false, tint: Theme.accent, flashOnTap: true,
                       action: { c.screenshot() }, right: { c.screenshot() })
            Spacer(minLength: 0)
            hr
            VStack(alignment: .leading, spacing: 6) {
                ForEach(captureLines(), id: \.self) { Text($0) }
            }
            .font(.system(size: 12, design: .monospaced)).foregroundStyle(Self.dim).lineLimit(1)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 18).padding(.vertical, 14)
            hr
            HStack(spacing: 0) {
                TextButton(title: Theme.folderLabel, color: .white) { close(); c.openClipsFolder() }
                    .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 18)
                Rectangle().fill(Self.line).frame(width: 1)
                TextButton(title: Theme.settingsLabel, color: .white) { state.settings = .video }
                    .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 18)
            }
            .font(.system(size: 13)).frame(height: 42)
        }
    }

    private func main(width: CGFloat) -> some View {
        let item = preview.item
        let busy = preview.isTrimming || preview.isSavingTrim
        return VStack(spacing: 0) {
            HStack(spacing: 20) {
                if let item {
                    ClipTitle(item: item, font: .system(size: 15)).layoutPriority(1)
                    StarButton(item: item)
                    Text(lib.details(item)).font(.system(size: 12, design: .monospaced)).foregroundStyle(Self.dim).lineLimit(1)
                } else {
                    Text("Recent clips").font(.system(size: 15))
                }
                Spacer(minLength: 10)
                HStack(spacing: 20) {
                    if let item {
                        if item.isVideo {
                            TextButton(title: preview.isSavingTrim ? "Saving…" : "Trim", color: Self.soft) { preview.beginTrim() }
                                .disabled(busy).opacity(busy ? 0.4 : 1)
                        }
                        TextButton(title: sharer.buttonTitle(for: item.url), color: Self.soft) { sharer.copy(item.url) }
                        if item.isVideo {
                            ForEach(addons.clipAddons) { a in
                                TextButton(title: addons.title(a, for: item.url), color: Self.soft) { addons.run(a, on: item.url) }.help(a.description)
                            }
                        }
                        if item.isVideo {
                            TextButton(title: "Save frame", color: Self.soft) { preview.saveFrame() }.help("Save this frame as a picture")
                        }
                        TextButton(title: "Rename", color: Self.soft) { preview.beginRename() }
                        TextButton(title: "Show in Finder", color: Self.soft) { let url = item.url; close(); reveal(url) }
                        TextButton(title: "Delete", color: Self.soft) { preview.close(); lib.trash(item) }
                    }
                    Button(action: close) { Image(systemName: "xmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Self.dim) }
                        .buttonStyle(.plain).help("Close (Esc)")
                }
                .font(.system(size: 13)).fixedSize()
            }
            .padding(.horizontal, 18).frame(height: 52)
            hr
            if let item, lib.twins[item.url] != nil {
                TwinLink(item: item).font(.system(size: 12)).foregroundStyle(Self.soft)
                    .frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 18).padding(.top, 10).padding(.bottom, -8)
            }
            Media(item: item, empty: Self.dim).padding([.horizontal, .top], 18)
            if item?.isVideo == true, preview.isTrimming || preview.convertProgress != nil {
                SaveAsRow().padding(.horizontal, 18).padding(.top, 10).padding(.bottom, 14)
            } else {
                strip(width: width - 36).padding(18)
            }
        }
    }

    // MARK: Settings

    private func settingsSide(_ page: SettingsPage) -> some View {
        VStack(spacing: 0) {
            HStack {
                TextButton(title: "← Clips", color: Self.soft) { state.settings = nil }.font(.system(size: 13)).help("Back (Esc)")
                Spacer()
                Text(Theme.settingsLabel).font(.system(size: 15, weight: .semibold))
            }
            .padding(.horizontal, 18).frame(height: 52)
            hr
            VStack(spacing: 0) {
                ForEach(SettingsPage.allCases) { p in
                    NavItem(title: p.title, detail: p.summary, on: p == page, st: .console, bar: true) { state.settings = p }
                }
            }
            .padding(.top, 6)
            Spacer(minLength: 0)
            hr
            VStack(alignment: .leading, spacing: 6) {
                ForEach(captureLines(), id: \.self) { Text($0) }
            }
            .font(.system(size: 12, design: .monospaced)).foregroundStyle(Self.dim).lineLimit(1)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 18).padding(.vertical, 14)
        }
    }

    private func settingsMain(_ page: SettingsPage) -> some View {
        VStack(spacing: 0) {
            HStack {
                Text(page.title).font(.system(size: 15))
                Spacer()
                Button(action: close) { Image(systemName: "xmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Self.dim) }
                    .buttonStyle(.plain).help("Close")
            }
            .padding(.horizontal, 24).frame(height: 52)
            hr
            ScrollView {
                SettingsPageView(page: page).padding(.horizontal, 24).padding(.vertical, 6)
            }
            .id(page)
            hr
            HStack {
                Text("Esc to go back · changes save straight away").font(.system(size: 12)).foregroundStyle(Self.dim)
                Spacer()
            }
            .padding(.horizontal, 24).frame(height: 40)
        }
        .environment(\.settingsStyle, .console)
    }

    private func strip(width: CGFloat) -> some View {
        let fits = max(1, Int((width + 2) / (thumb.width + 2)))
        return VStack(alignment: .leading, spacing: 8) {
            GameFilter().environment(\.squareChrome, true)
            HStack(alignment: .top, spacing: 2) {
                ForEach(lib.items.prefix(fits)) { item in
                    ConsoleThumb(item: item, size: thumb, selected: item == preview.item)
                }
                Spacer(minLength: 0)
            }
            .frame(height: thumb.height + 18, alignment: .top)
        }
    }
}

private struct ConsoleRow: View {
    let title: String
    let sub: String?
    let subColor: Color
    var hoverSub: String? = nil
    let key: String?
    let on: Bool
    let tint: Color
    var flashOnTap = false
    let action: () -> Void
    let right: () -> Void
    @State private var hover = false
    @State private var flash = false

    var body: some View {
        HStack(alignment: .center) {
            VStack(alignment: .leading, spacing: 5) {
                Text(title).font(.system(size: 15))
                if let sub {
                    Text(hover ? (hoverSub ?? sub) : sub).font(.system(size: 12, design: .monospaced)).foregroundStyle(subColor)
                }
            }
            Spacer(minLength: 8)
            if let key { Text(key).font(.system(size: 12, design: .monospaced)).foregroundStyle(ConsoleLayout.dim) }
        }
        .padding(.horizontal, 18).padding(.vertical, 16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(on ? Color.white.opacity(0.035) : Color.white.opacity(hover ? 0.03 : 0))
        .overlay(alignment: .leading) { if on { Rectangle().fill(tint).frame(width: 2) } }
        .overlay(alignment: .bottom) { Rectangle().fill(ConsoleLayout.faint).frame(height: 1) }
        .overlay(Color.white.opacity(flash ? 0.14 : 0).allowsHitTesting(false))
        .overlay(ClickCatcher(onHover: { h in withAnimation(.easeOut(duration: 0.12)) { hover = h } }, onPress: { _ in },
                              onLeft: { fire(action) }, onRight: { fire(right) }))
    }

    private func fire(_ f: () -> Void) {
        if flashOnTap { flash = true; withAnimation(.easeOut(duration: 0.35)) { flash = false } }
        f()
    }
}

private struct ConsoleThumb: View {
    let item: ClipItem
    let size: CGSize
    let selected: Bool
    @ObservedObject private var lib = ClipLibrary.shared
    @State private var hover = false

    var body: some View {
        Button { ClipPreview.shared.open(item) } label: {
            VStack(alignment: .leading, spacing: 5) {
                ZStack(alignment: .bottomTrailing) {
                    Color.white.opacity(0.05)
                    if let t = lib.thumbs[item.url] {
                        Image(nsImage: t).resizable().aspectRatio(contentMode: .fill).frame(width: size.width, height: size.height).clipped()
                    }
                    Text(item.isVideo ? lib.durations[item.url].map(formatDuration) ?? "" : (lib.codecs[item.url] ?? "PNG"))
                        .font(.system(size: 11, design: .monospaced)).foregroundStyle(.white)
                        .padding(.horizontal, 4).padding(.vertical, 1)
                        .background(Color.black.opacity(0.75)).padding(4)
                }
                .frame(width: size.width, height: size.height)
                .overlay(Rectangle().strokeBorder(selected ? Theme.accent : Color.white.opacity(hover ? 0.35 : 0), lineWidth: 2))
                .overlay(alignment: .topTrailing) { FavoriteBadge(url: item.url) }
                Text(timeAgo(item.date)).font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(selected ? .white : ConsoleLayout.dim)
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .overlay(DragOut(url: item.url) { ClipPreview.shared.open(item) })
        .onHover { hover = $0 }
        .help(item.url.lastPathComponent)
    }
}

// MARK: - Sidebar

/// A full-height panel that slides in from the right edge, in light or dark (Settings → Overlay → Appearance).
struct SidebarLayout: View {
    let close: () -> Void
    @ObservedObject private var c = Controller.shared
    @ObservedObject private var s = Settings.shared
    @ObservedObject private var lib = ClipLibrary.shared
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var state = OverlayState.shared
    @ObservedObject private var sharer = ClipSharer.shared
    @ObservedObject private var addons = AddonStore.shared

    fileprivate struct Palette {
        let bg, text, muted, line, rowLine, wash: Color
        static let light = Palette(bg: Color(hex: 0xF3F1EC), text: Color(hex: 0x1B1B19), muted: Color(hex: 0x6B6A64),
                                   line: Color(hex: 0xD9D6CE), rowLine: Color(hex: 0xE2DFD8), wash: .black)
        static let dark = Palette(bg: Color(hex: 0x171716), text: Color(hex: 0xECEBE7), muted: Color(hex: 0x8E8D88),
                                  line: Color(hex: 0x2E2D2A), rowLine: Color(hex: 0x252422), wash: .white)
    }

    private let pad: CGFloat = 30
    /// Settings → Overlay → Player size sets the player's width; the panel is that plus its margins, at least
    /// the old 470 and at most 60% of the screen.
    private var width: CGFloat {
        let screen = NSScreen.main?.frame.width ?? 1440
        return min(max(CGFloat(s.playerSize) + pad * 2, 470), max(screen * 0.6, 470))
    }

    var body: some View {
        let scheme = s.overlayAppearance.colorScheme
        let p = scheme == .dark ? Palette.dark : Palette.light
        HStack(spacing: 0) {
            Spacer(minLength: 0).allowsHitTesting(false)
            panel(p)
                .frame(width: width)
                .clipped()
                .frame(maxHeight: .infinity)
                // The shadow is the panel's own: on the whole view it would also fall behind everything in a scroll
                // view (the Earlier and View all thumbnails).
                .background(Rectangle().fill(p.bg).shadow(color: .black.opacity(0.35), radius: 30))
                .overlay(alignment: .leading) { Rectangle().fill(p.line).frame(width: 1) }
                .environment(\.colorScheme, scheme)
                .foregroundStyle(p.text)
                .offset(x: state.open ? 0 : width + 40)
        }
        .ignoresSafeArea()
        .onAppear(perform: preview.selectNewestIfNeeded)
        .onChange(of: lib.items) { preview.selectNewestIfNeeded() }
        .onDisappear { lib.showAll = false }
    }

    @ViewBuilder private func panel(_ p: Palette) -> some View {
        if let page = state.settings { settingsPanel(p, page) } else if lib.showAll { allClipsPanel(p) } else { clipsPanel(p) }
    }

    private func clipsPanel(_ p: Palette) -> some View {
        let item = preview.item
        return VStack(alignment: .leading, spacing: 0) {
            TimelineView(.periodic(from: .now, by: 1)) { _ in
                VStack(alignment: .leading, spacing: 0) {
                    header(p)
                    actions(p)
                }
            }
            VStack(alignment: .leading, spacing: 0) {
                Media(item: item, empty: p.muted)
                    .frame(height: mediaHeight(item))
                if item?.isVideo == true, preview.isTrimming || preview.convertProgress != nil {
                    SaveAsRow().padding(.top, 10)
                } else if let item {
                    HStack(spacing: 7) {
                        ClipTitle(item: item, font: .system(size: 14, weight: .semibold))
                        StarButton(item: item)
                    }
                    .padding(.top, 10)
                    Text(lib.details(item)).font(.system(size: 12, design: .monospaced)).foregroundStyle(p.muted)
                        .lineLimit(1).minimumScaleFactor(0.85).padding(.top, 3)
                    TwinLink(item: item).font(.system(size: 12)).foregroundStyle(p.muted).padding(.top, 3)
                    FlowLayout(spacing: 6, across: 18) { // wraps when the Sidebar is narrow
                        if item.isVideo {
                            TextButton(title: preview.isSavingTrim ? "Saving…" : "Trim", color: p.muted, underline: true) { preview.beginTrim() }
                                .disabled(preview.isSavingTrim)
                        }
                        TextButton(title: sharer.buttonTitle(for: item.url), color: p.muted, underline: true) { sharer.copy(item.url) }
                        if item.isVideo {
                            ForEach(addons.clipAddons) { a in
                                TextButton(title: addons.title(a, for: item.url), color: p.muted, underline: true) { addons.run(a, on: item.url) }.help(a.description)
                            }
                        }
                        if item.isVideo {
                            TextButton(title: "Save frame", color: p.muted, underline: true) { preview.saveFrame() }.help("Save this frame as a picture")
                        }
                        TextButton(title: "Rename", color: p.muted, underline: true) { preview.beginRename() }
                        TextButton(title: "Show in Finder", color: p.muted, underline: true) { let url = item.url; close(); reveal(url) }
                        TextButton(title: "Delete", color: p.muted, underline: true) { preview.close(); lib.trash(item) }
                    }
                    .font(.system(size: 13)).padding(.top, 6)
                }
            }
            .padding(.horizontal, pad).padding(.top, 22)

            earlier(p, selected: item)
            footer(p)
        }
    }

    // MARK: Settings

    private func style(_ p: Palette) -> SettingsStyle {
        SettingsStyle(text: p.text, muted: p.muted, value: p.text.opacity(0.8), line: p.line, rowLine: p.rowLine,
                      selected: p.text, selectedText: p.bg, hover: p.wash.opacity(0.05), radius: 0, segmentWidth: 250)
    }

    private func settingsPanel(_ p: Palette, _ page: SettingsPage) -> some View {
        let tab = SettingsTab.holding(page)
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 6) {
                    TextButton(title: "← Back to clips", color: p.muted) { state.settings = nil }.font(.system(size: 13)).help("Back (Esc)")
                    Text(Theme.settingsLabel).font(.system(size: 30, weight: .bold)).tracking(-0.6)
                }
                Spacer()
                Button(action: close) { Image(systemName: "xmark").font(.system(size: 12, weight: .semibold)).foregroundStyle(p.muted) }
                    .buttonStyle(.plain).help("Close").padding(.top, 8)
            }
            .padding(.horizontal, pad).padding(.top, 30).padding(.bottom, 18)
            HStack(spacing: 16) {
                ForEach(SettingsTab.allCases) { t in
                    Button { state.settings = t.pages[0] } label: {
                        Text(t.title).font(.system(size: 13, weight: t == tab ? .semibold : .regular))
                            .foregroundStyle(t == tab ? p.text : p.muted)
                            .padding(.bottom, 12)
                            .overlay(alignment: .bottom) { if t == tab { Rectangle().fill(p.text).frame(height: 2) } }
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
                Spacer(minLength: 0)
            }
            .padding(.horizontal, pad)
            .overlay(alignment: .bottom) { Rectangle().fill(p.line).frame(height: 1) }
            ScrollView {
                TabPages(tab: tab)
                    .padding(.horizontal, pad).padding(.bottom, 20).padding(.top, tab.pages.count > 1 ? 0 : 8)
            }
            .id(tab)
            HStack(spacing: 22) {
                TextButton(title: Theme.folderLabel, color: p.muted) { close(); c.openClipsFolder() }
                Spacer(minLength: 8)
                Text(footerInfo)
                    .font(.system(size: 12, design: .monospaced)).foregroundStyle(p.muted).lineLimit(1).fixedSize()
            }
            .font(.system(size: 13))
            .padding(.horizontal, pad).padding(.vertical, 16)
            .overlay(alignment: .top) { Rectangle().fill(p.line).frame(height: 1) }
        }
        .environment(\.settingsStyle, style(p))
    }

    private func header(_ p: Palette) -> some View {
        HStack(alignment: .top) {
            VStack(alignment: .leading, spacing: 4) {
                Text(Theme.brand).font(.system(size: 30, weight: .bold)).tracking(-0.6)
                HStack(spacing: 6) {
                    Circle().fill(c.replayActive ? Theme.accent : p.muted.opacity(0.6)).frame(width: 9, height: 9)
                    Text(status).font(.system(size: 13)).foregroundStyle(p.muted).lineLimit(1)
                    SaveMoreMenu().font(.system(size: 13)).foregroundStyle(p.text).padding(.leading, 6)
                }
            }
            Spacer()
            Button(action: close) { Image(systemName: "xmark").font(.system(size: 12, weight: .semibold)).foregroundStyle(p.muted) }
                .buttonStyle(.plain).help("Close (Esc)").padding(.top, 8)
        }
        .padding(.horizontal, pad).padding(.top, 30).padding(.bottom, 18)
    }

    private var status: String {
        var parts: [String] = []
        if c.recording, let start = c.recordingStart { parts.append("Recording \(formatDuration(Date().timeIntervalSince(start)))") }
        parts.append(c.replayActive ? "Replay on · last \(formatDuration(c.bufferedSeconds)) ready" : "Replay off")
        if c.isCapturing, let source = c.captureInfo.components(separatedBy: " · ").first { parts.append(source) }
        return parts.joined(separator: " · ")
    }

    private func actions(_ p: Palette) -> some View {
        HStack(spacing: 0) {
            SidebarAction(title: c.replayActive ? "Save replay" : Theme.replayTitle,
                          key: (c.replayActive ? s.hotkey(.saveReplay) : s.hotkey(.toggleReplay)).shown,
                          hoverKey: c.replayActive ? "right-click: off" : nil,
                          on: c.replayActive, p: p,
                          action: { c.replayActive ? c.saveReplay() : c.startReplay() }, right: { c.toggleReplay() })
            Rectangle().fill(p.line).frame(width: 1)
            SidebarAction(title: c.recording ? "Stop" : Theme.recordTitle, key: s.hotkey(.toggleRecording).shown,
                          on: c.recording, tint: Theme.record, p: p,
                          action: { c.toggleRecording() }, right: { c.toggleRecording() })
            Rectangle().fill(p.line).frame(width: 1)
            SidebarAction(title: Theme.screenshotTitle, key: s.hotkey(.screenshot).shown, on: false, flashOnTap: true, p: p,
                          action: { c.screenshot() }, right: { c.screenshot() })
        }
        .frame(height: 64)
        .overlay(alignment: .top) { Rectangle().fill(p.line).frame(height: 1) }
        .overlay(alignment: .bottom) { Rectangle().fill(p.line).frame(height: 1) }
    }

    private func mediaHeight(_ item: ClipItem?) -> CGFloat {
        let w = width - pad * 2
        let natural = item.flatMap { lib.sizes[$0.url] } ?? CGSize(width: 16, height: 10)
        let aspect = natural.width > 0 && natural.height > 0 ? natural.width / natural.height : 1.6
        return min(max(w / aspect, w * 9 / 21), w * 3 / 4)
    }

    /// The other recent clips, as many as there's room for (it scrolls), and "View all" when there are more.
    private func earlier(_ p: Palette, selected: ClipItem?) -> some View {
        let others = lib.items.filter { $0 != selected }
        let shown = others.count + (selected == nil ? 0 : 1)
        return VStack(alignment: .leading, spacing: 0) {
            GameFilter().environment(\.squareChrome, true).padding(.bottom, 12)
            if !others.isEmpty {
                HStack {
                    Text("Earlier").font(.system(size: 12)).foregroundStyle(p.muted)
                    Spacer()
                    if lib.total > shown {
                        TextButton(title: "View all \(lib.total) →", color: p.muted, underline: true) { showAll(true) }
                            .font(.system(size: 12))
                    }
                }
                .padding(.bottom, 8)
                ScrollView {
                    LazyVStack(alignment: .leading, spacing: 0) {
                        ForEach(others) { SidebarClipRow(item: $0, p: p) }
                    }
                }
                .scrollIndicators(.never)
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, pad).padding(.top, 20)
        .frame(maxHeight: .infinity, alignment: .top)
    }

    private func showAll(_ on: Bool) { withAnimation(.easeOut(duration: 0.15)) { lib.showAll = on } }

    /// Every clip (of the chosen game), newest first. Opening one goes back to the player with it.
    private func allClipsPanel(_ p: Palette) -> some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 6) {
                    TextButton(title: "← Back to clips", color: p.muted) { showAll(false) }.font(.system(size: 13)).help("Back (Esc)")
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Text("All clips").font(.system(size: 30, weight: .bold)).tracking(-0.6)
                        Text("\(lib.total)").font(.system(size: 13, design: .monospaced)).foregroundStyle(p.muted)
                    }
                }
                Spacer()
                Button(action: close) { Image(systemName: "xmark").font(.system(size: 12, weight: .semibold)).foregroundStyle(p.muted) }
                    .buttonStyle(.plain).help("Close").padding(.top, 8)
            }
            .padding(.horizontal, pad).padding(.top, 30).padding(.bottom, 18)
            GameFilter().environment(\.squareChrome, true).padding(.horizontal, pad).padding(.bottom, 12)
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 0) {
                    ForEach(lib.items) { item in
                        SidebarClipRow(item: item, p: p, selected: item == preview.item) { showAll(false) }
                    }
                }
                .padding(.horizontal, pad).padding(.bottom, 20)
            }
            .overlay(alignment: .top) { Rectangle().fill(p.line).frame(height: 1) }
            footer(p)
        }
    }

    /// "2048×1280 · 60 fps · HEVC": the bitrate is left out so it fits.
    private var footerInfo: String {
        let l = captureLines()
        guard l.count > 2 else { return l.first ?? "" }
        return l[1] + " · " + (l[2].components(separatedBy: " · ").first ?? l[2])
    }

    private func footer(_ p: Palette) -> some View {
        HStack(spacing: 22) {
            TextButton(title: Theme.folderLabel, color: p.muted) { close(); c.openClipsFolder() }
            TextButton(title: Theme.settingsLabel, color: p.muted) { state.settings = .video }
            Spacer(minLength: 8)
            Text(footerInfo)
                .font(.system(size: 12, design: .monospaced)).foregroundStyle(p.muted).lineLimit(1).fixedSize()
        }
        .font(.system(size: 13))
        .padding(.horizontal, pad).padding(.vertical, 16)
        .overlay(alignment: .top) { Rectangle().fill(p.line).frame(height: 1) }
    }
}

private struct SidebarAction: View {
    let title: String
    let key: String?
    var hoverKey: String? = nil
    let on: Bool
    var tint: Color = Theme.accent
    var flashOnTap = false
    let p: SidebarLayout.Palette
    let action: () -> Void
    let right: () -> Void
    @State private var hover = false
    @State private var flash = false

    var body: some View {
        VStack(spacing: 4) {
            Text(title).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                .foregroundStyle(on ? p.bg : p.text)
            if let k = hover ? (hoverKey ?? key) : key {
                Text(k).font(.system(size: 11, design: .monospaced)).foregroundStyle(keyColor).lineLimit(1)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .background(on ? p.text : p.wash.opacity(hover ? 0.05 : 0))
        .overlay(p.wash.opacity(flash ? 0.15 : 0).allowsHitTesting(false))
        .overlay(ClickCatcher(onHover: { h in withAnimation(.easeOut(duration: 0.12)) { hover = h } }, onPress: { _ in },
                              onLeft: { fire(action) }, onRight: { fire(right) }))
    }

    private func fire(_ f: () -> Void) {
        if flashOnTap { flash = true; withAnimation(.easeOut(duration: 0.35)) { flash = false } }
        f()
    }

    /// On a lit button the hotkey is in the accent color, unless that's too close to the button's own color
    /// (a white accent on Dark's white button): then it's the panel color, dimmed.
    private var keyColor: Color {
        guard on else { return p.muted }
        return abs(tint.luminance - p.text.luminance) < 0.3 ? p.bg.opacity(0.65) : tint
    }
}

private struct SidebarClipRow: View {
    let item: ClipItem
    let p: SidebarLayout.Palette
    var selected = false
    /// After the clip is opened (View all goes back to the player).
    var opened: () -> Void = {}
    @ObservedObject private var lib = ClipLibrary.shared
    @State private var hover = false

    /// Shorter than the player's line: length or format, codec, size and age.
    private var rowDetails: String {
        var parts: [String] = []
        if let d = lib.durations[item.url] { parts.append(formatDuration(d)) }
        if let c = lib.codecs[item.url] { parts.append(c) }
        if let bytes = (try? item.url.resourceValues(forKeys: [.fileSizeKey]))?.fileSize {
            parts.append(ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file))
        }
        parts.append(timeAgo(item.date))
        return parts.joined(separator: " · ")
    }

    var body: some View {
        Button { ClipPreview.shared.open(item); opened() } label: {
            HStack(spacing: 14) {
                ZStack {
                    p.wash.opacity(0.06)
                    if let t = lib.thumbs[item.url] {
                        Image(nsImage: t).resizable().aspectRatio(contentMode: .fill).frame(width: 84, height: 52).clipped()
                    }
                }
                .frame(width: 84, height: 52)
                .overlay(alignment: .topTrailing) { FavoriteBadge(url: item.url) }
                VStack(alignment: .leading, spacing: 3) {
                    Text(item.displayName).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                    Text(rowDetails)
                        .font(.system(size: 12, design: .monospaced)).foregroundStyle(p.muted).lineLimit(1)
                }
                Spacer(minLength: 0)
            }
            .padding(.vertical, 8)
            .background(p.wash.opacity(selected ? 0.08 : hover ? 0.04 : 0))
            .overlay(alignment: .top) { Rectangle().fill(p.rowLine).frame(height: 1) }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .overlay(DragOut(url: item.url) { ClipPreview.shared.open(item); opened() })
        .onHover { hover = $0 }
        .help(item.url.lastPathComponent)
    }
}

// MARK: - Text

/// Plain words down the left edge over a blur that fades into the game, which isn't dimmed. Settings, all clips or
/// the open clip show in the middle, and the blur reaches out behind them.
struct TextLayout: View {
    let close: () -> Void
    @ObservedObject private var c = Controller.shared
    @ObservedObject private var s = Settings.shared
    @ObservedObject private var lib = ClipLibrary.shared
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var state = OverlayState.shared
    @ObservedObject private var sharer = ClipSharer.shared
    @ObservedObject private var addons = AddonStore.shared

    private let edge = Theme.s(38), menuWidth = Theme.s(230), gap = Theme.s(28), fade = Theme.s(270)
    private let style = SettingsStyle(text: .white, muted: .white.opacity(0.6), value: .white.opacity(0.8), line: .white.opacity(0.2),
                                      rowLine: .clear, selected: nil, selectedText: Color(hex: 0x04140A), hover: .white.opacity(0.06),
                                      radius: 7, segmentWidth: 330)

    var body: some View {
        GeometryReader { geo in
            let left = edge + menuWidth + gap
            let room = CGSize(width: geo.size.width - left - edge, height: geo.size.height - edge * 2)
            let width = contentWidth(room)
            // In the middle of the screen, or just clear of the menu when the screen is too narrow for that.
            let x = max(left, (geo.size.width - (width ?? 0)) / 2)
            ZStack(alignment: .topLeading) {
                blur(solid: width.map { x + $0 } ?? menuWidth)
                    .animation(.easeOut(duration: 0.2), value: width)
                TimelineView(.periodic(from: .now, by: 1)) { _ in menu }
                    .frame(width: menuWidth, height: room.height, alignment: .leading)
                    .offset(x: edge, y: edge)
                if let width {
                    content(width: width, height: room.height)
                        .frame(width: width)
                        // A click that just misses something in here shouldn't close the overlay.
                        .contentShape(Rectangle()).onTapGesture {}
                        .frame(height: room.height)
                        .offset(x: x, y: edge)
                }
            }
        }
        .ignoresSafeArea()
        .onDisappear { lib.showAll = false }
    }

    private func contentWidth(_ room: CGSize) -> CGFloat? {
        if state.settings != nil || lib.showAll { return min(640, room.width) }
        guard let item = preview.item else { return nil }
        // What's left for the picture once its title and buttons have their lines.
        return min(Theme.s(s.playerSize), room.width, max((room.height - Theme.s(120)) * aspect(item), 420))
    }

    private func aspect(_ item: ClipItem) -> CGFloat {
        guard let size = lib.sizes[item.url], size.width > 0, size.height > 0 else { return 1.6 }
        return size.width / size.height
    }

    /// The fade eases in and out: a straight one shows an edge where it starts.
    private static let easing = Array(stride(from: 0.0, through: 1, by: 0.1))

    private func blur(solid: CGFloat) -> some View {
        ZStack {
            GlassBackground()
            Theme.panelBase.opacity(0.5)
        }
        .frame(width: solid + fade)
        .mask(LinearGradient(stops: Self.easing.map { t in
            .init(color: .black.opacity(1 - t * t * (3 - 2 * t)), location: (solid + fade * t) / (solid + fade))
        }, startPoint: .leading, endPoint: .trailing))
        .allowsHitTesting(false)
    }

    // MARK: Menu

    private var menu: some View {
        VStack(alignment: .leading, spacing: 0) {
            Spacer(minLength: 0)
            TextAction(title: c.replayActive ? "Save replay" : Theme.replayTitle,
                       detail: c.replayActive ? "last \(formatDuration(c.bufferedSeconds))" : "off",
                       key: (c.replayActive ? s.hotkey(.saveReplay) : s.hotkey(.toggleReplay)).shown,
                       action: { c.replayActive ? c.saveReplay() : c.startReplay() }, right: { c.toggleReplay() })
                .help(c.replayActive ? "Right-click to turn off" : "Click to turn on")
            SaveMoreMenu().font(.system(size: Theme.s(11))).foregroundStyle(style.muted).padding(.bottom, 6)
            TextAction(title: c.recording ? "Stop recording" : Theme.recordTitle,
                       detail: c.recording ? formatDuration(Date().timeIntervalSince(c.recordingStart ?? Date())) : nil,
                       detailColor: Theme.record, key: s.hotkey(.toggleRecording).shown,
                       action: { c.toggleRecording() }, right: { c.toggleRecording() })
            TextAction(title: Theme.screenshotTitle, key: s.hotkey(.screenshot).shown, flashOnTap: true,
                       action: { c.screenshot() }, right: { c.screenshot() })
            VStack(alignment: .leading, spacing: 12) {
                ForEach(lib.items.prefix(2)) { TextClip(item: $0, selected: $0 == preview.item, open: open) }
                if lib.total > 0 { TextButton(title: "All clips", color: .white, action: showAll) }
            }
            .padding(.top, 24)
            Spacer(minLength: 0)
            TextButton(title: Theme.settingsLabel, color: .white) {
                if state.settings != nil { state.settings = nil } else { preview.close(); state.settings = .video }
            }
        }
        .font(.system(size: Theme.s(12), weight: .medium))
    }

    private func open(_ item: ClipItem) {
        state.settings = nil
        lib.showAll = false
        preview.open(item)
    }

    private func showAll() {
        state.settings = nil
        preview.close()
        lib.showAll = true
    }

    // MARK: In the middle

    @ViewBuilder private func content(width: CGFloat, height: CGFloat) -> some View {
        if let page = state.settings {
            settings(page).frame(height: min(height, 760))
        } else if lib.showAll {
            allClips.frame(maxHeight: min(height, 760))
        } else if let item = preview.item {
            clip(item, width: width)
        }
    }

    private func settings(_ page: SettingsPage) -> some View {
        let tab = SettingsTab.holding(page)
        return VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 24) {
                ForEach(SettingsTab.allCases) { t in
                    Button { state.settings = t.pages[0] } label: {
                        Text(t.title).font(.system(size: Theme.s(14), weight: .medium)).opacity(t == tab ? 1 : 0.6).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
            }
            ScrollView { TabPages(tab: tab) }
                .scrollIndicators(.never)
                .id(tab)
        }
        .environment(\.settingsStyle, style)
    }

    private var allClips: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 10) {
                Text("All clips").font(.system(size: Theme.s(14), weight: .medium))
                Text("\(lib.total)").font(.system(size: Theme.s(10))).foregroundStyle(style.muted)
                Spacer()
                TextButton(title: Theme.folderLabel, color: .white) { close(); c.openClipsFolder() }.font(.system(size: Theme.s(11)))
            }
            GameFilter()
            ScrollView {
                LazyVGrid(columns: [GridItem(.flexible(), alignment: .leading), GridItem(.flexible(), alignment: .leading)],
                          alignment: .leading, spacing: 14) {
                    ForEach(lib.items) { TextClip(item: $0, selected: false, open: open) }
                }
                .padding(2) // room for the outline
            }
            .scrollIndicators(.never)
            .frame(maxHeight: CGFloat((lib.items.count + 1) / 2) * (Theme.s(42) + 14)) // no taller than its rows, so a few sit centred
        }
    }

    private func clip(_ item: ClipItem, width: CGFloat) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Media(item: item, empty: style.muted)
                .frame(width: width, height: width / aspect(item))
                .clipShape(RoundedRectangle(cornerRadius: 10))
            if item.isVideo, preview.isTrimming || preview.convertProgress != nil {
                SaveAsRow()
            } else {
                HStack(spacing: 8) {
                    ClipTitle(item: item, font: .system(size: Theme.s(12), weight: .medium)).layoutPriority(1)
                    StarButton(item: item)
                    Text(lib.details(item)).font(.system(size: Theme.s(10))).foregroundStyle(style.muted).lineLimit(1)
                }
                TwinLink(item: item).font(.system(size: Theme.s(10))).foregroundStyle(style.muted)
                FlowLayout(spacing: 6, across: 20) {
                    if item.isVideo {
                        TextButton(title: preview.isSavingTrim ? "Saving…" : "Trim", color: .white) { preview.beginTrim() }
                            .disabled(preview.isSavingTrim)
                    }
                    TextButton(title: sharer.buttonTitle(for: item.url), color: .white) { sharer.copy(item.url) }
                    if item.isVideo {
                        ForEach(addons.clipAddons) { a in
                            TextButton(title: addons.title(a, for: item.url), color: .white) { addons.run(a, on: item.url) }.help(a.description)
                        }
                    }
                    if item.isVideo {
                        TextButton(title: "Save frame", color: .white) { preview.saveFrame() }.help("Save this frame as a picture")
                    }
                    TextButton(title: "Rename", color: .white) { preview.beginRename() }
                    TextButton(title: "Show in Finder", color: .white) { let url = item.url; close(); reveal(url) }
                    TextButton(title: "Delete", color: .white) { preview.close(); lib.trash(item) }
                }
                .font(.system(size: Theme.s(11), weight: .medium))
            }
        }
    }
}

/// One of Text's actions: a large word, with a detail beside it that turns into the hotkey on hover.
private struct TextAction: View {
    let title: String
    var detail: String? = nil
    var detailColor = Color.white.opacity(0.6)
    let key: String?
    var flashOnTap = false
    let action: () -> Void
    let right: () -> Void
    @State private var hover = false
    @State private var flash = false

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Text(title).font(.system(size: Theme.s(22), weight: .medium)).opacity(hover ? 1 : 0.78)
            if hover, let key {
                Text(key).foregroundStyle(.white.opacity(0.6))
            } else if let detail {
                Text(detail).monospacedDigit().foregroundStyle(detailColor)
            }
        }
        .lineLimit(1)
        .padding(.vertical, 6)
        .opacity(flash ? 0.3 : 1)
        .overlay(ClickCatcher(onHover: { h in withAnimation(.easeOut(duration: 0.12)) { hover = h } }, onPress: { _ in },
                              onLeft: { fire(action) }, onRight: { fire(right) }))
    }

    private func fire(_ f: () -> Void) {
        if flashOnTap { flash = true; withAnimation(.easeOut(duration: 0.35)) { flash = false } }
        f()
    }
}

private struct TextClip: View {
    let item: ClipItem
    let selected: Bool
    let open: (ClipItem) -> Void
    @ObservedObject private var lib = ClipLibrary.shared
    @State private var hover = false

    var body: some View {
        Button { open(item) } label: {
            HStack(spacing: 12) {
                ZStack {
                    Color.white.opacity(0.06)
                    if let t = lib.thumbs[item.url] {
                        Image(nsImage: t).resizable().aspectRatio(contentMode: .fill).frame(width: Theme.s(68), height: Theme.s(42)).clipped()
                    }
                }
                .frame(width: Theme.s(68), height: Theme.s(42))
                .clipShape(RoundedRectangle(cornerRadius: 7))
                .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(selected ? Theme.accent : .clear, lineWidth: 2))
                .overlay(alignment: .topTrailing) { FavoriteBadge(url: item.url) }
                VStack(alignment: .leading, spacing: 3) {
                    Text(item.displayName).font(.system(size: Theme.s(11), weight: .medium))
                    Text(timeAgo(item.date)).font(.system(size: Theme.s(10))).foregroundStyle(.white.opacity(0.6))
                }
                .lineLimit(1)
            }
            .opacity(hover || selected ? 1 : 0.85)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .overlay(DragOut(url: item.url) { open(item) })
        .onHover { hover = $0 }
        .help(item.url.lastPathComponent)
    }
}
