using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind;

/// What changed since the version used before, from the CHANGELOG.md inside the app. The overlay shows it the first
/// time it opens after an update.
sealed record ReleaseNotes(string Version, List<string> Lines);

static class WhatsNew
{
    public static List<ReleaseNotes> Pending(string? seen)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("CHANGELOG.md");
        if (s == null) return new();
        using var r = new StreamReader(s);
        return Notes(r.ReadToEnd(), seen, Updater.CurrentVersion, skip: "Mac: ", strip: "Windows: ");
    }

    /// The versions after `seen` (null: only `current`), newest first, without the lines for the other system.
    public static List<ReleaseNotes> Notes(string changelog, string? seen, string current, string skip, string strip)
    {
        var found = new List<ReleaseNotes>();
        foreach (var section in changelog.Replace("\r", "").Split("\n## ").Skip(1))
        {
            var rows = section.Split('\n');
            var version = rows[0].Split(' ')[0];
            if (version.Length == 0 || !char.IsDigit(version[0]) || Updater.IsNewer(version, current)) continue;
            if (seen == null ? version != current : !Updater.IsNewer(version, seen)) continue;
            var lines = rows.Where(l => l.StartsWith("- ")).Select(l => l[2..]).Where(l => !l.StartsWith(skip))
                .Select(l => l.StartsWith(strip) ? char.ToUpperInvariant(l[strip.Length]) + l[(strip.Length + 1)..] : l).ToList();
            if (lines.Count > 0) found.Add(new(version, lines));
        }
        return found;
    }
}

sealed class WhatsNewView : Border
{
    public WhatsNewView(List<ReleaseNotes> notes, double maxHeight, Action done)
    {
        var p = PanePalette.SidebarDark;
        Width = 560;
        MaxHeight = Math.Min(maxHeight, 560);
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Background = Theme.Brush(p.Bg);
        BorderBrush = p.LineBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(20);
        MouseLeftButtonDown += (_, e) => e.Handled = true;

        var title = ClipPane.Plain($"What's new in Rewind {notes[0].Version}", 22, p.TextBrush);
        title.FontWeight = FontWeights.Bold;
        title.Margin = new Thickness(0, 0, 0, 14);
        var rows = new StackPanel();
        foreach (var release in notes)
        {
            if (notes.Count > 1)
            {
                var version = ClipPane.Plain(release.Version, 13, p.MutedBrush);
                version.FontWeight = FontWeights.SemiBold;
                version.Margin = new Thickness(0, release == notes[0] ? 0 : 10, 0, 10);
                rows.Children.Add(version);
            }
            foreach (var line in release.Lines) rows.Children.Add(Line(line, p));
        }
        var text = ClipPane.Plain("Got it", 13, p.TextBrush);
        text.FontWeight = FontWeights.SemiBold;
        var button = new Border { Child = text, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand,
                                  Background = Theme.Brush(Theme.Accent, 0.35), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; done(); };

        var layout = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(title, Dock.Top);
        layout.Children.Add(title);
        DockPanel.SetDock(button, Dock.Bottom);
        layout.Children.Add(button);
        var scroll = ClipPane.SidebarScroll(rows);
        scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; // or it looks like that's all
        layout.Children.Add(scroll);
        Child = layout;
    }

    /// A line of the changelog, with its **bold** and `code`.
    static DockPanel Line(string line, PanePalette p)
    {
        var dot = ClipPane.Plain("•", 14, Theme.Brush(Theme.Accent));
        dot.VerticalAlignment = VerticalAlignment.Top;
        dot.Margin = new Thickness(0, 0, 10, 0);
        var text = new TextBlock { FontFamily = Theme.Font, FontSize = 14, Foreground = p.TextBrush, TextWrapping = TextWrapping.Wrap };
        var bold = line.Split("**");
        for (int i = 0; i < bold.Length; i++)
        {
            var code = bold[i].Split('`');
            for (int j = 0; j < code.Length; j++)
            {
                var run = new Run(code[j]);
                if (i % 2 == 1) run.FontWeight = FontWeights.SemiBold;
                if (j % 2 == 1) run.FontFamily = Theme.Mono;
                text.Inlines.Add(run);
            }
        }
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);
        row.Children.Add(text);
        return row;
    }
}
