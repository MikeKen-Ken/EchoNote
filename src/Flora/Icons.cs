using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Flora.App;

/// 拾声's mark, rendered from the embedded assets/icon.png with an optional live-recording badge.
public static class Icons
{
    private static readonly Lazy<BitmapSource> Master = new(LoadMaster);

    private static BitmapSource LoadMaster()
    {
        using var stream = typeof(Icons).Assembly.GetManifestResourceStream("Flora.App.icon.png")
            ?? throw new InvalidOperationException("Embedded icon resource Flora.App.icon.png is missing.");
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static Brush Solid(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    public static BitmapSource Mark(int size, bool live)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(Master.Value, new Rect(0, 0, size, size));
            if (live)
            {
                // On air: a red dot in the top right corner, ringed so it reads on any background.
                var center = new Point(size * 0.82, size * 0.18);
                dc.DrawEllipse(Brushes.White, null, center, size * 0.15, size * 0.15);
                dc.DrawEllipse(Solid("#FF3B4E"), null, center, size * 0.11, size * 0.11);
            }
        }
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        return bmp;
    }

    private static readonly Dictionary<bool, System.Drawing.Icon> TrayIcons = new();

    /// The tray wants a Win32 icon.
    public static System.Drawing.Icon Tray(bool live)
    {
        if (TrayIcons.TryGetValue(live, out var cached)) return cached;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Mark(32, live)));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;
        using var bitmap = new System.Drawing.Bitmap(ms);
        var icon = System.Drawing.Icon.FromHandle(bitmap.GetHicon());
        TrayIcons[live] = icon;
        return icon;
    }

    /// Writes the mark as a multi-size .ico (PNG entries, which Windows Vista+ reads) for the exe and
    /// the installer: `Flora.exe --export-icon assets\Flora.ico`.
    public static void SaveIco(string path)
    {
        int[] sizes = [16, 24, 32, 48, 64, 128, 256];
        var pngs = sizes.Select(size =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Mark(size, false)));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }).ToList();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0);
        w.Write((short)1); // icon
        w.Write((short)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(pngs[i].Length);
            w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var png in pngs) w.Write(png);
    }
}
