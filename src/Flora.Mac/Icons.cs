using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Flora.Mac;

/// 拾声's mark, rendered from the embedded assets/icon.png with an optional live-recording badge,
/// plus an 18pt monochrome macOS menu-bar Template icon.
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
                dc.DrawEllipse(Palette.OnPrimaryText, null, center, size * 0.15, size * 0.15);
                dc.DrawEllipse(Palette.LiveDot, null, center, size * 0.11, size * 0.11);
            }
        }
        return bmp;
    }

    /// The menu bar's icon: 18pt monochrome Template waveform/note mark (drawn at 2x = 36x36)
    /// with an optional live indicator dot while listening.
    public static Bitmap MenuBar(bool live)
    {
        const int size = 36;
        var bmp = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var dc = bmp.CreateDrawingContext())
        {
            void DrawGlyph(Pen p)
            {
                // Outer rounded note frame (18pt template safe padding)
                dc.DrawRectangle(null, p, new RoundedRect(new Rect(5, 6, 26, 24), 5));
                // Crisp waveform bars inside the frame
                dc.DrawLine(p, new Point(10.5, 18), new Point(12.5, 18));
                dc.DrawLine(p, new Point(15.5, 14.5), new Point(15.5, 21.5));
                dc.DrawLine(p, new Point(19.5, 11.5), new Point(19.5, 24.5));
                dc.DrawLine(p, new Point(23.5, 15.5), new Point(23.5, 20.5));
                dc.DrawLine(p, new Point(26, 18), new Point(27.5, 18));
            }
            if (live)
            {
                // When IsTemplateIcon=false (to keep the red live dot), draw an adaptive halo + foreground stroke
                // so the waveform remains legible on both light and dark macOS menu bars.
                var halo = Palette.IsDark ? Palette.MenuBarTemplate : Palette.SubtitleBg;
                var fg = Palette.IsDark ? Palette.OnPrimaryText : Palette.MenuBarTemplate;
                DrawGlyph(new Pen(halo, 4.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
                DrawGlyph(new Pen(fg, 2.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
                var center = new Point(size * 0.82, size * 0.18);
                dc.DrawEllipse(Palette.OnPrimaryText, null, center, size * 0.15, size * 0.15);
                dc.DrawEllipse(Palette.LiveDot, null, center, size * 0.11, size * 0.11);
            }
            else
            {
                DrawGlyph(new Pen(Palette.MenuBarTemplate, 2.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
            }
        }
        return bmp;
    }

    public static Avalonia.Controls.WindowIcon Window() => new(Mark(256, false));
}
