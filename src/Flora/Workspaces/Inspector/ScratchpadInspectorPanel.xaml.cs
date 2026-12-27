using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Flora.Localization;

namespace Flora.App.Workspaces.Inspector;

/// Inspector panel hosting the reusable ScratchpadEditor (replaces ScratchpadWindow).
public partial class ScratchpadInspectorPanel : UserControl
{
    public ScratchpadInspectorPanel() => InitializeComponent();

    public void Bind(Session session, Action<string> onSave, Action onClose)
    {
        EditorHost.Content = new ScratchpadEditor(session, onSave, onClose);
    }
}

internal sealed class ScratchpadEditor : UserControl
{
    private readonly string initialText;
    private readonly TextBox editor;
    private readonly TextBlock placeholder;
    private readonly TextBlock charCount;
    private readonly Button clearBtn;
    private readonly Border editorCard;

    internal string CurrentText => editor.Text;
    internal bool IsDirty => !string.Equals(editor.Text, initialText, StringComparison.Ordinal);

    public ScratchpadEditor(Session session, Action<string> onSave, Action close)
    {
        initialText = session.UserNotes ?? "";
        Background = Theme.Ground;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var root = new DockPanel();
        var headerBar = BuildHeader(session);
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);

        (var footerBar, charCount, clearBtn) = BuildFooter(onSave, close);
        DockPanel.SetDock(footerBar, Dock.Bottom);
        root.Children.Add(footerBar);

        (var body, editorCard, placeholder, editor) = BuildBody(session);
        root.Children.Add(body);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; close(); }
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                onSave(editor.Text);
                close();
            }
        };

        RefreshState();
        Loaded += (_, _) => { editor.Focus(); editor.CaretIndex = editor.Text.Length; };
    }

    private Border BuildHeader(Session session)
    {
        var headerDock = new DockPanel();
        var starredLines = session.Lines.Where(l => l.Starred == true).ToList();
        var rightPill = new Border
        {
            Background = starredLines.Count > 0 ? Theme.WarnBg : Theme.Ground,
            BorderBrush = starredLines.Count > 0 ? Theme.WarnBorder : Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 4, 9, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Child = new TextBlock
            {
                Text = starredLines.Count > 0 ? L.F("★ {0} 句已标星", starredLines.Count) : session.DisplayTitle,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = starredLines.Count > 0 ? Theme.WarnText : Theme.Grey,
                MaxWidth = 160,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
        };
        DockPanel.SetDock(rightPill, Dock.Right);
        headerDock.Children.Add(rightPill);

        var titleLines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleLines.Children.Add(new TextBlock { Text = L.T("随手记"), FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink });
        titleLines.Children.Add(new TextBlock { Text = L.T("AI 整理纪要时会优先纳入"), FontSize = 11.5, Foreground = Theme.Grey, Margin = new Thickness(0, 2, 0, 0) });
        headerDock.Children.Add(titleLines);

        return new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10),
            Child = headerDock,
        };
    }

    private (Border Footer, TextBlock CharCount, Button ClearBtn) BuildFooter(Action<string> onSave, Action close)
    {
        var clear = new Button
        {
            Content = L.T("清空"),
            Style = (Style)Application.Current.FindResource("GhostBtn"),
            FontSize = 12,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 0),
        };
        clear.Click += (_, _) => { editor.Text = ""; editor.Focus(); };

        var cancel = new Button
        {
            Content = L.T("取消"),
            Style = (Style)Application.Current.FindResource("Btn"),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 6, 0),
        };
        cancel.Click += (_, _) => close();

        var save = new Button
        {
            Content = L.T("保存笔记"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5),
        };
        save.Click += (_, _) => { onSave(editor.Text); close(); };

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        rightBtns.Children.Add(clear);
        rightBtns.Children.Add(cancel);
        rightBtns.Children.Add(save);

        var countText = new TextBlock { FontSize = 11.5, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center };
        var leftInfo = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftInfo.Children.Add(countText);
        leftInfo.Children.Add(new TextBlock { Text = " · " + L.T("Ctrl+Enter 保存"), FontSize = 11.5, Foreground = Theme.Grey2, VerticalAlignment = VerticalAlignment.Center });

        var dock = new DockPanel();
        DockPanel.SetDock(rightBtns, Dock.Right);
        dock.Children.Add(rightBtns);
        dock.Children.Add(leftInfo);

        var footer = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 9, 14, 9),
            Child = dock,
        };
        return (footer, countText, clear);
    }

    private (DockPanel Body, Border Card, TextBlock Placeholder, TextBox Box) BuildBody(Session session)
    {
        var body = new DockPanel { Margin = new Thickness(14, 10, 14, 12) };
        var tagRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var tags = new (string LabelKey, Func<string> Snippet)[]
        {
            ("+ 结论", () => L.T("- 【结论】")),
            ("+ 待办", () => L.T("- 【待办】")),
            ("+ 风险", () => L.T("- 【风险】")),
            ("+ 待确认", () => L.T("- 【待确认】")),
            ("+ 时间戳", () => $"[{DateTime.Now:HH:mm}] "),
        };
        foreach (var (labelKey, snippet) in tags)
        {
            var captured = snippet;
            var pill = new Border
            {
                Background = Theme.PrimarySoft,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 4),
                Cursor = Cursors.Hand,
                Child = new TextBlock { Text = L.T(labelKey), FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = Theme.Primary },
            };
            pill.MouseLeftButtonUp += (_, _) => InsertSnippet(captured());
            tagRow.Children.Add(pill);
        }
        DockPanel.SetDock(tagRow, Dock.Top);
        body.Children.Add(tagRow);

        var ph = new TextBlock
        {
            Text = L.T("点上方标签快速记录，或直接输入你的会议重点、待确认问题…"),
            Foreground = Theme.Grey2,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 1, 2, 0),
        };
        var box = new TextBox
        {
            Text = session.UserNotes ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Theme.Ink,
            CaretBrush = Theme.Primary,
            FontSize = 13.5,
            Padding = new Thickness(0),
        };
        var card = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 12, 10),
        };
        box.GotKeyboardFocus += (_, _) => card.BorderBrush = Theme.Primary;
        box.LostKeyboardFocus += (_, _) => card.BorderBrush = Theme.Line;
        box.TextChanged += (_, _) => RefreshState();
        var overlay = new Grid();
        overlay.Children.Add(ph);
        overlay.Children.Add(box);
        card.Child = overlay;
        body.Children.Add(card);
        return (body, card, ph, box);
    }

    private void InsertSnippet(string snippet)
    {
        var text = editor.Text ?? "";
        var pos = editor.CaretIndex;
        var needsNewLine = snippet.StartsWith("-") && pos > 0 && text[pos - 1] != '\n';
        var toInsert = (needsNewLine ? Environment.NewLine : "") + snippet;
        editor.Text = text.Insert(pos, toInsert);
        editor.CaretIndex = pos + toInsert.Length;
        editor.Focus();
    }

    private void RefreshState()
    {
        var len = (editor.Text ?? "").Trim().Length;
        placeholder.Visibility = string.IsNullOrEmpty(editor.Text) ? Visibility.Visible : Visibility.Collapsed;
        charCount.Text = L.F("{0} 字", len);
        clearBtn.Visibility = len > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
