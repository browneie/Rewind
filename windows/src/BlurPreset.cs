using System.Globalization;
using System.Text.RegularExpressions;

namespace Rewind;

/// One of f0e blur's settings, by the name it has in blur's config files.
/// (The Mac app's BlurPreset.swift has the same list, without GPU interpolation.)
sealed record BlurOption(string Key, string Title, BlurOption.Kind Type, string Initial, double Min = 0, double Max = 0, double Step = 0,
                         string[]? Choices = null, string Pattern = "", string Hint = "", Func<BlurPreset, bool>? Shown = null)
{
    /// Rate: frames a second, or times the clip's own: "1200" or "5x". Text: typed in, when it matches Pattern.
    public enum Kind { Toggle, Slider, Choice, Rate, Text }

    static readonly string[] Weightings = { "equal", "gaussian_sym", "vegas", "pyramid", "gaussian", "ascending", "descending", "gaussian_reverse" };
    const string Json = @"^(\{.*\})?$";

    /// These only count while "advanced" is on.
    public static readonly BlurOption[] Advanced =
    {
        new("deduplicate range", "Deduplicate range", Kind.Slider, "2", Min: -1, Max: 10, Step: 1, Hint: "-1 is no limit", Shown: p => p.On("advanced")),
        new("deduplicate threshold", "Deduplicate threshold", Kind.Text, "0.001", Pattern: @"^[0-9]*\.?[0-9]+$", Shown: p => p.On("advanced")),
        new("svp interpolation preset", "SVP preset", Kind.Choice, "weak", Choices: new[] { "weak", "film", "smooth", "animation", "default", "test" }, Shown: p => p.On("advanced")),
        new("svp interpolation algorithm", "SVP algorithm", Kind.Choice, "13", Choices: new[] { "1", "2", "11", "13", "21", "23" }, Shown: p => p.On("advanced")),
        new("interpolation block size", "Block size", Kind.Choice, "8", Choices: new[] { "4", "8", "16", "32" }, Shown: p => p.On("advanced")),
        new("interpolation mask area", "Mask area", Kind.Slider, "0", Min: 0, Max: 500, Step: 1, Shown: p => p.On("advanced")),
        new("rife model", "RIFE model", Kind.Text, "rife-v4.26_ensembleFalse", Pattern: @"^[A-Za-z0-9][A-Za-z0-9._-]*$", Shown: p => p.On("advanced")),
        new("blur weighting gaussian std dev", "Gaussian std dev", Kind.Slider, "1", Min: 0.01, Max: 10, Step: 0.01, Shown: p => p.On("advanced")),
        new("blur weighting gaussian mean", "Gaussian mean", Kind.Slider, "2", Min: 0, Max: 2, Step: 0.01, Shown: p => p.On("advanced")),
        new("blur weighting gaussian bound", "Gaussian bound", Kind.Text, "[0,2]", Pattern: @"^\[ *-?[0-9]+(\.[0-9]+)? *, *-?[0-9]+(\.[0-9]+)? *\]$", Shown: p => p.On("advanced")),
        new("manual svp", "Manual SVP", Kind.Toggle, "false", Shown: p => p.On("advanced")),
        new("super string", "Super string", Kind.Text, "", Pattern: Json, Shown: p => p.On("advanced") && p.On("manual svp")),
        new("vectors string", "Vectors string", Kind.Text, "", Pattern: Json, Shown: p => p.On("advanced") && p.On("manual svp")),
        new("smooth string", "Smooth string", Kind.Text, "", Pattern: Json, Shown: p => p.On("advanced") && p.On("manual svp")),
    };

    public static readonly (string Title, BlurOption[] Options)[] Groups =
    {
        ("Blur", new BlurOption[]
        {
            new("blur", "Blur", Kind.Toggle, "true"),
            new("blur amount", "Amount", Kind.Slider, "1", Min: 0, Max: 2, Step: 0.01, Shown: p => p.On("blur")),
            new("blur output fps", "Output fps", Kind.Slider, "60", Min: 0, Max: 120, Step: 1, Shown: p => p.On("blur")),
            new("blur weighting", "Weighting", Kind.Choice, "equal", Choices: Weightings, Shown: p => p.On("blur")),
            new("blur gamma", "Gamma", Kind.Slider, "1", Min: 1, Max: 10, Step: 0.01, Shown: p => p.On("blur")),
        }),
        ("Interpolation", new BlurOption[]
        {
            new("interpolate", "Interpolation", Kind.Toggle, "true", Hint: "Makes up frames in between, so the blur is smooth"),
            new("interpolated fps", "Interpolated fps", Kind.Rate, "1200", Hint: "More takes longer", Shown: p => p.On("interpolate")),
            new("interpolation method", "Method", Kind.Choice, "svp", Choices: new[] { "svp", "rife" }, Hint: "rife is slower", Shown: p => p.On("interpolate")),
            new("pre-interpolate", "Pre-interpolation", Kind.Toggle, "false", Hint: "Some frames with rife first, the rest with svp", Shown: p => p.UsesSvp),
            new("pre-interpolated fps", "Pre-interpolated fps", Kind.Rate, "360", Shown: p => p.UsesSvp && p.On("pre-interpolate")),
        }),
        ("Deduplication", new BlurOption[]
        {
            new("deduplicate", "Deduplicate", Kind.Toggle, "true", Hint: "Fills in frames the game repeated"),
            new("deduplicate method", "Method", Kind.Choice, "svp", Choices: new[] { "svp", "rife", "old" }, Shown: p => p.On("deduplicate")),
        }),
        ("Graphics card", new BlurOption[]
        {
            new("gpu decoding", "GPU decoding", Kind.Toggle, "true"),
            new("gpu interpolation", "GPU interpolation", Kind.Toggle, "true"),
        }),
        ("Timescale", new BlurOption[]
        {
            new("timescale", "Timescale", Kind.Toggle, "false", Hint: "Speeds the clip up or slows it down"),
            new("input timescale", "Input timescale", Kind.Slider, "1", Min: 0.25, Max: 2, Step: 0.01, Shown: p => p.On("timescale")),
            new("output timescale", "Output timescale", Kind.Slider, "1", Min: 0.25, Max: 2, Step: 0.01, Shown: p => p.On("timescale")),
            new("adjust timescaled audio pitch", "Change the pitch too", Kind.Toggle, "false", Shown: p => p.On("timescale")),
        }),
        ("Filters", new BlurOption[]
        {
            new("filters", "Filters", Kind.Toggle, "false"),
            new("brightness", "Brightness", Kind.Slider, "1", Min: 0, Max: 2, Step: 0.01, Shown: p => p.On("filters")),
            new("saturation", "Saturation", Kind.Slider, "1", Min: 0, Max: 2, Step: 0.01, Shown: p => p.On("filters")),
            new("contrast", "Contrast", Kind.Slider, "1", Min: 0, Max: 2, Step: 0.01, Shown: p => p.On("filters")),
        }),
        ("Advanced", new BlurOption[] { new("advanced", "Advanced", Kind.Toggle, "false") }.Concat(Advanced).ToArray()),
    };

    public static readonly BlurOption[] All = Groups.SelectMany(g => g.Options).ToArray();
    public static readonly Dictionary<string, BlurOption> ByKey = All.ToDictionary(o => o.Key);

    public static string Number(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);

    /// The value as blur should get it, or null when it can't be one. Configs come from other people, so nothing else gets through.
    public string? Clean(string text)
    {
        var t = text.Trim();
        bool Matches(string pattern) => t.Length <= 2000 && Regex.IsMatch(t, pattern, RegexOptions.CultureInvariant);
        return Type switch
        {
            Kind.Toggle => t is "true" or "false" ? t : null,
            Kind.Choice => Choices!.Contains(t) || Key == "blur weighting" && Matches("^[0-9]{1,4}( *, *[0-9]{1,4})+$") ? t : null,
            Kind.Rate => Matches("^[1-9][0-9]{0,4}$") || Matches(@"^[1-9][0-9]?(\.[0-9]{1,2})?x$") ? t : null,
            Kind.Text => Matches(Pattern) ? t : null,
            // blur's own sliders stop there too, but a config may go further.
            _ => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
                ? Number(Math.Clamp(v, Min, Max * (Key.EndsWith("timescale") ? 1 : 5))) : null,
        };
    }
}

/// A named set of f0e blur's settings, picked in Trim. `Values` has only the ones that differ from blur's own.
sealed record BlurPreset(string Name, Dictionary<string, string> Values)
{
    /// "blur output fps: 0" is Rewind's own: the same as the clip.
    public static List<BlurPreset> Usual() => new()
    {
        new("Default", new() { ["blur amount"] = "1.6", ["blur output fps"] = "0", ["blur weighting"] = "gaussian_sym" }),
        new("Light", new() { ["blur amount"] = "0.7", ["blur output fps"] = "0", ["blur weighting"] = "gaussian_sym" }),
        new("Heavy", new() { ["blur amount"] = "2", ["blur output fps"] = "60", ["interpolated fps"] = "2400" }),
    };

    public string this[string key] => Values.GetValueOrDefault(key) ?? BlurOption.ByKey[key].Initial;
    public bool On(string key) => this[key] == "true";
    public bool UsesSvp => On("interpolate") && this["interpolation method"] != "rife";

    /// The same preset with one setting changed, if it can have that value.
    public BlurPreset With(string key, string value) =>
        BlurOption.ByKey[key].Clean(value) is { } v ? this with { Values = new(Values) { [key] = v } } : this;

    double Scale(string key) => On("timescale") && double.TryParse(this[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 1;
    double InputScale => Scale("input timescale");
    double OutputScale => Scale("output timescale");
    /// How much faster the saved clip plays.
    [System.Text.Json.Serialization.JsonIgnore] public double Speed => OutputScale / InputScale;

    /// A blur config file's settings, and what's in it that Rewind doesn't take. null when it isn't one.
    public static (BlurPreset Preset, List<string> Left)? Read(string config, string name)
    {
        var values = new Dictionary<string, string>();
        var left = new List<string>();
        int known = 0;
        foreach (var line in config.Split('\n', '\r'))
        {
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            string key = line[..colon].Trim(), text = line[(colon + 1)..].Trim();
            if (BlurOption.ByKey.TryGetValue(key, out var option))
            {
                known++;
                if (option.Clean(text) is { } value) values[key] = value; else left.Add(key);
            }
            else if (key == "custom ffmpeg filters" && text.Length > 0) left.Add(key);
        }
        return known > 2 ? (new BlurPreset(name, values), left) : null;
    }

    /// What's written for blur to follow. Rewind changes the speed itself (F0eBlur.Render), so that the sound and keys keep up.
    public string Config(int clipFps)
    {
        var lines = BlurOption.All.Where(o => o.Key != "advanced" && !o.Key.Contains("timescale")).Select(o =>
        {
            var value = !On("advanced") && BlurOption.Advanced.Contains(o) ? o.Initial : this[o.Key];
            if (o.Key == "blur output fps" && value == "0") value = clipFps.ToString(CultureInfo.InvariantCulture);
            if (o.Type == BlurOption.Kind.Rate && int.TryParse(value, out int fps)) value = Math.Max((int)Math.Round(fps * OutputScale, MidpointRounding.AwayFromZero), 1).ToString(CultureInfo.InvariantCulture);
            return $"{o.Key}: {value}";
        });
        // Without B-frames, which Rewind's own reader doesn't know.
        return string.Join("\n", lines.Prepend("[blur v2.45]").Concat(new[] { "timescale: false", "preview: false", "advanced: true", "video container: mp4",
            "custom ffmpeg filters: -c:v libx264 -preset veryfast -crf 10 -bf 0", "debug: false" })) + "\n";
    }

    /// The sound at this preset's speed, the way blur does it: the input changes the pitch, the output only when asked.
    public string SoundFilter()
    {
        string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        string Pitched(double by) => $",asetrate={(int)Math.Round(48000 * by)},aresample=48000";
        double o = OutputScale; // one atempo only goes down to half speed
        return "aresample=48000" + (InputScale == 1 ? "" : Pitched(1 / InputScale)) +
               (o == 1 ? "" : On("adjust timescaled audio pitch") ? Pitched(o) : o < 0.5 ? $",atempo={N(Math.Sqrt(o))},atempo={N(Math.Sqrt(o))}" : $",atempo={N(o)}");
    }
}
