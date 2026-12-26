import AppKit
import SwiftUI

private final class OverlayPanel: NSPanel {
    var onCancel: (() -> Void)?
    override var canBecomeKey: Bool { true }
    override func cancelOperation(_ sender: Any?) { onCancel?() }
}

/// Whether the overlay is opening or closing, for layouts that animate in and out (Sidebar).
@MainActor
final class OverlayState: ObservableObject {
    static let shared = OverlayState()
    @Published var open = false
    /// The settings page showing, or nil for the clips.
    @Published var settings: SettingsPage?
    /// The session recap showing on top of the layout.
    @Published var recap: Recap?
    /// What changed in an update, showing on top of the layout.
    @Published var whatsNew: [ReleaseNotes] = []
    /// A hotkey field is listening, so the overlay leaves keys (Esc) alone.
    var capturingKeys = false
    static let slide = Animation.easeInOut(duration: 0.3)
}

/// Fullscreen in-game style overlay (default ⌥Z).
@MainActor
final class OverlayController {
    static let shared = OverlayController()
    private var panel: OverlayPanel?
    private var keyMonitor: Any?
    private var switchObserver: NSObjectProtocol?

    var isVisible: Bool { panel != nil }
    func toggle() { isVisible ? hide() : show() }

    /// Opens the overlay on a settings page (or switches to it when the overlay is already up).
    func showSettings(_ page: SettingsPage = .video) {
        OverlayState.shared.settings = page
        show()
    }

    /// Shows the overlay; with a URL, opens straight into the preview of that clip.
    func show(preview url: URL? = nil) {
        if let url { ClipPreview.shared.open(url: url); OverlayState.shared.settings = nil }
        ClipLibrary.shared.refresh()
        defer { Controller.shared.updateInputs() }
        guard panel == nil else { return }
        // Only when it was opened for itself: not over a clip, Settings or a recap that was asked for.
        if url == nil, OverlayState.shared.settings == nil, OverlayState.shared.recap == nil {
            OverlayState.shared.whatsNew = WhatsNew.pending()
            Settings.shared.notesSeen = Updater.shared.currentVersion
        }
        let screen = NSScreen.screens.first { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) } ?? NSScreen.main!
        let p = OverlayPanel(contentRect: screen.frame, styleMask: [.borderless, .nonactivatingPanel],
                             backing: .buffered, defer: false)
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = false
        p.ignoresMouseEvents = false // said outright, or clicks on see-through parts go to the game (Text doesn't dim it)
        p.level = .screenSaver
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        p.onCancel = { [weak self] in self?.hide() }
        OverlayState.shared.open = false
        p.contentView = NSHostingView(rootView: OverlayView(close: { [weak self] in self?.hide() }))
        p.setFrame(screen.frame, display: true)
        p.alphaValue = 0
        p.makeKeyAndOrderFront(nil)
        NSAnimationContext.runAnimationGroup { $0.duration = 0.12; p.animator().alphaValue = 1 }
        panel = p
        DispatchQueue.main.async { withAnimation(OverlayState.slide) { OverlayState.shared.open = true } }
        // Switching to another app (⌘Tab, the Dock, a notification) closes the overlay, like Esc.
        let underneath = NSWorkspace.shared.frontmostApplication?.processIdentifier
        switchObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main) { [weak self] note in
            let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication
            guard let pid = app?.processIdentifier, pid != underneath, pid != ProcessInfo.processInfo.processIdentifier else { return }
            MainActor.assumeIsolated { self?.hide() }
        }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] e in
            let preview = ClipPreview.shared, state = OverlayState.shared
            if state.capturingKeys { return e }
            if state.recap != nil {
                if e.keyCode == 53 { state.recap = nil }
                return nil
            }
            if !state.whatsNew.isEmpty {
                if e.keyCode == 53 { state.whatsNew = [] } // Esc
                return nil
            }
            if state.settings != nil {
                if e.keyCode == 53 { withAnimation(.easeOut(duration: 0.15)) { state.settings = nil }; return nil } // Esc: back to clips
                return e
            }
            if preview.isTrimming { return e } // the trim bar handles Return (Trim) and Esc (Cancel)
            if e.keyCode == 53, ClipLibrary.shared.showAll { withAnimation(.easeOut(duration: 0.15)) { ClipLibrary.shared.showAll = false }; return nil }
            if e.keyCode == 53, Settings.shared.overlayLayout == .text, preview.item != nil { preview.close(); return nil } // back to the menu
            if e.keyCode == 53 { self?.hide(); return nil } // Esc
            if preview.item?.isVideo == true, e.modifierFlags.intersection([.command, .control, .option]).isEmpty {
                switch e.keyCode {
                case 49: preview.togglePlay(); return nil // Space
                case 123: preview.step(-1); return nil    // ←
                case 124: preview.step(1); return nil     // →
                default: break
                }
            }
            return e
        }
    }

    /// A clip is being dragged out: the overlay turns invisible and lets the drop through to what's underneath.
    func beginDragOut() {
        ClipPreview.shared.player.pause()
        panel?.ignoresMouseEvents = true
        panel?.animator().alphaValue = 0
    }

    /// Dropped somewhere: close. Let go over nothing: come back.
    func endDragOut(dropped: Bool) {
        if dropped { hide(); return }
        panel?.ignoresMouseEvents = false
        panel?.animator().alphaValue = 1
    }

    func hide() {
        guard let p = panel else { return }
        panel = nil
        OverlayState.shared.recap = nil
        OverlayState.shared.whatsNew = []
        Controller.shared.updateInputs()
        if let m = keyMonitor { NSEvent.removeMonitor(m); keyMonitor = nil }
        if let o = switchObserver { NSWorkspace.shared.notificationCenter.removeObserver(o); switchObserver = nil }
        withAnimation(OverlayState.slide) { OverlayState.shared.open = false }
        // Sidebar slides out first; the others just fade.
        let slideOut = Settings.shared.overlayLayout == .sidebar ? 0.3 : 0
        DispatchQueue.main.asyncAfter(deadline: .now() + slideOut) { [weak self] in
            if self?.panel == nil { ClipPreview.shared.close(); OverlayState.shared.settings = nil } // not if it was opened again meanwhile
            NSAnimationContext.runAnimationGroup({ $0.duration = 0.12; p.animator().alphaValue = 0 }) {
                p.orderOut(nil)
                p.contentView = nil // or it goes on following the clips, and Trim gets its player instead of the next overlay's
            }
        }
    }
}

struct OverlayView: View {
    @ObservedObject private var c = Controller.shared
    @ObservedObject private var s = Settings.shared
    @ObservedObject private var preview = ClipPreview.shared
    @ObservedObject private var state = OverlayState.shared
    let close: () -> Void

    @State private var gallery = false // Classic layout: clip pane shown under the bar

    var body: some View {
        ZStack(alignment: s.overlayLayout == .classic ? .top : .center) {
            // Text leaves the game as it is; the area still takes clicks, to close the overlay.
            Color.black.opacity(s.overlayLayout == .text || (s.overlayLayout == .sidebar && !state.open) ? 0 : Theme.dim)
                .contentShape(Rectangle())
                .ignoresSafeArea().onTapGesture(perform: close)
            let sheet = state.settings != nil && s.overlayLayout == .panes
            Group {
                switch s.overlayLayout {
                case .classic: classic
                case .panes: panes
                case .console: ConsoleLayout(close: close)
                case .sidebar: SidebarLayout(close: close)
                case .text: TextLayout(close: close)
                }
            }
            .opacity(sheet ? 0 : 1).allowsHitTesting(!sheet) // the settings sheet replaces Split while it's up
            if let page = state.settings, s.overlayLayout == .panes {
                SettingsSheet(page: page, close: close)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            }
            if let recap = state.recap {
                Color.black.opacity(0.6).ignoresSafeArea().onTapGesture { state.recap = nil }
                RecapView(recap: recap) { state.recap = nil }.frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if !state.whatsNew.isEmpty {
                Color.black.opacity(0.6).ignoresSafeArea().onTapGesture { state.whatsNew = [] }
                WhatsNewView(notes: state.whatsNew) { state.whatsNew = [] }.frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .environment(\.colorScheme, .dark)
        .foregroundStyle(.white)
    }

    // MARK: Two panes

    private var panes: some View {
            HStack(alignment: .top, spacing: Theme.s(10)) {
                TimelineView(.periodic(from: .now, by: 1)) { _ in
                    actions
                        .padding(Theme.s(16))
                        .frame(width: Theme.s(Theme.actionsWidth))
                        .panelSurface(radius: Theme.s(Theme.radius * 0.7))
                }
                ClipPane(close: close, reservedWidth: Theme.s(Theme.actionsWidth + 10), reservedHeight: Theme.s(70))
                    .padding(Theme.s(16))
                    .panelSurface(radius: Theme.s(Theme.radius * 0.7))
            }
            .fixedSize()
    }

    // MARK: Classic

    /// ShadowPlay-style: a title strip across the top, square tiles (label, icon, status) in a dark panel,
    /// a Gallery panel to the right with small round buttons, and a hotkey hint bar underneath.
    private var classic: some View {
        TimelineView(.periodic(from: .now, by: 1)) { _ in
            ZStack(alignment: .top) {
                // Title strip
                HStack {
                    Image(systemName: "arrow.counterclockwise")
                        .font(.system(size: Theme.s(12), weight: .heavy)).foregroundStyle(.black)
                        .frame(width: Theme.s(24), height: Theme.s(24))
                        .background(RoundedRectangle(cornerRadius: Theme.s(4), style: .continuous).fill(Theme.accent))
                    Spacer()
                    CircleButton(icon: "xmark", action: close).help("Close (Esc)")
                }
                .overlay { Text(Theme.brand).font(Theme.font(15, .semibold)) }
                .padding(.horizontal, Theme.s(14)).frame(height: Theme.s(40))
                .frame(maxWidth: .infinity)
                .background(Color.black.opacity(0.45))

                VStack(spacing: Theme.s(8)) {
                    HStack(alignment: .top, spacing: Theme.s(8)) {
                        HStack(spacing: Theme.s(6)) {
                            ClassicTile(title: Theme.replayTitle, icon: ReplayIcon.name(seconds: s.replaySeconds), tint: Theme.replay,
                                        status: c.replayActive ? "On · \(formatDuration(c.bufferedSeconds))" : "Off", on: c.replayActive,
                                        progress: c.replayActive ? c.bufferedSeconds / Double(max(s.replaySeconds, 1)) : nil,
                                        hover: { hovered = $0 ? .replay : nil },
                                        action: { c.replayActive ? c.saveReplay() : c.startReplay() }, rightAction: { c.toggleReplay() })
                            ClassicTile(title: Theme.recordTitle, icon: c.recording ? "stop.fill" : "record.circle", tint: Theme.record,
                                        status: c.recording ? "Recording · \(formatDuration(Date().timeIntervalSince(c.recordingStart ?? Date())))" : "Not recording",
                                        on: c.recording, progress: nil, hover: { hovered = $0 ? .record : nil },
                                        action: { c.toggleRecording() }, rightAction: { c.toggleRecording() })
                            ClassicTile(title: Theme.screenshotTitle, icon: "camera", tint: Theme.screenshot, status: "Full-res PNG",
                                        on: false, progress: nil, flashOnTap: true, hover: { hovered = $0 ? .screenshot : nil },
                                        action: { c.screenshot() }, rightAction: { c.screenshot() })
                        }
                        .padding(Theme.s(6))
                        .classicPanel()

                        VStack(spacing: Theme.s(8)) {
                            ClassicWide(icon: "film.stack", title: "Gallery", on: gallery && state.settings == nil) {
                                withAnimation(.easeOut(duration: 0.15)) {
                                    if state.settings != nil { state.settings = nil; gallery = true } else { gallery.toggle() }
                                }
                            }
                            HStack(spacing: Theme.s(8)) {
                                ClassicRound(icon: s.microphone ? "mic.fill" : "mic.slash.fill", on: s.microphone) { s.microphone.toggle() }
                                    .help(s.microphone ? "Microphone on (click to turn off)" : "Microphone off (click to turn on)")
                                ClassicRound(icon: "folder.fill", on: false) { close(); c.openClipsFolder() }.help(Theme.folderLabel)
                                ClassicRound(icon: "gearshape.fill", on: state.settings != nil) {
                                    withAnimation(.easeOut(duration: 0.15)) { state.settings = state.settings == nil ? .video : nil }
                                }.help(Theme.settingsLabel)
                            }
                        }
                        .padding(Theme.s(10))
                        .frame(width: Theme.s(150))
                        .frame(maxHeight: .infinity)
                        .classicPanel()
                    }
                    .fixedSize()

                    HStack(spacing: Theme.s(6)) {
                        Image(systemName: "keyboard").font(.system(size: Theme.s(10), weight: .semibold))
                        Text(classicHint).font(Theme.font(10.5))
                    }
                    .foregroundStyle(.white.opacity(0.85))
                    .padding(.horizontal, Theme.s(10)).padding(.vertical, Theme.s(5))
                    .classicPanel()

                    if !c.longerSaves().isEmpty {
                        SaveMoreMenu().font(Theme.font(10.5)).foregroundStyle(.white.opacity(0.85))
                            .padding(.horizontal, Theme.s(10)).padding(.vertical, Theme.s(5)).classicPanel()
                    }

                    if let page = state.settings {
                        ClassicSettings(page: page)
                            .environment(\.squareChrome, true)
                            .transition(.opacity.combined(with: .move(edge: .top)))
                    } else if gallery {
                        ClipPane(close: close, reservedHeight: Theme.s(300))
                            .padding(Theme.s(14))
                            .fixedSize()
                            .classicPanel()
                            .environment(\.squareChrome, true)
                            .transition(.opacity.combined(with: .move(edge: .top)))
                    }
                }
                .padding(.top, Theme.s(gallery || state.settings != nil ? 64 : 150))
            }
        }
    }

    private var classicHint: String {
        func line(_ a: HotkeyAction, _ what: String) -> String {
            let h = s.hotkey(a); return h.isSet ? "Press \(h.display) to \(what)" : "No hotkey set to \(what)"
        }
        switch hovered {
        case .replay?: return c.replayActive ? line(.saveReplay, "save the last \(formatDuration(Double(s.replaySeconds)))") : line(.toggleReplay, "turn on Instant Replay")
        case .record?: return line(.toggleRecording, c.recording ? "stop recording" : "start recording")
        default: return line(.screenshot, "save a screenshot to the Gallery")
        }
    }

    private enum HoverTile { case replay, record, screenshot }
    @State private var hovered: HoverTile?

    /// Left pane: logo, the three actions, status, Folder and Settings.
    private var actions: some View {
        VStack(alignment: .leading, spacing: Theme.s(8)) {
            HStack(spacing: Theme.s(8)) {
                Image(systemName: "arrow.counterclockwise")
                    .font(.system(size: Theme.s(12), weight: .heavy))
                    .foregroundStyle(.black)
                    .frame(width: Theme.s(24), height: Theme.s(24))
                    .background(RoundedRectangle(cornerRadius: Theme.s(7), style: .continuous).fill(
                        LinearGradient(colors: [Theme.accent, Theme.accent.mix(with: .black, by: 0.45)],
                                       startPoint: .topLeading, endPoint: .bottomTrailing)))
                Text(Theme.brand).font(Theme.font(17, .bold))
                Spacer(minLength: 0)
                if c.recording, let start = c.recordingStart {
                    RecPill(text: formatDuration(Date().timeIntervalSince(start)))
                }
            }
            .padding(.bottom, Theme.s(6))

            replayRow
            SaveMoreMenu().font(Theme.font(11.5)).foregroundStyle(Theme.muted).padding(.horizontal, Theme.s(10))
            recordRow
            screenshotRow

            Spacer(minLength: Theme.s(10))

            Text(c.isCapturing ? c.captureInfo : "Not capturing")
                .font(Theme.font(10.5)).foregroundStyle(Theme.muted).lineLimit(2)
            Text("Sound: \(s.systemAudio ? "system" : "off")\(s.microphone ? " + mic" : "")")
                .font(Theme.font(10.5)).foregroundStyle(Theme.muted)
            HStack(spacing: Theme.s(6)) {
                Chip(title: Theme.folderLabel, icon: "folder") { close(); c.openClipsFolder() }
                Chip(title: nil, icon: "gearshape") { state.settings = .video }.help(Theme.settingsLabel)
            }
            .padding(.top, Theme.s(2))
        }
    }

    private var replayRow: some View {
        let on = c.replayActive
        return ActionRow(icon: ReplayIcon.name(seconds: s.replaySeconds), title: on ? "Save replay" : Theme.replayTitle, tint: Theme.replay, on: on,
                         hint: on ? s.hotkey(.saveReplay) : s.hotkey(.toggleReplay),
                         caption: on ? "Last \(formatDuration(c.bufferedSeconds)) ready" : "Click to turn on",
                         hoverCaption: on ? "Right-click to turn off" : nil,
                         progress: on ? c.bufferedSeconds / Double(max(s.replaySeconds, 1)) : nil,
                         action: { on ? c.saveReplay() : c.startReplay() },
                         rightAction: { c.toggleReplay() })
    }

    private var recordRow: some View {
        let on = c.recording
        return ActionRow(icon: on ? "stop.fill" : "record.circle", title: on ? "Stop recording" : Theme.recordTitle, tint: Theme.record, on: on,
                         hint: s.hotkey(.toggleRecording), caption: on ? "Recording…" : "Start recording",
                         progress: nil, action: { c.toggleRecording() }, rightAction: { c.toggleRecording() })
    }

    private var screenshotRow: some View {
        ActionRow(icon: "camera", title: Theme.screenshotTitle, tint: Theme.screenshot, on: false,
                  hint: s.hotkey(.screenshot), caption: "Full-res PNG", progress: nil, flashOnTap: true,
                  action: { c.screenshot() }, rightAction: { c.screenshot() })
    }
}

/// One action in the left pane: round icon, title, caption and hotkey. Left and right clicks are separate.
private struct ActionRow: View {
    let icon: String
    let title: String
    let tint: Color
    let on: Bool
    let hint: Hotkey
    let caption: String
    var hoverCaption: String? = nil
    let progress: Double?
    var flashOnTap = false
    let action: () -> Void
    let rightAction: () -> Void

    @State private var hover = false
    @State private var pressed = false
    @State private var flash = false

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: Theme.s(12), style: .continuous)
        HStack(spacing: Theme.s(9)) {
            ZStack {
                Circle().fill(on ? tint.opacity(0.24) : Color.white.opacity(hover ? 0.12 : 0.08))
                if let progress {
                    Circle().trim(from: 0, to: min(max(progress, 0), 1))
                        .stroke(tint, style: StrokeStyle(lineWidth: Theme.s(2.2), lineCap: .round))
                        .rotationEffect(.degrees(-90))
                        .padding(Theme.s(1))
                        .animation(.linear(duration: 0.9), value: progress)
                }
                IconGlyph(name: icon, size: Theme.s(15), weight: .semibold)
                    .foregroundStyle(on ? tint : .white.opacity(0.9))
            }
            .frame(width: Theme.s(36), height: Theme.s(36))
            VStack(alignment: .leading, spacing: Theme.s(1)) {
                Text(title).font(Theme.font(12, .semibold)).lineLimit(1)
                Text(hover ? (hoverCaption ?? caption) : caption)
                    .font(Theme.font(10)).foregroundStyle(Theme.muted).lineLimit(1)
            }
            Spacer(minLength: Theme.s(4))
            if Theme.showHotkeys, hint.isSet {
                Text(hint.display).font(Theme.mono(9.5))
                    .padding(.horizontal, Theme.s(5)).padding(.vertical, Theme.s(2))
                    .background(RoundedRectangle(cornerRadius: Theme.s(4)).fill(Color.white.opacity(0.07)))
                    .opacity(0.75)
            }
        }
        .padding(Theme.s(7))
        .background(shape.fill(on ? AnyShapeStyle(tint.opacity(0.1)) : AnyShapeStyle(Color.white.opacity(hover ? 0.09 : 0.05))))
        .overlay(shape.strokeBorder(on ? tint.opacity(0.6) : Theme.line))
        .overlay(shape.fill(Color.white.opacity(flash ? 0.25 : 0)).allowsHitTesting(false))
        .scaleEffect(pressed ? 0.97 : 1)
        .overlay(ClickCatcher(
            onHover: { h in withAnimation(.easeOut(duration: 0.15)) { hover = h } },
            onPress: { p in withAnimation(p ? .easeOut(duration: 0.08) : .spring(duration: 0.25)) { pressed = p } },
            onLeft: { fire(action) },
            onRight: { fire(rightAction) }))
    }

    private func fire(_ f: () -> Void) {
        if flashOnTap {
            flash = true
            withAnimation(.easeOut(duration: 0.35)) { flash = false }
        }
        f()
    }
}

/// Classic layout tile: label on top, big icon, status under it. Accent outline when on or hovered.
private struct ClassicTile: View {
    let title: String
    let icon: String
    let tint: Color
    let status: String
    let on: Bool
    let progress: Double?
    var flashOnTap = false
    let hover: (Bool) -> Void
    let action: () -> Void
    let rightAction: () -> Void

    @State private var hovering = false
    @State private var pressed = false
    @State private var flash = false

    var body: some View {
        VStack(spacing: Theme.s(8)) {
            Text(title).font(Theme.font(11, .semibold)).lineLimit(1)
            ZStack {
                Circle().strokeBorder(.white.opacity(on ? 0 : 0.9), lineWidth: Theme.s(2.5))
                if on { Circle().fill(tint.opacity(0.22)); Circle().strokeBorder(tint.opacity(0.5), lineWidth: Theme.s(2.5)) }
                if let progress {
                    Circle().trim(from: 0, to: min(max(progress, 0), 1))
                        .stroke(tint, style: StrokeStyle(lineWidth: Theme.s(2.5), lineCap: .round))
                        .rotationEffect(.degrees(-90))
                        .animation(.linear(duration: 0.9), value: progress)
                }
                IconGlyph(name: icon, size: Theme.s(17), weight: .bold).foregroundStyle(on ? tint : .white)
            }
            .frame(width: Theme.s(40), height: Theme.s(40))
            .scaleEffect(pressed ? 0.93 : 1)
            Text(status).font(Theme.font(9.5)).foregroundStyle(on ? tint : Theme.muted).lineLimit(1)
        }
        .padding(.vertical, Theme.s(12)).padding(.horizontal, Theme.s(8))
        .frame(width: Theme.s(104))
        .background(Rectangle().fill(Color.white.opacity(flash ? 0.25 : (hovering ? 0.06 : 0))))
        .overlay(Rectangle().strokeBorder(on || hovering ? Theme.accent : .clear, lineWidth: Theme.s(1.5)))
        .overlay(ClickCatcher(
            onHover: { h in withAnimation(.easeOut(duration: 0.12)) { hovering = h }; hover(h) },
            onPress: { p in withAnimation(p ? .easeOut(duration: 0.08) : .spring(duration: 0.25)) { pressed = p } },
            onLeft: { fire(action) },
            onRight: { fire(rightAction) }))
    }

    private func fire(_ f: () -> Void) {
        if flashOnTap { flash = true; withAnimation(.easeOut(duration: 0.35)) { flash = false } }
        f()
    }
}

/// Classic layout: the wide Gallery button.
private struct ClassicWide: View {
    let icon: String
    let title: String
    let on: Bool
    let action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: action) {
            HStack(spacing: Theme.s(8)) {
                Image(systemName: icon).font(.system(size: Theme.s(15), weight: .semibold))
                Text(title).font(Theme.font(11.5, .semibold))
            }
            .frame(maxWidth: .infinity).padding(.vertical, Theme.s(9))
            .background(Rectangle().fill(Color.white.opacity(hover || on ? 0.1 : 0.05)))
            .overlay(Rectangle().strokeBorder(on ? Theme.accent : Theme.line, lineWidth: on ? Theme.s(1.5) : 1))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// Classic layout: Settings in the Gallery's place, with the same five tabs as the Sidebar.
private struct ClassicSettings: View {
    let page: SettingsPage
    @ObservedObject private var state = OverlayState.shared

    private static let style = SettingsStyle(text: .white, muted: .white.opacity(0.55), value: .white.opacity(0.82),
                                             line: .white.opacity(0.14), rowLine: .white.opacity(0.07), selected: nil,
                                             selectedText: .black, hover: .white.opacity(0.06), radius: 0, segmentWidth: 460)

    private var height: CGFloat {
        let screen = NSScreen.main?.frame.height ?? 900
        return min(max(screen - Theme.s(64) - 330, 260), 560)
    }

    var body: some View {
        let tab = SettingsTab.holding(page)
        VStack(spacing: 0) {
            HStack(spacing: Theme.s(5)) {
                ForEach(SettingsTab.allCases) { t in
                    ClassicCategory(title: t.title, on: t == tab) {
                        withAnimation(.easeOut(duration: 0.12)) { state.settings = t.pages[0] }
                    }
                }
            }
            .padding(Theme.s(8))
            Rectangle().fill(Color.white.opacity(0.08)).frame(height: 1)
            ScrollView {
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(tab.pages) { p in
                        if tab.pages.count > 1 { SettingsGroupTitle(title: p.title) }
                        SettingsPageView(page: p)
                    }
                }
                .padding(.horizontal, 22).padding(.bottom, 12).padding(.top, tab.pages.count > 1 ? 0 : 4)
            }
            .id(tab)
            .frame(height: height)
        }
        .frame(width: 880)
        .classicPanel()
        .environment(\.settingsStyle, Self.style)
    }
}

private struct ClassicCategory: View {
    let title: String
    let on: Bool
    let action: () -> Void
    @State private var hover = false

    var body: some View {
        Button(action: action) {
            Text(title).font(Theme.font(10.5, .semibold)).lineLimit(1)
                .foregroundStyle(on ? .white : .white.opacity(0.75))
                .frame(maxWidth: .infinity).padding(.vertical, Theme.s(7))
                .background(Rectangle().fill(Color.white.opacity(hover || on ? 0.1 : 0.04)))
                .overlay(Rectangle().strokeBorder(on ? Theme.accent : Theme.line, lineWidth: on ? Theme.s(1.5) : 1))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// Classic layout: small round icon button (mic, folder, settings).
private struct ClassicRound: View {
    let icon: String
    let on: Bool
    let action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: action) {
            Image(systemName: icon).font(.system(size: Theme.s(11), weight: .bold))
                .foregroundStyle(on ? Theme.accent : .white)
                .frame(width: Theme.s(30), height: Theme.s(30))
                .background(Circle().fill(Color.white.opacity(hover ? 0.16 : 0.08)))
                .overlay(Circle().strokeBorder(on ? Theme.accent.opacity(0.7) : .clear, lineWidth: 1))
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

private extension View {
    /// Near-black, square-cornered panel of the Classic layout.
    func classicPanel() -> some View {
        background(Rectangle().fill(Color.black.opacity(0.78)))
            .overlay(Rectangle().strokeBorder(Color.white.opacity(0.08)))
    }
}

/// Transparent AppKit view on top of a tile that reports left and right clicks separately
/// (SwiftUI's tap gesture only sees the left button) plus hover and press state.
struct ClickCatcher: NSViewRepresentable {
    let onHover: (Bool) -> Void
    let onPress: (Bool) -> Void
    let onLeft: () -> Void
    let onRight: () -> Void

    func makeNSView(context: Context) -> ClickView { ClickView() }
    func updateNSView(_ v: ClickView, context: Context) {
        v.onHover = onHover; v.onPress = onPress; v.onLeft = onLeft; v.onRight = onRight
    }

    final class ClickView: NSView {
        var onHover: (Bool) -> Void = { _ in }
        var onPress: (Bool) -> Void = { _ in }
        var onLeft: () -> Void = {}
        var onRight: () -> Void = {}

        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

        override func updateTrackingAreas() {
            super.updateTrackingAreas()
            trackingAreas.forEach(removeTrackingArea)
            addTrackingArea(NSTrackingArea(rect: .zero, options: [.mouseEnteredAndExited, .activeAlways, .inVisibleRect],
                                           owner: self))
        }
        override func mouseEntered(with event: NSEvent) { onHover(true) }
        override func mouseExited(with event: NSEvent) { onHover(false); onPress(false) }

        private func inside(_ e: NSEvent) -> Bool { bounds.contains(convert(e.locationInWindow, from: nil)) }

        override func mouseDown(with event: NSEvent) { onPress(true) }
        override func mouseUp(with event: NSEvent) { onPress(false); if inside(event) { onLeft() } }
        override func rightMouseDown(with event: NSEvent) { onPress(true) }
        override func rightMouseUp(with event: NSEvent) { onPress(false); if inside(event) { onRight() } }
        override func menu(for event: NSEvent) -> NSMenu? { nil }
    }
}

private struct RecPill: View {
    let text: String
    @State private var blink = false
    var body: some View {
        HStack(spacing: Theme.s(6)) {
            Circle().fill(Theme.record).frame(width: Theme.s(7), height: Theme.s(7)).opacity(blink ? 0.2 : 1)
            Text(text).font(Theme.mono(12, .bold))
        }
        .padding(.horizontal, Theme.s(10)).padding(.vertical, Theme.s(4))
        .background(Capsule().fill(Theme.record.opacity(0.22)))
        .foregroundStyle(Theme.record)
        .onAppear { withAnimation(.easeInOut(duration: 0.5).repeatForever()) { blink = true } }
    }
}

struct CircleButton: View {
    let icon: String
    let action: () -> Void
    @State private var hover = false
    var body: some View {
        Button(action: action) {
            Image(systemName: icon).font(.system(size: Theme.s(11), weight: .heavy))
                .frame(width: Theme.s(28), height: Theme.s(28))
                .background(Circle().fill(Color.white.opacity(hover ? 0.16 : 0.09)))
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// "Save more": longer parts of a long replay. Nothing at all while there's no more than the usual replay to save.
struct SaveMoreMenu: View {
    @ObservedObject private var c = Controller.shared

    var body: some View {
        let longer = c.longerSaves()
        if !longer.isEmpty {
            Menu("Save more…") { ForEach(longer) { l in Button(l.title) { c.save(l) } } }
                .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
        }
    }
}

struct Chip: View {
    let title: String?
    let icon: String
    let action: () -> Void
    @State private var hover = false
    @Environment(\.squareChrome) private var square
    var body: some View {
        Button(action: action) {
            HStack(spacing: Theme.s(6)) {
                Image(systemName: icon).font(.system(size: Theme.s(12), weight: .semibold))
                if let title { Text(title).font(Theme.font(12, .medium)) }
            }
            .padding(.horizontal, Theme.s(title == nil ? 9 : 12)).padding(.vertical, Theme.s(7))
            .background(RoundedRectangle(cornerRadius: square ? 0 : Theme.s(20)).fill(Color.white.opacity(hover ? 0.16 : 0.09)))
        }
        .buttonStyle(.plain)
        .onHover { hover = $0 }
    }
}

/// An SF Symbol, or Rewind's replay icon for names made by `ReplayIcon.name(seconds:)`.
struct IconGlyph: View {
    let name: String
    let size: CGFloat
    let weight: Font.Weight

    var body: some View {
        if let seconds = ReplayIcon.seconds(from: name) {
            ReplayIcon(seconds: seconds, size: size, weight: weight)
        } else {
            Image(systemName: name).font(.system(size: size, weight: weight))
        }
    }
}

/// A rewind arrow with the replay length inside it ("30", "2m"), like SF Symbols' gobackward.30 but for any length.
struct ReplayIcon: View {
    let seconds: Int
    let size: CGFloat
    let weight: Font.Weight

    static func name(seconds: Int) -> String { "rewind.replay:\(seconds)" }
    static func seconds(from name: String) -> Int? {
        name.hasPrefix("rewind.replay:") ? Int(name.dropFirst("rewind.replay:".count)) : nil
    }

    private var label: String {
        if seconds < 60 { return "\(seconds)" }
        if seconds % 60 == 0 { return "\(seconds / 60)m" }
        return formatDuration(Double(seconds))
    }

    var body: some View {
        ZStack {
            Image(systemName: "gobackward").font(.system(size: size, weight: weight))
            Text(label)
                .font(.system(size: size * (label.count > 2 ? 0.36 : 0.44), weight: .heavy, design: .rounded))
                .monospacedDigit()
                .lineLimit(1).minimumScaleFactor(0.6)
                .frame(width: size * 0.66)
                .offset(y: size * 0.06)
        }
    }
}
