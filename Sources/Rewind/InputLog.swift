import AppKit
import CoreImage
import CoreMedia

/// The keys the input overlay knows. No other key is ever looked at.
enum InputKey: Int, CaseIterable {
    case q, w, e, r, a, s, d, f, shift, ctrl, space, left, right
    var bit: UInt16 { 1 << UInt16(rawValue) }

    /// Mac key codes (both Shifts and Controls count).
    var codes: [CGKeyCode] {
        switch self {
        case .q: [12]; case .w: [13]; case .e: [14]; case .r: [15]
        case .a: [0]; case .s: [1]; case .d: [2]; case .f: [3]
        case .shift: [56, 60]; case .ctrl: [59, 62]; case .space: [49]
        case .left, .right: []
        }
    }
}

/// What was held down during a clip, as changes: at `t` seconds into it, the keys became `mask`.
/// Kept in the clip's `inputs` tag as "milliseconds since the last change.mask", in base 36.
struct InputTrack: Equatable {
    struct Change: Equatable { var t: Double; var mask: UInt16 }
    var changes: [Change]

    init(_ changes: [Change]) { self.changes = changes }

    init?(_ text: String) {
        var ms = 0
        changes = []
        for part in text.split(separator: ",") {
            let p = part.split(separator: ".")
            guard p.count == 2, let d = Int(p[0], radix: 36), let m = UInt16(p[1], radix: 36) else { return nil }
            ms += d
            changes.append(Change(t: Double(ms) / 1000, mask: m))
        }
        if changes.isEmpty { return nil }
    }

    var text: String {
        var last = 0
        return changes.map { c in
            let ms = max(Int((c.t * 1000).rounded()), last)
            defer { last = ms }
            return String(ms - last, radix: 36) + "." + String(c.mask, radix: 36)
        }.joined(separator: ",")
    }

    func mask(at t: Double) -> UInt16 {
        var lo = 0, hi = changes.count // the last change at or before t
        while lo < hi { let m = (lo + hi) / 2; if changes[m].t <= t + 0.0005 { lo = m + 1 } else { hi = m } }
        return lo == 0 ? 0 : changes[lo - 1].mask
    }

    /// The part from `start` to `end`, timed from `start`. Nil when nothing was pressed in it.
    func part(from start: Double, to end: Double) -> InputTrack? {
        var out = [Change(t: 0, mask: mask(at: start))]
        out += changes.filter { $0.t > start && $0.t < end }.map { Change(t: $0.t - start, mask: $0.mask) }
        return out.allSatisfy { $0.mask == 0 } ? nil : InputTrack(out)
    }
}

/// Notes which of InputKey's keys are down, 125 times a second, while a game is in front (Settings → Capture).
/// It asks macOS for the keys' state instead of listening to typing.
final class InputRecorder: @unchecked Sendable {
    static let shared = InputRecorder()
    private let lock = NSLock()
    private var changes: [InputTrack.Change] = [] // timed on the capture clock
    private var timer: DispatchSourceTimer?
    private var _watching = false
    /// What a save can still ask for: this many seconds back, and everything since a recording started.
    private var keepSeconds = 120.0, keepSince: Double?

    static var now: Double { CMClockGetTime(CMClockGetHostTimeClock()).seconds }

    /// A game is in front (and the overlay isn't): off, everything counts as released.
    var watching: Bool {
        get { lock.lock(); defer { lock.unlock() }; return _watching }
        set { lock.lock(); _watching = newValue; lock.unlock() }
    }

    /// `seconds`: the replay length. `since`: when the recording in progress started, on the capture clock.
    func keep(seconds: Double, since: Double?) { lock.lock(); keepSeconds = seconds; keepSince = since; lock.unlock() }

    func start() {
        guard timer == nil else { return }
        let t = DispatchSource.makeTimerSource(queue: DispatchQueue(label: "rewind.inputs", qos: .userInteractive))
        t.schedule(deadline: .now(), repeating: .milliseconds(8), leeway: .milliseconds(1))
        t.setEventHandler { [weak self] in self?.note(Self.pressed(), at: Self.now) }
        t.resume()
        timer = t
    }

    func stop() {
        timer?.cancel()
        timer = nil
        lock.lock(); changes = []; lock.unlock()
    }

    func note(_ mask: UInt16, at t: Double) {
        lock.lock(); defer { lock.unlock() }
        let mask = _watching ? mask : 0
        guard mask != changes.last?.mask ?? 0 else { return }
        changes.append(.init(t: t, mask: mask))
        let old = min(t - keepSeconds - 30, keepSince ?? .infinity)
        if changes.count % 256 == 0, let i = changes.lastIndex(where: { $0.t <= old }), i > 0 { changes.removeFirst(i) }
    }

    func track(from start: Double, to end: Double) -> InputTrack? {
        lock.lock(); let all = changes; lock.unlock()
        return InputTrack(all).part(from: start, to: end)
    }

    private static func pressed() -> UInt16 {
        var m: UInt16 = 0
        for k in InputKey.allCases where k.codes.contains(where: { CGEventSource.keyState(.combinedSessionState, key: $0) }) { m |= k.bit }
        if CGEventSource.buttonState(.combinedSessionState, button: .left) { m |= InputKey.left.bit }
        if CGEventSource.buttonState(.combinedSessionState, button: .right) { m |= InputKey.right.bit }
        return m
    }

    /// Games say so in their app's category. Apps without one (Minecraft's Java, many ports) count too, Apple's don't.
    @MainActor static func isGame(_ app: NSRunningApplication?) -> Bool {
        guard let app, app.processIdentifier != ProcessInfo.processInfo.processIdentifier else { return false }
        if AppTarget.key(for: app) == Settings.shared.captureAppID { return true }
        if let category = app.bundleURL.flatMap({ Bundle(url: $0) })?.infoDictionary?["LSApplicationCategoryType"] as? String, !category.isEmpty {
            return category.contains("games")
        }
        return !(app.bundleIdentifier ?? "").hasPrefix("com.apple.")
    }
}

extension InputRecorder {
    /// Stricter than `isGame`, as this decides what's written to the drive: an app that doesn't say it's a game has to be
    /// the one picked in Settings, or fill the captured screen with "Treat fullscreen apps as games" on.
    @MainActor static func isGameForLongReplay(_ app: NSRunningApplication?, fullscreen: Bool? = nil) -> Bool {
        guard let app, app.processIdentifier != ProcessInfo.processInfo.processIdentifier else { return false }
        let s = Settings.shared
        if AppTarget.key(for: app) == s.captureAppID || s.gameSettings[AppTarget.key(for: app)] != nil { return true }
        let category = app.bundleURL.flatMap { Bundle(url: $0) }?.infoDictionary?["LSApplicationCategoryType"] as? String
        return category?.contains("games") == true || (fullscreen ?? s.fullscreenAppsAreGames) && fillsScreen(app.processIdentifier, display: Displays.resolve(s.displayID))
    }

    /// A window of `pid` covers the display, and the menu bar isn't showing there. Below a notch counts as covering it.
    @MainActor static func fillsScreen(_ pid: pid_t, display: UInt32) -> Bool {
        let screen = CGDisplayBounds(display)
        let notch = NSScreen.screens.first { ($0.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value == display }?.safeAreaInsets.top ?? 0
        let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[CFString: Any]] ?? []
        var covered = false
        for w in windows {
            guard let bounds = (w[kCGWindowBounds] as? NSDictionary).flatMap({ CGRect(dictionaryRepresentation: $0) }), screen.intersects(bounds),
                  let layer = w[kCGWindowLayer] as? Int else { continue }
            if layer == Int(CGWindowLevelForKey(.mainMenuWindow)), bounds.width >= screen.width, bounds.minY <= screen.minY { return false }
            if w[kCGWindowOwnerPID] as? pid_t == pid, bounds.width >= screen.width, bounds.height >= screen.height - notch { covered = true }
        }
        return covered
    }
}

/// Draws the keys onto video frames, bottom left.
final class InputPainter {
    private let track: InputTrack
    private let context = CIContext(options: [.workingColorSpace: NSNull(), .cacheIntermediates: false])
    private var pictures: [UInt16: CIImage] = [:]
    private var pool: CVPixelBufferPool?

    init(_ track: InputTrack) { self.track = track }

    /// A copy of the frame with the keys held at `t` drawn on.
    func paint(_ frame: CVPixelBuffer, at t: Double) -> CVPixelBuffer? {
        let w = CVPixelBufferGetWidth(frame), h = CVPixelBufferGetHeight(frame)
        if pool == nil {
            CVPixelBufferPoolCreate(nil, nil, [
                kCVPixelBufferPixelFormatTypeKey: CVPixelBufferGetPixelFormatType(frame),
                kCVPixelBufferWidthKey: w, kCVPixelBufferHeightKey: h, kCVPixelBufferIOSurfacePropertiesKey: [:],
            ] as CFDictionary, &pool)
        }
        var out: CVPixelBuffer?
        guard let pool, CVPixelBufferPoolCreatePixelBuffer(nil, pool, &out) == kCVReturnSuccess, let out else { return nil }
        CVBufferPropagateAttachments(frame, out)
        let mask = track.mask(at: t)
        let unit = CGFloat(min(w, h)) * 0.05
        let keys = pictures[mask] ?? Self.draw(mask, unit: unit).map {
            CIImage(cgImage: $0, options: [.colorSpace: NSNull()]).transformed(by: .init(translationX: (unit * 0.8).rounded(), y: (unit * 0.8).rounded()))
        }
        pictures[mask] = keys
        let base = CIImage(cvPixelBuffer: frame, options: [.colorSpace: NSNull()])
        context.render(keys?.composited(over: base) ?? base, to: out, bounds: base.extent, colorSpace: nil)
        return out
    }

    /// Q W E R / A S D F / Shift Ctrl Space, and a mouse with its two buttons. `unit` is one key's size.
    static func draw(_ mask: UInt16, unit u: CGFloat) -> CGImage? {
        let gap = u * 0.12, step = u + gap
        let width = step * 4 + u * 1.5, height = step * 3
        guard let g = CGContext(data: nil, width: Int(width.rounded(.up)), height: Int(height.rounded(.up)), bitsPerComponent: 8, bytesPerRow: 0,
                                space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        func box(_ r: CGRect, _ key: InputKey, _ label: String, path: CGPath? = nil) {
            let on = mask & key.bit != 0
            let shape = path ?? CGPath(roundedRect: r, cornerWidth: u * 0.18, cornerHeight: u * 0.18, transform: nil)
            g.addPath(shape); g.setFillColor(on ? CGColor(gray: 1, alpha: 0.92) : CGColor(gray: 0, alpha: 0.45)); g.fillPath()
            g.addPath(shape); g.setStrokeColor(CGColor(gray: 1, alpha: 0.55)); g.setLineWidth(u * 0.04); g.strokePath()
            guard !label.isEmpty else { return }
            let font = CTFontCreateUIFontForLanguage(.emphasizedSystem, label.count > 1 ? u * 0.28 : u * 0.46, nil)!
            let text = NSAttributedString(string: label, attributes: [
                NSAttributedString.Key(kCTFontAttributeName as String): font,
                NSAttributedString.Key(kCTForegroundColorAttributeName as String): on ? CGColor(gray: 0, alpha: 1) : CGColor(gray: 1, alpha: 0.95),
            ])
            let line = CTLineCreateWithAttributedString(text), b = CTLineGetBoundsWithOptions(line, .useGlyphPathBounds)
            g.textPosition = CGPoint(x: r.midX - b.midX, y: r.midY - b.midY)
            CTLineDraw(line, g)
        }
        let top: [(InputKey, String)] = [(.q, "Q"), (.w, "W"), (.e, "E"), (.r, "R")]
        let middle: [(InputKey, String)] = [(.a, "A"), (.s, "S"), (.d, "D"), (.f, "F")]
        let inset = u * 0.03
        for (i, k) in top.enumerated() { box(CGRect(x: CGFloat(i) * step + inset, y: step * 2, width: u, height: u - inset), k.0, k.1) }
        for (i, k) in middle.enumerated() { box(CGRect(x: CGFloat(i) * step + inset, y: step, width: u, height: u), k.0, k.1) }
        box(CGRect(x: inset, y: inset, width: u, height: u), .shift, "Shift")
        box(CGRect(x: step + inset, y: inset, width: u, height: u), .ctrl, "Ctrl")
        box(CGRect(x: step * 2 + inset, y: inset, width: u * 2 + gap, height: u), .space, "Space")
        // Mouse: a rounded body whose top halves are the buttons.
        let body = CGRect(x: step * 4 + gap, y: step * 0.75, width: u * 1.3, height: step * 1.9), r = u * 0.62
        let half = body.height * 0.42
        g.addPath(CGPath(roundedRect: body, cornerWidth: r, cornerHeight: r, transform: nil))
        g.setFillColor(CGColor(gray: 0, alpha: 0.45)); g.fillPath()
        for (key, minX) in [(InputKey.left, body.minX), (.right, body.midX)] {
            g.saveGState()
            g.addPath(CGPath(roundedRect: body, cornerWidth: r, cornerHeight: r, transform: nil)); g.clip()
            box(.zero, key, "", path: CGPath(rect: CGRect(x: minX, y: body.maxY - half, width: body.width / 2, height: half), transform: nil))
            g.restoreGState()
        }
        g.addPath(CGPath(roundedRect: body, cornerWidth: r, cornerHeight: r, transform: nil))
        g.setStrokeColor(CGColor(gray: 1, alpha: 0.55)); g.setLineWidth(u * 0.04); g.strokePath()
        return g.makeImage()
    }
}
