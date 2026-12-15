using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Flora.Mac;

/// A short message in the top-right corner, under the menu bar, gone after a few seconds or a click.
/// The Windows app uses the tray's balloon; a menu-bar app's own notice needs no notification
/// permission and never takes focus.
public sealed class ToastWindow : FloatingWindow
{
    private readonly TextBlock title = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.NightText };
    private readonly TextBlock text = new() { FontSize = 12.5, Foreground = Palette.NightMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
    private readonly DispatcherTimer hide = new();

    public ToastWindow(MacAppModel model) : base(model)
    {
        Width = 340;
        SizeToContent = SizeToContent.Height;
        var row = new DockPanel();
        var mark = new Image { Source = Icons.Mark(64, false), Width = 28, Height = 28, Margin = new Thickness(0, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(mark, Dock.Left);
        row.Children.Add(mark);
        row.Children.Add(new StackPanel { Children = { title, text } });
        Content = new Border
        {
            Background = Palette.ToastBg, CornerRadius = new CornerRadius(12),
            BorderBrush = Palette.NightBorder, BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 16, 12), Child = row,
        };
        PointerPressed += (_, _) => Hide();
        hide.Tick += (_, _) =>
        {
            hide.Stop();
            Hide();
        };
    }

    // A notice is never secret: it shows in captures like any system notification.
    public override void ApplyCapturable() { }

    public void Say(string message)
    {
        title.Text = Brand.Name;
        text.Text = message;
        // Long messages stay a little longer: about 15 characters a second, 4 to 12 seconds.
        hide.Interval = TimeSpan.FromSeconds(Math.Clamp(message.Length / 15.0, 4, 12));
        hide.Stop();
        hide.Start();
        var area = WorkArea;
        var scale = Scale;
        Position = new PixelPoint(area.Right - (int)((Width + 16) * scale), area.Y + (int)(12 * scale));
        ShowNoFocusWindow();
    }
}
