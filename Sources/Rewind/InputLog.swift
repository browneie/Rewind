import AppKit
import CoreImage
import CoreMedia

/// The keys the input overlay knows; Settings → Add-ons picks which of them are looked at. Their order is their bit in a
/// clip's notes, so new ones go at the end. (The Windows app's InputLog.cs is the same.)
enum InputKey: Int, CaseIterable {
    case q, w, e, r, a, s, d, f, shift, ctrl, space, left, right
    case z, x, c, v, t, g, b, tab, alt, one, two, three, four, five, middle, back, forward
    var bit: UInt32 { 1 << UInt32(rawValue) }

    static let usual: UInt32 = 0x1FFF // Q to Right
    static let mouse: [InputKey] = [.left, .right, .middle, .back, .forward]

    /// Mac key codes (both Shifts, Controls and Options count).
    var codes: [CGKeyCode] {
        switch self {
        case .q: [12]; case .w: [13]; case .e: [14]; case .r: [15]; case .t: [17]
        case .a: [0]; case .s: [1]; case .d: [2]; case .f: [3]; case .g: [5]
        case .z: [6]; case .x: [7]; case .c: [8]; case .v: [9]; case .b: [11]
        case .one: [18]; case .two: [19]; case .three: [20]; case .four: [21]; case .five: [23]
        case .shift: [56, 60]; case .ctrl: [59, 62]; case .alt: [58, 61]; case .space: [49]; case .tab: [48]
        case .left, .right, .middle, .back, .forward: []
        }
    }

    var button: CGMouseButton? {
        switch self {
        case .left: .left; case .right: .right; case .middle: .center
        case .back: CGMouseButton(rawValue: 3); case .forward: CGMouseButton(rawValue: 4)
        default: nil
        }
    }

    /// On the drawn key.
    var label: String {
        switch self {
        case .shift: "Shift"; case .ctrl: "Ctrl"; case .alt: "Opt"; case .space: "Space"; case .tab: "Tab"
        case .one: "1"; case .two: "2"; case .three: "3"; case .four: "4"; case .five: "5"
        case .left: "Left click"; case .right: "Right click"; case .middle: "Middle click"; case .back: "Back"; case .forward: "Forward"
        default: "\(self)".uppercased()
        }
    }
}

/// Where on the clip the keys are drawn.
enum InputPlace: String, CaseIterable {
    case bottomLeft, bottomMiddle, bottomRight, topLeft, topRight
    var label: String {
        switch self {
        case .bottomLeft: "Bottom left"; case .bottomMiddle: "Bottom middle"; case .bottomRight: "Bottom right"
        case .topLeft: "Top left"; case .topRight: "Top right"
        }
    }

    /// The top left corner of a picture of `size` in a frame of `frame`, `margin` from the edges.
    func corner(_ size: CGSize, in frame: CGSize, margin: CGFloat) -> CGPoint {
        let right = frame.width - size.width - margin, bottom = frame.height - size.height - margin
        return switch self {
        case .bottomLeft: CGPoint(x: margin, y: bottom)
        case .bottomMiddle: CGPoint(x: (frame.width - size.width) / 2, y: bottom)
        case .bottomRight: CGPoint(x: right, y: bottom)
        case .topLeft: CGPoint(x: margin, y: margin)
        case .topRight: CGPoint(x: right, y: margin)
        }
    }
}

/// Where each key sits, in keys from the top left, for whichever ones are shown. (The Windows app has the same rule.)
struct InputLayout {
    struct Key: Equatable { var key: InputKey; var x, y, width: Double }
    private(set) var keys: [Key] = []
    private(set) var columns = 0.0, rows = 0.0
    let mouse: Bool

    init(_ shown: UInt32) {
        func has(_ k: InputKey) -> Bool { shown & k.bit != 0 }
        mouse = InputKey.mouse.contains(where: has)
        let letters: [[InputKey]] = [[.one, .two, .three, .four, .five], [.q, .w, .e, .r, .t], [.a, .s, .d, .f, .g], [.z, .x, .c, .v, .b]]
        let shiftUp = letters[3].contains(where: has) // Shift is beside Z when that row is there, else beside Ctrl
        var grid: [[Key]] = letters.enumerated().map { y, row in
            var line = row.enumerated().filter { has($1) }.map { Key(key: $1, x: Double($0), y: 0, width: 1) }
            if y == 1, has(.tab) { line.insert(Key(key: .tab, x: -1, y: 0, width: 1), at: 0) }
            if y == 3, shiftUp, has(.shift) { line.insert(Key(key: .shift, x: -1, y: 0, width: 1), at: 0) }
            return line
        }.filter { !$0.isEmpty }
        let left = grid.joined().map(\.x).min() ?? 0
        columns = (grid.joined().map { $0.x - left + 1 }).max() ?? 0
        var last: [Key] = []
        for k in [InputKey.shift, .ctrl, .alt] where has(k) && !(k == .shift && shiftUp) { last.append(Key(key: k, x: left + Double(last.count), y: 0, width: 1)) }
        if has(.space) { last.append(Key(key: .space, x: left + Double(last.count), y: 0, width: max(2, columns - Double(last.count)))) }
        if !last.isEmpty { grid.append(last) }
        columns = max(columns, last.map { $0.x - left + $0.width }.max() ?? 0)
        rows = Double(grid.count)
        keys = grid.enumerated().flatMap { y, row in row.map { Key(key: $0.key, x: $0.x - left, y: Double(y), width: $0.width) } }
    }
}

/// What to draw on a saved clip, and where.
struct InputOverlay {
    var track: InputTrack
    var keys = InputKey.usual
    var place = InputPlace.bottomLeft
}

/// What was held down during a clip, as changes: at `t` seconds into it, the keys became `mask`.
/// Kept in the clip's `inputs` tag as "milliseconds since the last change.mask", in base 36.
struct InputTrack: Equatable {
    struct Change: Equatable { var t: Double; var mask: UInt32 }
    var changes: [Change]

    init(_ changes: [Change]) { self.changes = changes }

    init?(_ text: String) {
        var ms = 0
        changes = []
        for part in text.split(separator: ",") {
            let p = part.split(separator: ".")
            guard p.count == 2, let d = Int(p[0], radix: 36), let m = UInt32(p[1], radix: 36) else { return nil }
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

    /// The same keys for a part that starts at `from` and plays `speed` times as fast.
    func paced(from: Double, speed: Double) -> InputTrack { InputTrack(changes.map { Change(t: ($0.t - from) / speed, mask: $0.mask) }) }

    func mask(at t: Double) -> UInt32 {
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

/// Notes which of the chosen keys are down, 125 times a second, while a game is in front (Settings → Add-ons).
/// It asks macOS for the keys' state instead of listening to typing.
final class InputRecorder: @unchecked Sendable {
    static let shared = InputRecorder()
    private let lock = NSLock()
    private var changes: [InputTrack.Change] = [] // timed on the capture clock
    private var timer: DispatchSourceTimer?
    private var _watching = false
    /// What a save can still ask for: this many seconds back, and everything since a recording started.
    private var keepSeconds = 120.0, keepSince: Double?
    private var chosen = InputKey.usual
    /// The only keys that are looked at.
    var keys: UInt32 {
        get { lock.lock(); defer { lock.unlock() }; return chosen }
        set { lock.lock(); chosen = newValue; lock.unlock() }
    }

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
        t.setEventHandler { [weak self] in guard let self else { return }; self.note(Self.pressed(self.keys), at: Self.now) }
        t.resume()
        timer = t
    }

    func stop() {
        timer?.cancel()
        timer = nil
        lock.lock(); changes = []; lock.unlock()
    }

    func note(_ mask: UInt32, at t: Double) {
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

    private static func pressed(_ keys: UInt32) -> UInt32 {
        var m: UInt32 = 0
        for k in InputKey.allCases where keys & k.bit != 0 {
            if k.codes.contains(where: { CGEventSource.keyState(.combinedSessionState, key: $0) }) { m |= k.bit }
            if let b = k.button, CGEventSource.buttonState(.combinedSessionState, button: b) { m |= k.bit }
        }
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
    /// the one picked in Settings, have its own settings there, or fill the captured screen with "Treat fullscreen apps as games" on.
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

/// Draws the keys onto video frames.
final class InputPainter {
    private let overlay: InputOverlay
    private let context = CIContext(options: [.workingColorSpace: NSNull(), .cacheIntermediates: false])
    private var pictures: [UInt32: CIImage] = [:]
    private var pool: CVPixelBufferPool?

    init(_ overlay: InputOverlay) { self.overlay = overlay }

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
        let mask = overlay.track.mask(at: t) & overlay.keys
        let unit = CGFloat(min(w, h)) * 0.05
        let keys = pictures[mask] ?? Self.draw(mask, of: overlay.keys, unit: unit).map {
            let at = overlay.place.corner(CGSize(width: $0.width, height: $0.height), in: CGSize(width: w, height: h), margin: (unit * 0.8).rounded())
            return CIImage(cgImage: $0, options: [.colorSpace: NSNull()]).transformed(by: .init(translationX: at.x.rounded(), y: (CGFloat(h - $0.height) - at.y).rounded()))
        }
        pictures[mask] = keys
        let base = CIImage(cvPixelBuffer: frame, options: [.colorSpace: NSNull()])
        context.render(keys?.composited(over: base) ?? base, to: out, bounds: base.extent, colorSpace: nil)
        return out
    }

    /// The keys in `shown`, with the ones in `mask` pressed, and a mouse if any of its buttons are shown. `unit` is one key's size.
    static func draw(_ mask: UInt32, of shown: UInt32, unit u: CGFloat) -> CGImage? {
        let layout = InputLayout(shown), gap = u * 0.12, step = u + gap, inset = u * 0.03
        let rows = max(layout.rows, layout.mouse ? 2 : 0), top = (rows - layout.rows) / 2 * step
        let width = step * layout.columns + (layout.mouse ? u * 1.5 : 0), height = step * rows
        guard width > 0, height > 0,
              let g = CGContext(data: nil, width: Int(width.rounded(.up)), height: Int(height.rounded(.up)), bitsPerComponent: 8, bytesPerRow: 0,
                                space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        let on = CGColor(gray: 1, alpha: 0.92), off = CGColor(gray: 0, alpha: 0.45), edge = CGColor(gray: 1, alpha: 0.55)
        g.setStrokeColor(edge); g.setLineWidth(u * 0.04)
        for k in layout.keys {
            let down = mask & k.key.bit != 0, label = k.key.label
            let r = CGRect(x: k.x * step + inset, y: height - top - (k.y + 1) * step + inset, width: k.width * step - gap, height: u)
            let shape = CGPath(roundedRect: r, cornerWidth: u * 0.18, cornerHeight: u * 0.18, transform: nil)
            g.addPath(shape); g.setFillColor(down ? on : off); g.fillPath()
            g.addPath(shape); g.strokePath()
            let font = CTFontCreateUIFontForLanguage(.emphasizedSystem, label.count > 1 ? u * 0.28 : u * 0.46, nil)!
            let text = NSAttributedString(string: label, attributes: [
                NSAttributedString.Key(kCTFontAttributeName as String): font,
                NSAttributedString.Key(kCTForegroundColorAttributeName as String): down ? CGColor(gray: 0, alpha: 1) : CGColor(gray: 1, alpha: 0.95),
            ])
            let line = CTLineCreateWithAttributedString(text), b = CTLineGetBoundsWithOptions(line, .useGlyphPathBounds)
            g.textPosition = CGPoint(x: r.midX - b.midX, y: r.midY - b.midY)
            CTLineDraw(line, g)
        }
        guard layout.mouse else { return g.makeImage() }
        // Mouse: a rounded body whose top halves are the buttons.
        let body = CGRect(x: step * layout.columns + gap, y: height - min(0.35, (rows - 1.9) / 2) * step - step * 1.9, width: u * 1.3, height: step * 1.9), r = u * 0.62
        let half = body.height * 0.42
        let outline = CGPath(roundedRect: body, cornerWidth: r, cornerHeight: r, transform: nil)
        g.addPath(outline); g.setFillColor(off); g.fillPath()
        g.saveGState()
        g.addPath(outline); g.clip()
        func button(_ key: InputKey, _ r: CGRect) {
            guard shown & key.bit != 0 else { return }
            if mask & key.bit != 0 { g.setFillColor(on); g.fill(r) }
            g.stroke(r)
        }
        button(.left, CGRect(x: body.minX, y: body.maxY - half, width: body.width / 2, height: half))
        button(.right, CGRect(x: body.midX, y: body.maxY - half, width: body.width / 2, height: half))
        // The side buttons, on the left below the others, and the wheel between them.
        button(.forward, CGRect(x: body.minX, y: body.maxY - half - u * 0.46, width: u * 0.28, height: u * 0.36))
        button(.back, CGRect(x: body.minX, y: body.maxY - half - u * 0.88, width: u * 0.28, height: u * 0.36))
        if shown & InputKey.middle.bit != 0 { g.setFillColor(CGColor(gray: 0, alpha: 0.8)); g.fill(CGRect(x: body.midX - u * 0.13, y: body.maxY - half + u * 0.12, width: u * 0.26, height: u * 0.46)) }
        button(.middle, CGRect(x: body.midX - u * 0.13, y: body.maxY - half + u * 0.12, width: u * 0.26, height: u * 0.46))
        g.restoreGState()
        g.addPath(outline); g.strokePath()
        return g.makeImage()
    }
}
