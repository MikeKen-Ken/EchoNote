using Flora.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Flora.App;

/// Focusable text input bar anchored over the bottom of the live panel for typing speak-back lines.
/// NotesWindow keeps WS_EX_NOACTIVATE so it never steals meeting focus; typing opens this compact
/// borderless window, commits on Enter or 转译, and closes back to the meeting app.
public sealed class SpeakInputWindow : Window
{
    private readonly TextBox box;
    private readonly Action<string> onSend;
    private readonly Action<string> onDraft;
    private bool sent;
    private bool closing;

    public static void Open(Point topLeft, double barWidth, string draft, bool hideFromCaptures, double opacity,
        Action<string> onSend, Action<string> onDraft) =>
        new SpeakInputWindow(topLeft, barWidth, draft, hideFromCaptures, opacity, onSend, onDraft).Show();

    private SpeakInputWindow(Point topLeft, double barWidth, string draft, bool hideFromCaptures, double opacity,
        Action<string> onSend, Action<string> onDraft)
    {
        this.onSend = onSend;
        this.onDraft = onDraft;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = Math.Max(280, barWidth + 16);
        Opacity = AppSettings.ClampOpacity(opacity);
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.Manual;

        var surface = Theme.NightPopupBg;
        var border = Theme.Primary;
        var muted = Theme.NightMuted;

        box = UiText.Bind(new TextBox
        {
            Style = (Style)Application.Current.FindResource("NightField"),
            Tag = L.T("输入文字，转译后播报给对方…"),
            Text = draft,
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
        }, ("Tag", () => L.T("输入文字，转译后播报给对方…")));
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Commit();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };

        var sendBtn = UiText.Bind(new Button
        {
            Content = L.T("转译"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch,
        }, ("Content", () => L.T("转译")));
        sendBtn.Click += (_, _) => Commit();

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(box, 0);
        Grid.SetColumn(sendBtn, 1);
        row.Children.Add(box);
        row.Children.Add(sendBtn);

        var hint = UiText.Bind(new TextBlock
        {
            Text = L.T("按 Enter 转译并播报给对方，Esc 关闭"),
            FontSize = 11,
            Foreground = muted,
            Margin = new Thickness(2, 5, 0, 0),
        }, ("Text", () => L.T("按 Enter 转译并播报给对方，Esc 关闭")));

        var stack = new StackPanel();
        stack.Children.Add(row);
        stack.Children.Add(hint);

        Content = new Border
        {
            Background = surface,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 8, 8, 7),
            Margin = new Thickness(8),
            Child = stack,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.4 },
        };

        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, Math.Min(topLeft.X - 8, area.Right - Width));
        Top = Math.Max(area.Top, Math.Min(topLeft.Y - 8, area.Bottom - 96));

        SourceInitialized += (_, _) => Native.SetCapturable(this, !hideFromCaptures);
        Loaded += (_, _) =>
        {
            Activate();
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        Closing += (_, _) =>
        {
            closing = true;
            if (!sent) onDraft(box.Text.Trim());
        };
        Deactivated += (_, _) => { if (!sent && !closing) Close(); };
    }

    private void Commit()
    {
        if (closing) return;
        var text = box.Text.Trim();
        if (text.Length == 0) return;
        sent = true;
        onDraft("");
        onSend(text);
        Close();
    }
}
