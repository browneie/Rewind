using System.Windows;
using System.Windows.Input;

namespace Rewind;

/// A clip's thumbnail: a click opens it, a drag takes the file out of the overlay (into Discord, a folder…).
static class DragOut
{
    public static void Attach(FrameworkElement el, string path, Action click)
    {
        Point? down = null;
        el.MouseLeftButtonDown += (_, e) => { e.Handled = true; down = e.GetPosition(el); };
        el.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (down != null) { down = null; click(); } };
        el.MouseLeave += (_, _) => { if (Mouse.LeftButton != MouseButtonState.Pressed) down = null; };
        el.MouseMove += (_, e) =>
        {
            if (down is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
            var moved = e.GetPosition(el) - start;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            down = null;
            OverlayController.DragOut(el, path);
        };
    }
}
