import Foundation

/// One of f0e blur's settings, by the name it has in blur's config files.
/// (The Windows app's BlurPreset.cs has the same list.)
struct BlurOption: Identifiable {
    enum Kind {
        case toggle, slider(ClosedRange<Double>, step: Double), choice([String])
        /// Frames a second, or times the clip's own: "1200" or "5x".
        case rate
        /// Typed in, when it matches.
        case text(String)
    }
    let key: String, title: String
    var hint = ""
    let kind: Kind
    /// What blur itself uses when a config doesn't say.
    let initial: String
    var shown: (BlurPreset) -> Bool = { _ in true }
    var id: String { key }

    static let weightings = ["equal", "gaussian_sym", "vegas", "pyramid", "gaussian", "ascending", "descending", "gaussian_reverse"]
    private static let json = #"^(\{.*\})?$"#

    static let groups: [(title: String, options: [BlurOption])] = [
        ("Blur", [
            .init(key: "blur", title: "Blur", kind: .toggle, initial: "true"),
            .init(key: "blur amount", title: "Amount", kind: .slider(0...2, step: 0.01), initial: "1") { $0.on("blur") },
            .init(key: "blur output fps", title: "Output fps", kind: .slider(0...120, step: 1), initial: "60") { $0.on("blur") },
            .init(key: "blur weighting", title: "Weighting", kind: .choice(weightings), initial: "equal") { $0.on("blur") },
            .init(key: "blur gamma", title: "Gamma", kind: .slider(1...10, step: 0.01), initial: "1") { $0.on("blur") },
        ]),
        ("Interpolation", [
            .init(key: "interpolate", title: "Interpolation", hint: "Makes up frames in between, so the blur is smooth", kind: .toggle, initial: "true"),
            .init(key: "interpolated fps", title: "Interpolated fps", hint: "More takes longer", kind: .rate, initial: "1200") { $0.on("interpolate") },
            .init(key: "interpolation method", title: "Method", hint: "rife is slower", kind: .choice(["svp", "rife"]), initial: "svp") { $0.on("interpolate") },
            .init(key: "pre-interpolate", title: "Pre-interpolation", hint: "Some frames with rife first, the rest with svp", kind: .toggle, initial: "false") { $0.usesSvp },
            .init(key: "pre-interpolated fps", title: "Pre-interpolated fps", kind: .rate, initial: "360") { $0.usesSvp && $0.on("pre-interpolate") },
        ]),
        ("Deduplication", [
            .init(key: "deduplicate", title: "Deduplicate", hint: "Fills in frames the game repeated", kind: .toggle, initial: "true"),
            .init(key: "deduplicate method", title: "Method", kind: .choice(["svp", "rife", "old"]), initial: "svp") { $0.on("deduplicate") },
        ]),
        ("Graphics card", [
            .init(key: "gpu decoding", title: "GPU decoding", kind: .toggle, initial: "true"),
            // "gpu interpolation" is left on: svp can't do without it on Apple silicon.
        ]),
        ("Timescale", [
            .init(key: "timescale", title: "Timescale", hint: "Speeds the clip up or slows it down", kind: .toggle, initial: "false"),
            .init(key: "input timescale", title: "Input timescale", kind: .slider(0.25...2, step: 0.01), initial: "1") { $0.on("timescale") },
            .init(key: "output timescale", title: "Output timescale", kind: .slider(0.25...2, step: 0.01), initial: "1") { $0.on("timescale") },
            .init(key: "adjust timescaled audio pitch", title: "Change the pitch too", kind: .toggle, initial: "false") { $0.on("timescale") },
        ]),
        ("Filters", [
            .init(key: "filters", title: "Filters", kind: .toggle, initial: "false"),
            .init(key: "brightness", title: "Brightness", kind: .slider(0...2, step: 0.01), initial: "1") { $0.on("filters") },
            .init(key: "saturation", title: "Saturation", kind: .slider(0...2, step: 0.01), initial: "1") { $0.on("filters") },
            .init(key: "contrast", title: "Contrast", kind: .slider(0...2, step: 0.01), initial: "1") { $0.on("filters") },
        ]),
        ("Advanced", [.init(key: "advanced", title: "Advanced", kind: .toggle, initial: "false")] + advanced),
    ]

    /// These only count while "advanced" is on.
    static let advanced: [BlurOption] = [
        .init(key: "deduplicate range", title: "Deduplicate range", hint: "-1 is no limit", kind: .slider(-1...10, step: 1), initial: "2") { $0.on("advanced") },
        .init(key: "deduplicate threshold", title: "Deduplicate threshold", kind: .text(#"^[0-9]*\.?[0-9]+$"#), initial: "0.001") { $0.on("advanced") },
        .init(key: "svp interpolation preset", title: "SVP preset", kind: .choice(["weak", "film", "smooth", "animation", "default", "test"]), initial: "weak") { $0.on("advanced") },
        .init(key: "svp interpolation algorithm", title: "SVP algorithm", kind: .choice(["1", "2", "11", "13", "21", "23"]), initial: "13") { $0.on("advanced") },
        .init(key: "interpolation block size", title: "Block size", kind: .choice(["4", "8", "16", "32"]), initial: "8") { $0.on("advanced") },
        .init(key: "interpolation mask area", title: "Mask area", kind: .slider(0...500, step: 1), initial: "0") { $0.on("advanced") },
        .init(key: "rife model", title: "RIFE model", kind: .text(#"^[A-Za-z0-9][A-Za-z0-9._-]*$"#), initial: "rife-v4.26_ensembleFalse") { $0.on("advanced") },
        .init(key: "blur weighting gaussian std dev", title: "Gaussian std dev", kind: .slider(0.01...10, step: 0.01), initial: "1") { $0.on("advanced") },
        .init(key: "blur weighting gaussian mean", title: "Gaussian mean", kind: .slider(0...2, step: 0.01), initial: "2") { $0.on("advanced") },
        .init(key: "blur weighting gaussian bound", title: "Gaussian bound", kind: .text(#"^\[ *-?[0-9]+(\.[0-9]+)? *, *-?[0-9]+(\.[0-9]+)? *\]$"#), initial: "[0,2]") { $0.on("advanced") },
        .init(key: "manual svp", title: "Manual SVP", kind: .toggle, initial: "false") { $0.on("advanced") },
        .init(key: "super string", title: "Super string", kind: .text(json), initial: "") { $0.on("advanced") && $0.on("manual svp") },
        .init(key: "vectors string", title: "Vectors string", kind: .text(json), initial: "") { $0.on("advanced") && $0.on("manual svp") },
        .init(key: "smooth string", title: "Smooth string", kind: .text(json), initial: "") { $0.on("advanced") && $0.on("manual svp") },
    ]

    static let all = groups.flatMap(\.options)
    static let byKey = Dictionary(uniqueKeysWithValues: all.map { ($0.key, $0) })

    static func number(_ value: Double) -> String { String(format: "%g", locale: Locale(identifier: "en_US_POSIX"), (value * 100).rounded() / 100) }

    /// The value as blur should get it, or nil when it can't be one. Configs come from other people, so nothing else gets through.
    func clean(_ text: String) -> String? {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        func matches(_ pattern: String) -> Bool { t.count <= 2000 && t.range(of: pattern, options: .regularExpression) != nil }
        switch kind {
        case .toggle: return t == "true" || t == "false" ? t : nil
        case .choice(let options): return options.contains(t) || key == "blur weighting" && matches(#"^[0-9]{1,4}( *, *[0-9]{1,4})+$"#) ? t : nil
        case .rate: return matches(#"^[1-9][0-9]{0,4}$"#) || matches(#"^[1-9][0-9]?(\.[0-9]{1,2})?x$"#) ? t : nil
        case .text(let pattern): return matches(pattern) ? t : nil
        case .slider(let range, _):
            // blur's own sliders stop there too, but a config may go further.
            guard let v = Double(t), v.isFinite else { return nil }
            return Self.number(min(max(v, range.lowerBound), range.upperBound * (key.hasSuffix("timescale") ? 1 : 5)))
        }
    }
}

/// A named set of f0e blur's settings, picked in Trim.
struct BlurPreset: Codable, Equatable {
    var name: String
    /// Only the ones that differ from blur's own.
    var values: [String: String] = [:]

    /// "blur output fps: 0" is Rewind's own: the same as the clip.
    static let usual = [
        BlurPreset(name: "Default", values: ["blur amount": "1.6", "blur output fps": "0", "blur weighting": "gaussian_sym"]),
        BlurPreset(name: "Light", values: ["blur amount": "0.7", "blur output fps": "0", "blur weighting": "gaussian_sym"]),
        BlurPreset(name: "Heavy", values: ["blur amount": "2", "blur output fps": "60", "interpolated fps": "2400"]),
    ]

    subscript(key: String) -> String {
        get { values[key] ?? BlurOption.byKey[key]?.initial ?? "" }
        set { if let v = BlurOption.byKey[key]?.clean(newValue) { values[key] = v } }
    }
    func on(_ key: String) -> Bool { self[key] == "true" }
    var usesSvp: Bool { on("interpolate") && self["interpolation method"] != "rife" }

    private func scale(_ key: String) -> Double { on("timescale") ? Double(self[key]) ?? 1 : 1 }
    var inputScale: Double { scale("input timescale") }
    var outputScale: Double { scale("output timescale") }
    /// How much faster the saved clip plays.
    var speed: Double { outputScale / inputScale }

    /// A blur config file's settings, and what's in it that Rewind doesn't take. nil when it isn't one.
    static func read(_ config: String, name: String) -> (preset: BlurPreset, left: [String])? {
        var preset = BlurPreset(name: name), known = 0, left: [String] = []
        for line in config.split(whereSeparator: \.isNewline) {
            guard let colon = line.firstIndex(of: ":") else { continue }
            let key = line[..<colon].trimmingCharacters(in: .whitespaces), text = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
            if let option = BlurOption.byKey[key] {
                known += 1
                if let value = option.clean(text) { preset.values[key] = value } else { left.append(key) }
            } else if key == "custom ffmpeg filters", !text.isEmpty { left.append(key) }
        }
        return known > 2 ? (preset, left) : nil
    }

    /// What's written for blur to follow. Rewind changes the speed itself (F0eBlur.render), so that the sound and keys keep up.
    func config(clipFps: Int) -> String {
        let lines = BlurOption.all.filter { $0.key != "advanced" && $0.key != "timescale" && !$0.key.contains("timescale") }.map { o -> String in
            var value = !on("advanced") && BlurOption.advanced.contains { $0.key == o.key } ? o.initial : self[o.key]
            if o.key == "blur output fps", value == "0" { value = String(clipFps) }
            if case .rate = o.kind, let fps = Double(value) { value = String(max(Int((fps * outputScale).rounded()), 1)) }
            return "\(o.key): \(value)"
        }
        // Without B-frames, which the Windows app's reader doesn't know.
        return (["[blur v2.45]"] + lines + ["timescale: false", "preview: false", "advanced: true", "video container: mp4",
                "custom ffmpeg filters: -c:v libx264 -preset veryfast -crf 10 -bf 0", "debug: false"]).joined(separator: "\n") + "\n"
    }
}
