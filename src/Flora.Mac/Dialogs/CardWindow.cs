using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Flora.Localization;

namespace Flora.Mac;

/// The app's own dialog look (the Windows app's Dialog, LineEditWindow…): a white card with a soft
/// shadow and no title bar, dragged by its background, Esc to cancel. A subclass builds its body and
/// closes with its answer; `Ask` shows it over `owner` and returns that answer (default when cancelled).
public abstract class CardWindow<T> : Window
{
    protected CardWindow()
    {
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = null;
        CanResize = false;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Foreground = Palette.Ink;
        Icon = Icons.Window();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Finish(default); }
            // ⌘↩ (the Windows app's Ctrl+Enter) saves where the dialog has a default action.
            else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Meta) && DefaultAction is { } act) { e.Handled = true; act(); }
        };
        PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !InsideInteractive(e.Source as Visual)) BeginMoveDrag(e);
        };
    }

    /// What ⌘↩ does: usually the primary button's action.
    protected Action? DefaultAction { get; set; }

    /// The card around `body`.
    protected void SetBody(Control body, double padding = 22) => Content = new Border
    {
        Background = Palette.Surface, CornerRadius = new CornerRadius(12), Padding = new Thickness(padding, 20, padding, 18),
        Margin = new Thickness(18), BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
        BoxShadow = Palette.CreateCardShadow(26, 6, 0x28),
        Child = body,
    };

    private static bool IsOwnerPrivacyProtected(Window? owner) =>
        owner is FloatingWindow
        || owner is AskMeetingWindow or TodoCenterWindow or CommandPaletteWindow
        || owner is RecordsWindow { IsPrivacySensitiveView: true };

    public Task<T?> Ask(Window? owner)
    {
        if ((Application.Current as App)?.Model is { } appModel && IsOwnerPrivacyProtected(owner))
        {
            appModel.FollowCaptureSetting(this, () =>
                PrivacyUxPolicies.ShouldInheritCaptureProtection(appModel.Settings.HideFromCaptures, IsOwnerPrivacyProtected(owner)));
        }
        if (owner is { IsVisible: true } and not FloatingWindow) return ShowDialog<T?>(owner);
        // No normal window to sit over (menu bar actions or non-activating FloatingWindow): centred on screen, in front.
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var done = new TaskCompletionSource<T?>();
        Closed += (_, _) => done.TrySetResult(answer);
        Show();
        MacWindows.ActivateApp();
        Activate();
        return done.Task;
    }

    private T? answer;

    /// Closes with `value` as the answer.
    protected void Finish(T? value)
    {
        // The first answer counts: closing deactivates the card, which must not undo a save.
        if (finished) return;
        finished = true;
        answer = value;
        Close(value);
    }

    private bool finished;

    private static bool InsideInteractive(Visual? v)
    {
        for (; v != null; v = v.GetVisualParent())
            if (v is TextBox or Button or ToggleButton or ComboBox or Slider or ScrollBar or SelectableTextBlock) return true;
        return false;
    }

    // MARK: Parts every dialog uses

    protected static TextBlock Heading(Func<string> text) =>
        UiText.Bind(new TextBlock { FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Palette.Ink, TextWrapping = TextWrapping.Wrap },
            (TextBlock.TextProperty, text));

    protected static TextBlock Note(Func<string> text, double top = 6, double bottom = 0) =>
        UiText.Bind(new TextBlock
        {
            FontSize = 12.5, Foreground = Palette.Grey, TextWrapping = TextWrapping.Wrap, LineHeight = 20,
            Margin = new Thickness(0, top, 0, bottom),
        }, (TextBlock.TextProperty, text));

    protected static TextBlock Label(Func<string> text, double top = 0) =>
        UiText.Bind(new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Grey, Margin = new Thickness(0, top, 0, 6) },
            (TextBlock.TextProperty, text));

    protected static Button Btn(Func<string> text, string? cls, Action click)
    {
        var b = UiText.Bind(new Button { Padding = new Thickness(18, 6) }, (ContentControl.ContentProperty, text));
        if (cls != null) b.Classes.Add(cls);
        b.Click += (_, _) => click();
        return b;
    }

    /// Cancel, then the primary button, on the right.
    protected StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 20, 0, 0) };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    protected Button CancelButton() => Btn(() => L.T("取消"), null, () => Finish(default));
}

/// A yes/no question in the app's look: an icon, a title, a line or two, two buttons.
public sealed class Dialog : CardWindow<bool>
{
    /// Asks a yes/no question over `owner`. `danger`: the action can't be undone (red button).
    /// `defaultCancel`: pressing Enter/Space cancels instead of confirming (anti-mistouch).
    public static async Task<bool> Confirm(Window? owner, string title, string message, string? confirm = null, bool danger = false, bool defaultCancel = false) =>
        await new Dialog(title, message, confirm ?? L.T("确定"), danger, single: false, defaultCancel: defaultCancel).Ask(owner);

    /// A message with one button (an export that failed).
    public static async Task Tell(Window? owner, string title, string message) =>
        await new Dialog(title, message, L.T("确定"), false, single: true).Ask(owner);

    private Dialog(string title, string message, string confirm, bool danger, bool single = false, bool defaultCancel = false)
    {
        Title = title;
        var accent = danger ? Palette.Danger.Color : Palette.Primary.Color;
        var icon = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(999), VerticalAlignment = VerticalAlignment.Top,
            Background = Palette.WithAlpha(accent, 0x1F),
            Child = new TextBlock
            {
                Text = danger ? "!" : "i", FontSize = 19, FontWeight = FontWeight.Bold, Foreground = danger ? Palette.Danger : Palette.Primary,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), Width = 300 };
        text.Children.Add(Heading(() => title));
        text.Children.Add(Note(() => message));
        var top = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        top.Children.Add(icon);
        top.Children.Add(text);
        var ok = Btn(() => confirm, danger ? "danger" : "primary", () => Finish(true));
        var cancel = single ? null : CancelButton();
        if (!single && defaultCancel)
        {
            cancel!.IsDefault = true;
            cancel.IsCancel = true;
        }
        else
        {
            ok.IsDefault = true;
        }
        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(single ? Buttons(ok) : Buttons(cancel!, ok));
        SetBody(body);
        Opened += (_, _) => (defaultCancel && cancel != null ? cancel : ok).Focus();
    }

    /// Developer snapshot: the box as it would open.
    public static Window ForSnapshot(string title, string message, string confirm, bool danger) => new Dialog(title, message, confirm, danger);
}
