using Flora.Localization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Flora.App;

/// The app's own dialog box, in its look (following Light / Dark theme dynamically): a card with
/// an icon, a title, one or two lines of explanation, and one to three buttons. Esc cancels/closes, Enter confirms.
public sealed class Dialog : Window
{
    private enum Tone { Info, Warn, Danger }

    private bool? choice;
    private Func<bool>? validateAccept;

    /// Shows a single-button informational prompt over `owner`. Enter or Esc closes it.
    public static void Info(Window? owner, string title, string message, string okText = "确定")
    {
        var label = okText == "确定" ? L.T("确定") : okText;
        var d = new Dialog(title, message, Tone.Info, label, secondaryText: null, showCancel: false, dangerPrimary: false, defaultCancel: false);
        ShowOver(d, owner);
    }

    /// Shows a single-button warning prompt with an amber warning icon over `owner`. Enter or Esc closes it.
    public static void Warn(Window? owner, string title, string message, string okText = "确定")
    {
        var label = okText == "确定" ? L.T("确定") : okText;
        var d = new Dialog(title, message, Tone.Warn, label, secondaryText: null, showCancel: false, dangerPrimary: false, defaultCancel: false);
        ShowOver(d, owner);
    }

    /// Asks a yes/no question over `owner`. `danger`: the action can't be undone (red button).
    /// When `danger` or `defaultCancel` is true, Cancel is focused by default and Enter will not trigger the primary action.
    public static bool Confirm(Window? owner, string title, string message, string confirm = "确定", bool danger = false, bool defaultCancel = false)
    {
        var label = confirm == "确定" ? L.T("确定") : confirm;
        var d = new Dialog(title, message, danger ? Tone.Danger : Tone.Info, label, secondaryText: null, showCancel: true, dangerPrimary: danger, defaultCancel: defaultCancel);
        ShowOver(d, owner);
        return d.choice == true;
    }

    /// Asks a three-way choice over `owner`: returns true for primary, false for secondary, or null if cancelled.
    public static bool? Choose(Window? owner, string title, string message, string primaryText, string secondaryText, bool primaryDanger = false, bool defaultCancel = false)
    {
        var d = new Dialog(title, message, primaryDanger ? Tone.Warn : Tone.Info, primaryText, secondaryText, showCancel: true, dangerPrimary: primaryDanger, defaultCancel: defaultCancel);
        ShowOver(d, owner);
        return d.choice;
    }

    /// Inline single-field text prompt hosted by `Dialog`, avoiding proliferation of micro Window subclasses.
    public static string? Prompt(Window? owner, string title, string label, string initialValue = "", string placeholder = "", string confirmText = "确定", string? helperText = null, Func<string, string?>? validate = null)
    {
        string? result = null;
        var host = new Dialog(title, helperText ?? "", Tone.Info, confirmText == "确定" ? L.T("确定") : confirmText, secondaryText: null, showCancel: true, dangerPrimary: false, defaultCancel: false);
        if (host.Content is Border card && card.Child is StackPanel body && body.Children[0] is DockPanel top && top.Children[1] is StackPanel textPanel)
        {
            if (string.IsNullOrWhiteSpace(helperText) && textPanel.Children.Count > 1)
                ((FrameworkElement)textPanel.Children[1]).Visibility = Visibility.Collapsed;
            var lbl = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 12, 0, 5) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var input = new TextBox
            {
                Style = (Style)Application.Current.FindResource("Field"),
                Text = initialValue,
                Tag = placeholder,
                MaxLength = 80,
                Width = 300,
            };
            var err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
            err.SetResourceReference(TextBlock.ForegroundProperty, "WarnText");
            textPanel.Children.Add(lbl);
            textPanel.Children.Add(input);
            textPanel.Children.Add(err);
            host.validateAccept = () =>
            {
                var val = input.Text.Trim();
                var msg = validate?.Invoke(val);
                if (msg != null)
                {
                    err.Text = msg;
                    err.Visibility = Visibility.Visible;
                    return false;
                }
                result = val;
                return true;
            };
            host.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        }
        ShowOver(host, owner);
        return result;
    }

    private const uint WDA_NONE = 0x0;
    private const uint WDA_MONITOR = 0x1;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    internal static void InheritCaptureAffinity(Window dialog, Window? owner)
    {
        if (owner == null) return;
        var ownerHwnd = new WindowInteropHelper(owner).Handle;
        var dialogHwnd = new WindowInteropHelper(dialog).Handle;
        if (ownerHwnd == IntPtr.Zero || dialogHwnd == IntPtr.Zero) return;
        if (!GetWindowDisplayAffinity(ownerHwnd, out var affinity) || affinity == WDA_NONE) return;
        if (!SetWindowDisplayAffinity(dialogHwnd, affinity) && affinity == WDA_EXCLUDEFROMCAPTURE)
            SetWindowDisplayAffinity(dialogHwnd, WDA_MONITOR);
    }

    private static void ShowOver(Dialog dialog, Window? owner)
    {
        dialog.Owner = owner is { IsVisible: true, WindowState: not WindowState.Minimized } ? owner : null;
        if (dialog.Owner == null) dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (owner != null)
            dialog.SourceInitialized += (_, _) => InheritCaptureAffinity(dialog, owner);
        dialog.ShowDialog();
    }

    private Dialog(string title, string message, Tone tone, string primaryText, string? secondaryText, bool showCancel, bool dangerPrimary, bool defaultCancel)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        Title = title;

        var (glyph, bgKey, borderKey, fgKey) = tone switch
        {
            Tone.Danger => ("\uE74D", "DangerBg", "DangerBorder", "Danger"),
            Tone.Warn => ("\uE7BA", "WarnBg", "WarnBorder", "Warn"),
            _ => ("\uE946", "PrimarySoft", "PrimarySoftBorder", "Primary"),
        };

        var iconGlyph = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconGlyph.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var icon = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(999),
            VerticalAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(1),
            Child = iconGlyph,
        };
        icon.SetResourceReference(Border.BackgroundProperty, bgKey);
        icon.SetResourceReference(Border.BorderBrushProperty, borderKey);

        var text = new StackPanel { Margin = new Thickness(14, 0, 0, 0), Width = 300 };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        var messageBlock = new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            LineHeight = 21,
        };
        messageBlock.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        text.Children.Add(titleBlock);
        text.Children.Add(messageBlock);

        var top = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        top.Children.Add(icon);
        top.Children.Add(text);

        bool focusCancel = showCancel && (dangerPrimary || defaultCancel);
        var ok = new Button
        {
            Content = primaryText,
            Style = (Style)Application.Current.FindResource(dangerPrimary ? "DangerBtn" : "PrimaryBtn"),
            Padding = new Thickness(18, 6, 18, 6),
            IsDefault = !focusCancel,
        };
        ok.Click += (_, _) =>
        {
            if (validateAccept != null && !validateAccept()) return;
            choice = true;
            Close();
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0),
        };
        Button? cancel = null;
        if (showCancel)
        {
            cancel = UiText.Bind(new Button
            {
                Content = L.T("取消"),
                Style = (Style)Application.Current.FindResource("Btn"),
                Padding = new Thickness(18, 6, 18, 6),
                Margin = new Thickness(0, 0, 8, 0),
                IsCancel = true,
            }, ("Content", () => L.T("取消")));
            buttons.Children.Add(cancel);
        }
        if (secondaryText != null)
        {
            var secondary = new Button
            {
                Content = secondaryText,
                Style = (Style)Application.Current.FindResource("Btn"),
                Padding = new Thickness(18, 6, 18, 6),
                Margin = new Thickness(0, 0, 8, 0),
            };
            secondary.Click += (_, _) => { choice = false; Close(); };
            buttons.Children.Add(secondary);
        }
        buttons.Children.Add(ok);

        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(buttons);
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(22, 20, 22, 18),
            Margin = new Thickness(16),
            BorderThickness = new Thickness(1),
            Effect = Theme.CreateCardShadow(24, 4, 0.18),
            Child = body,
        };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content = card;

        // Drag it by the card, like any window.
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            Close();
        };
        Loaded += (_, _) => (focusCancel && cancel != null ? cancel : ok).Focus();
    }

    /// Developer snapshot: the box as it would open.
    public static Window ForSnapshot(string title, string message, string confirm, bool danger) =>
        new Dialog(title, message, danger ? Tone.Danger : Tone.Info, confirm, secondaryText: null, showCancel: true, dangerPrimary: danger, defaultCancel: danger);
}
