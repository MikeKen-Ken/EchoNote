using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Flora.Localization;

namespace Flora.Mac;

/// Real-time search bar across all 6 unified Settings categories.
public sealed partial class SettingsWindow
{
    private TextBox? searchBox;
    private TextBlock? searchCountText;
    private Button? searchClearBtn;
    private readonly Dictionary<int, RadioButton> tabButtons = [];

    private Control BuildSearchBar()
    {
        searchClearBtn = new Button
        {
            Content = "×",
            Classes = { "ghost" },
            FontSize = 13,
            Padding = new Thickness(7, 2),
            Margin = new Thickness(4, 0, 0, 0),
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        searchClearBtn.Click += (_, _) =>
        {
            if (searchBox == null) return;
            searchBox.Text = "";
            searchBox.Focus();
        };

        searchCountText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Palette.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            IsVisible = false,
        };

        searchBox = new TextBox
        {
            PlaceholderText = L.T("搜索设置项（如：远程 ASR、隐藏共享、词库、同步）"),
            Padding = new Thickness(28, 6, 28, 6),
            FontSize = 12.5,
        };
        searchBox.TextChanged += (_, _) => ApplySettingsSearch();

        var searchIcon = new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse(Glyphs.Search),
            Stroke = Palette.Faint,
            StrokeThickness = 1.5,
            StrokeLineCap = Avalonia.Media.PenLineCap.Round,
            StrokeJoin = Avalonia.Media.PenLineJoin.Round,
            Stretch = Avalonia.Media.Stretch.Uniform,
            Width = 12,
            Height = 12,
            Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        searchClearBtn.HorizontalAlignment = HorizontalAlignment.Right;
        var inputGrid = new Grid { Children = { searchBox, searchIcon, searchClearBtn } };
        DockPanel.SetDock(searchCountText, Dock.Right);
        return new DockPanel
        {
            Margin = new Thickness(24, 14, 24, 0),
            Children = { searchCountText, inputGrid },
        };
    }

    private void HookSettingsSearchShortcuts()
    {
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Meta))
            {
                e.Handled = true;
                searchBox?.Focus();
                searchBox?.SelectAll();
            }
            else if (e.Key == Key.Escape && searchBox != null && !string.IsNullOrEmpty(searchBox.Text))
            {
                e.Handled = true;
                searchBox.Text = "";
            }
        }, RoutingStrategies.Tunnel);
    }

    private void ApplySettingsSearch()
    {
        if (searchBox == null || searchCountText == null || searchClearBtn == null) return;
        var query = (searchBox.Text ?? "").Trim();
        searchClearBtn.IsVisible = query.Length > 0;

        if (query.Length == 0)
        {
            foreach (var (_, ctrl) in pages)
            {
                if (ctrl is ScrollViewer sv && sv.Content is StackPanel outer && outer.Children.FirstOrDefault() is StackPanel inner)
                {
                    foreach (var child in inner.Children)
                    {
                        if (ReferenceEquals(child, editorCard)) child.IsVisible = editing != null;
                        else child.IsVisible = true;
                    }
                }
            }
            foreach (var (_, btn) in tabButtons) btn.Opacity = 1.0;
            searchCountText.IsVisible = false;
            return;
        }

        var matchedTotal = 0;
        int? firstMatchedTab = null;
        var currentTabMatches = 0;

        foreach (var (tabId, ctrl) in pages)
        {
            if (ctrl is not ScrollViewer sv || sv.Content is not StackPanel outer || outer.Children.FirstOrDefault() is not StackPanel inner)
                continue;

            var tabMatches = 0;
            foreach (var child in inner.Children)
            {
                if (ReferenceEquals(child, editorCard) && editing == null)
                {
                    child.IsVisible = false;
                    continue;
                }
                var text = CollectSearchableText(child);
                var hit = text.Contains(query, StringComparison.OrdinalIgnoreCase);
                child.IsVisible = hit;
                if (hit)
                {
                    tabMatches++;
                    matchedTotal++;
                }
            }

            if (tabButtons.TryGetValue(tabId, out var tabBtn))
                tabBtn.Opacity = tabMatches > 0 ? 1.0 : 0.45;
            if (tabMatches > 0 && firstMatchedTab == null)
                firstMatchedTab = tabId;
            if (tabId == page)
                currentTabMatches = tabMatches;
        }

        if (currentTabMatches == 0 && firstMatchedTab is { } nextTab && nextTab != page)
            ShowPage(nextTab);

        searchCountText.IsVisible = true;
        searchCountText.Text = matchedTotal > 0 ? L.F("匹配 {0} 组", matchedTotal) : L.T("无匹配项");
        searchCountText.Foreground = matchedTotal > 0 ? Palette.Primary : Palette.Warn;
    }

    private static string CollectSearchableText(Control root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();

        static void Collect(Visual node, StringBuilder buf)
        {
            switch (node)
            {
                case TextBlock tb when !string.IsNullOrWhiteSpace(tb.Text):
                    buf.Append(tb.Text).Append(' ');
                    break;
                case CheckBox cb when cb.Content is string cs && !string.IsNullOrWhiteSpace(cs):
                    buf.Append(cs).Append(' ');
                    break;
                case Button btn when btn.Content is string bs && !string.IsNullOrWhiteSpace(bs):
                    buf.Append(bs).Append(' ');
                    break;
                case ComboBox combo when combo.ItemsSource is System.Collections.IEnumerable items:
                    foreach (var it in items)
                        if (it != null) buf.Append(it.ToString()).Append(' ');
                    break;
            }
            foreach (var child in node.GetVisualChildren())
                Collect(child, buf);
        }
    }
}
