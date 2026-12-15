using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Flora.Mac;

/// 拾声's mark, rendered from the embedded assets/icon.png with an optional live-recording badge.
/// The menu bar shows it too, as the Windows tray does.
public static class Icons
{
    private static readonly Lazy<Bitmap> Master = new(LoadMaster);

    private static Bitmap LoadMaster()
    {
        using var stream = typeof(Icons).Assembly.GetManifestResourceStream("Flora.Mac.icon.png")
            ?? throw new InvalidOperationException("Embedded icon resource Flora.Mac.icon.png is missing.");
        return new Bitmap(stream);
    }

    /// The full-colour mark (windows, the app icon).
    public static Bitmap Mark(int size, bool live)
    {
        var bmp = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var dc = bmp.CreateDrawingContext())
        using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            dc.DrawImage(Master.Value, new Rect(0, 0, size, size));
            if (live)
            {
                var center = new Point(size * 0.82, size * 0.18);
                dc.DrawEllipse(Brushes.White, null, center, size * 0.15, size * 0.15);
                dc.DrawEllipse(new SolidColorBrush(Color.Parse("#FF3B4E")), null, center, size * 0.11, size * 0.11);
            }
        }
        return bmp;
    }

    /// The menu bar's icon: the full-colour mark as the Windows tray shows it (18 pt, drawn at 2×),
    /// with the red on-air dot while listening.
    public static Bitmap MenuBar(bool live) => Mark(36, live);

    public static Avalonia.Controls.WindowIcon Window() => new(Mark(256, false));
}
