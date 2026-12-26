using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Rewind;

/// Everything saved while a game was open, shown when it closes.
sealed record Recap(string Game, List<ClipItem> Clips);

/// Settings → Add-ons → Session recap: the clips from the game you just closed, to keep or delete.
sealed class RecapView : Border
{
    readonly Recap recap;
    readonly HashSet<ClipItem> unwanted = new();
    readonly StackPanel rows = new();
    readonly TextBlock buttonText;
    readonly Border button;
    readonly PanePalette p = PanePalette.SidebarDark;
    readonly Action<ClipItem> open;

    public RecapView(Recap recap, double maxHeight, Action done, Action<ClipItem> open)
    {
        this.recap = recap;
        this.open = open;
        Width = 560;
        MaxHeight = maxHeight;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Background = Theme.Brush(p.Bg);
        BorderBrush = p.LineBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(20);
        MouseLeftButtonDown += (_, e) => e.Handled = true;

        int n = recap.Clips.Count;
        var title = ClipPane.Plain($"{recap.Game} session", 22, p.TextBrush);
        title.FontWeight = FontWeights.Bold;
        var sub = ClipPane.Plain($"You saved {n} clip{(n == 1 ? "" : "s")}. Untick the ones you don't want.", 13, p.MutedBrush);
        sub.Margin = new Thickness(0, 4, 0, 14);
        buttonText = ClipPane.Plain("", 13, p.TextBrush);
        buttonText.FontWeight = FontWeights.SemiBold;
        button = new Border { Child = buttonText, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand,
                              HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        button.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            done();
            if (unwanted.Count > 0) ClipLibrary.Trash(unwanted.ToList());
        };
        var layout = new DockPanel { LastChildFill = true };
        foreach (var top in new FrameworkElement[] { title, sub }) { DockPanel.SetDock(top, Dock.Top); layout.Children.Add(top); }
        DockPanel.SetDock(button, Dock.Bottom);
        layout.Children.Add(button);
        layout.Children.Add(ClipPane.SidebarScroll(rows));
        Child = layout;
        Loaded += (_, _) => { ClipLibrary.Changed -= Fill; ClipLibrary.Changed += Fill; };
        Unloaded += (_, _) => ClipLibrary.Changed -= Fill;
        Fill();
    }

    void Fill()
    {
        rows.Children.Clear();
        foreach (var c in recap.Clips)
        {
            bool keep = !unwanted.Contains(c);
            var tick = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 14, 0), Cursor = Cursors.Hand, ToolTip = keep ? "Keeping it" : "Deleting it",
                                    Background = keep ? Theme.Brush(Theme.Accent) : Brushes.Transparent, BorderBrush = p.MutedBrush, BorderThickness = new Thickness(keep ? 0 : 1.5),
                                    Child = keep ? Icons.Make(Sym.Check, 11, Brushes.Black) : null };
            tick.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (!unwanted.Remove(c)) unwanted.Add(c); Fill(); };
            var row = new DockPanel { LastChildFill = true, Opacity = keep ? 1 : 0.5 };
            DockPanel.SetDock(tick, Dock.Left);
            row.Children.Add(tick);
            row.Children.Add(new SidebarClipRow(c, 480, p, open));
            rows.Children.Add(row);
        }
        buttonText.Text = unwanted.Count == 0 ? "Keep all" : $"Delete {unwanted.Count}, keep {recap.Clips.Count - unwanted.Count}";
        button.Background = Theme.Brush(unwanted.Count == 0 ? Theme.Accent : Theme.Record, 0.35);
    }
}
