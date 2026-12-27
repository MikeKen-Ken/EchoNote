using Flora.Localization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Flora.App;

public sealed record SnapshotLightboxItem(string Path, string Clock, string? Caption);

/// Modeless, theme-aware screenshot lightbox supporting wheel zoom, drag pan, prev/next navigation, and copy.
public sealed class SnapshotLightboxWindow : Window
{
    private const double MinZoom = 0.5;
    private const double MaxZoom = 5.0;

    private readonly Func<string, BitmapSource?> loader;
    private readonly Action<string>? notify;
    private readonly TextBlock headerTitle;
    private readonly TextBlock pageText;
    private readonly TextBlock zoomText;
    private readonly Button prevBtn;
    private readonly Button nextBtn;
    private readonly Button copyBtn;
    private readonly Border captionBar;
    private readonly TextBlock captionText;
    private readonly Grid canvasHost;
    private readonly Image image;
    private readonly ScaleTransform scaleTransform = new(1, 1);
    private readonly TranslateTransform translateTransform = new(0, 0);

    private List<SnapshotLightboxItem> items = [];
    private int index;
    private double zoom = 1.0;
    private bool panning;
    private Point panStart;
    private double panOriginX;
    private double panOriginY;

    public SnapshotLightboxWindow(
        IReadOnlyList<SnapshotLightboxItem> items,
        int startIndex,
        Func<string, BitmapSource?> loader,
        Action<string>? notify = null,
        AppModel? model = null)
    {
        this.loader = loader;
        this.notify = notify;
        model?.FollowCaptureSetting(this);

        Title = L.T("会议截图");
        Width = Math.Min(1100, SystemParameters.WorkArea.Width * 0.85);
        Height = Math.Min(760, SystemParameters.WorkArea.Height * 0.85);
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.Ground;
        Foreground = Theme.Ink;

        var dock = new DockPanel();

        // Top toolbar
        var topBar = new Border
        {
            Background = Theme.Surface,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 8, 14, 8),
        };
        var barDock = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        prevBtn = MakeToolButton("←", L.T("上一张 (←)"), () => Step(-1));
        nextBtn = MakeToolButton("→", L.T("下一张 (→)"), () => Step(1));
        pageText = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.Grey,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        var zoomOutBtn = MakeToolButton("−", L.T("缩小 (-)"), () => SetZoom(zoom / 1.25));
        zoomText = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.Ink,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 44,
            TextAlignment = TextAlignment.Center,
        };
        var zoomInBtn = MakeToolButton("+", L.T("放大 (+)"), () => SetZoom(zoom * 1.25));
        var resetBtn = MakeToolButton("100%", L.T("重置缩放 (0)"), ResetView);
        copyBtn = MakeToolButton(L.T("复制图片"), L.T("复制当前截图到剪贴板"), CopyCurrentImage);

        actions.Children.Add(prevBtn);
        actions.Children.Add(pageText);
        actions.Children.Add(nextBtn);
        actions.Children.Add(new Border { Width = 1, Height = 16, Background = Theme.Line, Margin = new Thickness(10, 0, 10, 0) });
        actions.Children.Add(zoomOutBtn);
        actions.Children.Add(zoomText);
        actions.Children.Add(zoomInBtn);
        actions.Children.Add(resetBtn);
        actions.Children.Add(new Border { Width = 1, Height = 16, Background = Theme.Line, Margin = new Thickness(10, 0, 10, 0) });
        actions.Children.Add(copyBtn);

        DockPanel.SetDock(actions, Dock.Right);
        barDock.Children.Add(actions);

        headerTitle = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        barDock.Children.Add(headerTitle);
        topBar.Child = barDock;
        DockPanel.SetDock(topBar, Dock.Top);
        dock.Children.Add(topBar);

        // Bottom caption bar
        captionText = new TextBlock
        {
            FontSize = 13,
            Foreground = Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
        };
        captionBar = new Border
        {
            Background = Theme.SurfaceAlt,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 10, 18, 10),
            Visibility = Visibility.Collapsed,
            Child = captionText,
        };
        DockPanel.SetDock(captionBar, Dock.Bottom);
        dock.Children.Add(captionBar);

        // Interactive zoom/pan image canvas
        var group = new TransformGroup();
        group.Children.Add(scaleTransform);
        group.Children.Add(translateTransform);

        image = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(14),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = group,
        };

        canvasHost = new Grid
        {
            Background = Theme.Ground,
            ClipToBounds = true,
            Cursor = Cursors.Hand,
        };
        canvasHost.Children.Add(image);
        canvasHost.PreviewMouseWheel += OnCanvasWheel;
        canvasHost.MouseLeftButtonDown += OnCanvasMouseDown;
        canvasHost.MouseMove += OnCanvasMouseMove;
        canvasHost.MouseLeftButtonUp += OnCanvasMouseUp;
        canvasHost.LostMouseCapture += (_, _) => panning = false;
        dock.Children.Add(canvasHost);

        Content = dock;
        PreviewKeyDown += OnWindowKeyDown;
        Closed += (_, _) =>
        {
            image.Source = null;
            this.items.Clear();
        };

        ShowItems(items, startIndex);
    }

    public void ShowItems(IReadOnlyList<SnapshotLightboxItem> newItems, int startIndex)
    {
        var target = startIndex >= 0 && startIndex < newItems.Count ? newItems[startIndex] : null;
        items = newItems.Where(i => File.Exists(i.Path)).ToList();
        if (items.Count == 0)
        {
            image.Source = null;
            headerTitle.Text = L.T("会议截图");
            pageText.Text = "0 / 0";
            prevBtn.IsEnabled = false;
            nextBtn.IsEnabled = false;
            copyBtn.IsEnabled = false;
            captionBar.Visibility = Visibility.Collapsed;
            return;
        }
        var mapped = target != null ? items.FindIndex(i => ReferenceEquals(i, target) || (i.Path == target.Path && i.Clock == target.Clock)) : -1;
        index = mapped >= 0 ? mapped : Math.Clamp(startIndex, 0, items.Count - 1);
        DisplayCurrent();
    }

    private void DisplayCurrent()
    {
        var item = items[index];
        image.Source = null;
        var bmp = loader(item.Path);
        if (bmp == null)
        {
            notify?.Invoke(L.T("截图文件已损坏或暂不可读取"));
            copyBtn.IsEnabled = false;
        }
        else
        {
            image.Source = bmp;
            copyBtn.IsEnabled = true;
        }

        Title = $"{L.T("会议截图")} · {item.Clock}";
        headerTitle.Text = Title;
        pageText.Text = $"{index + 1} / {items.Count}";
        prevBtn.IsEnabled = items.Count > 1 && index > 0;
        nextBtn.IsEnabled = items.Count > 1 && index < items.Count - 1;

        if (!string.IsNullOrWhiteSpace(item.Caption))
        {
            captionText.Text = item.Caption;
            captionBar.Visibility = Visibility.Visible;
        }
        else
        {
            captionText.Text = "";
            captionBar.Visibility = Visibility.Collapsed;
        }

        ResetView();
    }

    private void Step(int delta)
    {
        if (items.Count <= 1) return;
        var next = Math.Clamp(index + delta, 0, items.Count - 1);
        if (next == index) return;
        index = next;
        DisplayCurrent();
    }

    private void SetZoom(double value)
    {
        zoom = Math.Clamp(value, MinZoom, MaxZoom);
        scaleTransform.ScaleX = zoom;
        scaleTransform.ScaleY = zoom;
        if (zoom <= 1.01)
        {
            translateTransform.X = 0;
            translateTransform.Y = 0;
        }
        zoomText.Text = $"{Math.Round(zoom * 100):0}%";
        canvasHost.Cursor = zoom > 1.01 ? Cursors.SizeAll : Cursors.Arrow;
    }

    private void ResetView()
    {
        translateTransform.X = 0;
        translateTransform.Y = 0;
        SetZoom(1.0);
    }

    private void CopyCurrentImage()
    {
        if (image.Source is not BitmapSource bmp) return;
        try
        {
            Clipboard.SetImage(bmp);
            notify?.Invoke(L.T("已复制截图到剪贴板"));
        }
        catch (Exception ex)
        {
            notify?.Invoke(L.T("复制失败") + $"：{ex.Message}");
        }
    }

    private void OnCanvasWheel(object sender, MouseWheelEventArgs e)
    {
        SetZoom(e.Delta > 0 ? zoom * 1.15 : zoom / 1.15);
        e.Handled = true;
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ResetView();
            e.Handled = true;
            return;
        }
        if (zoom <= 1.01) return;
        panning = true;
        panStart = e.GetPosition(canvasHost);
        panOriginX = translateTransform.X;
        panOriginY = translateTransform.Y;
        canvasHost.CaptureMouse();
        e.Handled = true;
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!panning) return;
        var cur = e.GetPosition(canvasHost);
        translateTransform.X = panOriginX + (cur.X - panStart.X);
        translateTransform.Y = panOriginY + (cur.Y - panStart.Y);
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!panning) return;
        panning = false;
        canvasHost.ReleaseMouseCapture();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Left:
                Step(-1);
                e.Handled = true;
                break;
            case Key.Right:
                Step(1);
                e.Handled = true;
                break;
            case Key.Add:
            case Key.OemPlus:
                SetZoom(zoom * 1.25);
                e.Handled = true;
                break;
            case Key.Subtract:
            case Key.OemMinus:
                SetZoom(zoom / 1.25);
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                ResetView();
                e.Handled = true;
                break;
        }
    }

    private static Button MakeToolButton(string content, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = content,
            ToolTip = tooltip,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(2, 0, 2, 0),
            Background = Theme.SurfaceAlt,
            Foreground = Theme.Ink,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FontSize = 12,
        };
        System.Windows.Automation.AutomationProperties.SetName(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
