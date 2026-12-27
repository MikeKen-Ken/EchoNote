using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Flora.Localization;

namespace Flora.App;

/// Fullscreen interactive region capture overlay backed by Win32 BitBlt (zero external dependencies, multi-monitor safe).
public sealed class ScreenSnipWindow : Window
{
    private readonly BitmapSource fullCapture;
    private readonly double originX;
    private readonly double originY;
    private readonly double scaleX;
    private readonly double scaleY;

    private readonly Canvas canvas = new();
    private readonly Rectangle selectionRect;
    private Point? dragStart;
    private Rect selectionDip;

    public byte[]? CapturedPng { get; private set; }

    private ScreenSnipWindow(BitmapSource capture, int vx, int vy, double leftDip, double topDip, double widthDip, double heightDip, double sx, double sy)
    {
        fullCapture = capture;
        virtualX = vx;
        virtualY = vy;
        originX = leftDip;
        originY = topDip;
        scaleX = sx;
        scaleY = sy;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        AllowsTransparency = false;
        Cursor = Cursors.Cross;
        Left = leftDip;
        Top = topDip;
        Width = widthDip;
        Height = heightDip;
        if (Application.Current is App) App.Model?.FollowCaptureSetting(this);

        var root = new Grid();
        root.Children.Add(new Image { Source = capture, Stretch = Stretch.Fill });
        root.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x55, 0x10, 0x13, 0x20)) });

        selectionRect = new Rectangle
        {
            Stroke = Theme.Primary,
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(0x22, 0x4F, 0x5B, 0xD5)),
            Visibility = Visibility.Collapsed,
        };
        canvas.Children.Add(selectionRect);
        root.Children.Add(canvas);

        // Top floating helper pill
        var hintBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x1B, 0x1E, 0x2B)),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 22, 0, 0),
        };
        var barRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        barRow.Children.Add(new TextBlock
        {
            Text = L.T("拖动框选 PPT 或画面区域 · Enter 截取全屏 · Esc 取消"),
            Foreground = Brushes.White,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        });
        var fullBtn = new Button
        {
            Content = L.T("截取全屏"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 12,
            Cursor = Cursors.Hand,
        };
        fullBtn.Click += (_, _) => CaptureAndClose(new Int32Rect(0, 0, fullCapture.PixelWidth, fullCapture.PixelHeight));
        barRow.Children.Add(fullBtn);
        hintBar.Child = barRow;
        root.Children.Add(hintBar);

        Content = root;

        MouseLeftButtonDown += (_, e) =>
        {
            dragStart = e.GetPosition(canvas);
            selectionDip = new Rect(dragStart.Value, new Size(0, 0));
            Canvas.SetLeft(selectionRect, dragStart.Value.X);
            Canvas.SetTop(selectionRect, dragStart.Value.Y);
            selectionRect.Width = 0;
            selectionRect.Height = 0;
            selectionRect.Visibility = Visibility.Visible;
            CaptureMouse();
        };
        MouseMove += (_, e) =>
        {
            if (dragStart is not { } start) return;
            var cur = e.GetPosition(canvas);
            var x = Math.Min(start.X, cur.X);
            var y = Math.Min(start.Y, cur.Y);
            var w = Math.Abs(cur.X - start.X);
            var h = Math.Abs(cur.Y - start.Y);
            selectionDip = new Rect(x, y, w, h);
            Canvas.SetLeft(selectionRect, x);
            Canvas.SetTop(selectionRect, y);
            selectionRect.Width = w;
            selectionRect.Height = h;
        };
        MouseLeftButtonUp += (_, _) =>
        {
            if (dragStart == null) return;
            dragStart = null;
            ReleaseMouseCapture();
            if (selectionDip.Width < 16 || selectionDip.Height < 16)
            {
                selectionRect.Visibility = Visibility.Collapsed;
                return;
            }
            var topLeftScreen = PointToScreen(new Point(selectionDip.Left, selectionDip.Top));
            var bottomRightScreen = PointToScreen(new Point(selectionDip.Right, selectionDip.Bottom));
            var crop = MapSelectionToPixels(
                topLeftScreen.X, topLeftScreen.Y,
                bottomRightScreen.X, bottomRightScreen.Y,
                virtualX, virtualY,
                fullCapture.PixelWidth, fullCapture.PixelHeight);
            CaptureAndClose(crop);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CancelDrag();
                DialogResult = false;
                Close();
            }
            else if (e.Key == Key.Enter) CaptureAndClose(new Int32Rect(0, 0, fullCapture.PixelWidth, fullCapture.PixelHeight));
        };
        Deactivated += (_, _) => CancelDrag();
    }

    private readonly int virtualX;
    private readonly int virtualY;

    private void CancelDrag()
    {
        dragStart = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        selectionRect.Visibility = Visibility.Collapsed;
    }

    internal static Int32Rect MapSelectionToPixels(double x1, double y1, double x2, double y2,
        int virtualX, int virtualY, int pixelWidth, int pixelHeight)
    {
        var minX = Math.Min(x1, x2) - virtualX;
        var minY = Math.Min(y1, y2) - virtualY;
        var maxX = Math.Max(x1, x2) - virtualX;
        var maxY = Math.Max(y1, y2) - virtualY;
        var maxW = Math.Max(1, pixelWidth);
        var maxH = Math.Max(1, pixelHeight);
        var px = Math.Clamp((int)Math.Round(minX), 0, maxW - 1);
        var py = Math.Clamp((int)Math.Round(minY), 0, maxH - 1);
        var pw = Math.Clamp((int)Math.Round(maxX - minX), 1, maxW - px);
        var ph = Math.Clamp((int)Math.Round(maxY - minY), 1, maxH - py);
        return new Int32Rect(px, py, pw, ph);
    }

    private void CaptureAndClose(Int32Rect crop)
    {
        try
        {
            BitmapSource src = crop.Width == fullCapture.PixelWidth && crop.Height == fullCapture.PixelHeight
                ? fullCapture
                : new CroppedBitmap(fullCapture, crop);
            // Resize very large captures (>1600px wide) to keep disk and AI vision payload crisp and compact.
            if (src.PixelWidth > 1600)
            {
                var ratio = 1600.0 / src.PixelWidth;
                src = new TransformedBitmap(src, new ScaleTransform(ratio, ratio));
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(src));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            CapturedPng = ms.ToArray();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Debug($"snip: encode failed ({ex.GetType().Name})");
            DialogResult = false;
        }
        Close();
    }

    /// Captures the current desktop and opens the interactive snipping overlay; returns PNG bytes or null if cancelled.
    public static byte[]? Capture()
    {
        var vx = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        var vy = GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        var vw = GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
        var vh = GetSystemMetrics(79); // SM_CYVIRTUALSCREEN
        if (vw <= 0 || vh <= 0) return null;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        BitmapSource? bmp = null;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;
            hBitmap = CreateCompatibleBitmap(screenDc, vw, vh);
            if (hBitmap == IntPtr.Zero) return null;
            var old = SelectObject(memDc, hBitmap);
            if (old == IntPtr.Zero) return null;
            try
            {
                if (!BitBlt(memDc, 0, 0, vw, vh, screenDc, vx, vy, 0x00CC0020)) return null; // SRCCOPY
            }
            finally
            {
                SelectObject(memDc, old);
            }
            bmp = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        if (bmp == null) return null;

        var leftDip = SystemParameters.VirtualScreenLeft;
        var topDip = SystemParameters.VirtualScreenTop;
        var widthDip = SystemParameters.VirtualScreenWidth;
        var heightDip = SystemParameters.VirtualScreenHeight;
        var sx = vw / Math.Max(1.0, widthDip);
        var sy = vh / Math.Max(1.0, heightDip);

        var win = new ScreenSnipWindow(bmp, vx, vy, leftDip, topDip, widthDip, heightDip, sx, sy);
        return win.ShowDialog() == true ? win.CapturedPng : null;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
}
