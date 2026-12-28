using Avalonia;
using Avalonia.Controls;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// 同步配置到手机 (the Windows app's PairingWindow): an offline, PIN-encrypted QR code and pairing
/// string that carry the cloud sync and AI service settings to the phone, without typing long keys.
public sealed class PairingWindow : Window
{
    private readonly MacAppModel model;
    private readonly CheckBox includeSyncBox;
    private readonly CheckBox includeAiBox;
    private readonly Path qr = new() { Fill = Palette.Ink, Stretch = Stretch.Uniform, Width = 228, Height = 228, IsVisible = false };
    private readonly TextBlock emptyNote;
    private readonly TextBlock pinText = new() { FontSize = 19, FontWeight = FontWeight.Bold, Foreground = Palette.Primary, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock copyStatus = new() { FontSize = 12, Foreground = Palette.OnAir, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), IsVisible = false };
    private readonly Button copyBtn = new() { Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(16, 6) };

    private string currentPin = ConfigPairing.GenerateStrongPin();
    private string? currentCode;
    private int copyEpoch;
    private int rebuildEpoch;

    public PairingWindow(MacAppModel model)
    {
        this.model = model;
        Title = L.T("同步配置到手机");
        Icon = Icons.Window();
        Width = 456;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        Background = Palette.Surface;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(24, 20) };
        root.Children.Add(new TextBlock { Text = L.T("同步配置到手机"), FontSize = 19, FontWeight = FontWeight.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = L.T("在手机版拾声的「设置 › 云同步」里扫码、选截图或粘贴加密配对码，即可一键导入。全程本机加密，不经过任何服务器。"),
            FontSize = 12.5, Foreground = Palette.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 14),
        });

        var sync = model.Settings.Sync;
        var hasSync = !string.IsNullOrWhiteSpace(sync.ServerUrl) && !string.IsNullOrWhiteSpace(sync.Username)
            && !string.IsNullOrWhiteSpace(Flora.Sync.SyncSecrets.ReadPassword());
        var ai = model.Settings.ActiveProvider();
        var hasAi = ai != null && !string.IsNullOrWhiteSpace(ai.BaseUrl) && !string.IsNullOrWhiteSpace(ai.Model)
            && (ai.Info.KeyOptional || !string.IsNullOrWhiteSpace(AIKey.Read(ai.Id)));
        includeSyncBox = new CheckBox
        {
            Content = hasSync ? L.T("包含云同步配置（含账号密码与端到端口令）") : L.T("包含云同步配置（尚未保存云同步凭据）"),
            IsChecked = hasSync, IsEnabled = hasSync, FontSize = 13, Margin = new Thickness(0, 0, 0, 4),
        };
        includeAiBox = new CheckBox
        {
            Content = hasAi ? L.F("包含当前 AI 服务（{0}，含 API Key）", model.Ai.Describe) : L.T("包含当前 AI 服务（尚未配置 AI 服务）"),
            IsChecked = hasAi, IsEnabled = hasAi, FontSize = 13, Margin = new Thickness(0, 0, 0, 14),
        };
        includeSyncBox.IsCheckedChanged += (_, _) => Rebuild();
        includeAiBox.IsCheckedChanged += (_, _) => Rebuild();
        root.Children.Add(includeSyncBox);
        root.Children.Add(includeAiBox);

        emptyNote = new TextBlock
        {
            FontSize = 12.5, Foreground = Palette.Grey, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12),
        };
        root.Children.Add(new Border
        {
            Background = Palette.OnPrimaryText, BorderBrush = Palette.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14),
            Child = new Grid { Width = 228, Height = 228, Children = { qr, emptyNote } },
        });

        var regen = new Button { Classes = { "ghost" }, Content = L.T("换一个"), VerticalAlignment = VerticalAlignment.Center };
        regen.Click += (_, _) =>
        {
            currentPin = ConfigPairing.GenerateStrongPin();
            Rebuild();
        };
        DockPanel.SetDock(regen, Dock.Right);
        var pinInfo = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = L.T("12 位高安全配对解锁码（手机导入时输入）"), FontSize = 11.5, Foreground = Palette.Grey }, pinText },
        };
        root.Children.Add(new Border
        {
            Background = Palette.PrimarySoft, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10), Margin = new Thickness(0, 0, 0, 16),
            Child = new DockPanel { Children = { regen, pinInfo } },
        });
        root.Children.Add(copyStatus);

        var close = new Button { Content = L.T("关闭"), Padding = new Thickness(20, 6) };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        copyBtn.Content = L.T("复制加密配对码");
        copyBtn.Click += async (_, _) => await Copy();
        root.Children.Add(new DockPanel { Children = { close, copyBtn } });

        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Opened += (_, _) => Rebuild();
    }

    private async Task Copy()
    {
        if (string.IsNullOrEmpty(currentCode) || Clipboard is not { } clipboard) return;
        var epoch = ++copyEpoch;
        await clipboard.SetTextAsync(currentCode);
        copyBtn.Content = L.T("✓ 已复制配对码");
        copyBtn.Background = Palette.OnAir;
        copyStatus.Text = L.T("✓ 已复制到剪贴板，请在手机端粘贴并输入上方配对解锁码");
        copyStatus.IsVisible = true;
        await Task.Delay(2500);
        if (epoch != copyEpoch || !IsVisible) return;
        copyBtn.Content = L.T("复制加密配对码");
        copyBtn.ClearValue(BackgroundProperty);
    }

    private async void Rebuild()
    {
        var epoch = ++rebuildEpoch;
        copyEpoch++;
        copyBtn.Content = L.T("复制加密配对码");
        copyBtn.ClearValue(BackgroundProperty);
        copyStatus.IsVisible = false;
        pinText.Text = ConfigPairing.FormatPin(currentPin);
        var includeSync = includeSyncBox.IsChecked == true;
        var includeAi = includeAiBox.IsChecked == true;
        var pin = currentPin;
        copyBtn.IsEnabled = false;
        if (!includeSync && !includeAi)
        {
            ShowEmpty(L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。"));
            return;
        }
        if (!qr.IsVisible) ShowEmpty(L.T("正在生成加密二维码…"));
        // Encrypting and laying out the code take a moment: off the UI thread.
        var (code, matrix) = await Task.Run<(string?, bool[,]?)>(() =>
        {
            var payload = ConfigPairing.BuildPayload(model.Settings, includeSync, includeAi);
            if (payload.Sync == null && payload.Ai == null) return (null, null);
            var c = ConfigPairing.Encode(payload, pin);
            return (c, ConfigPairing.EncodeQrMatrix(c, quietZone: 2));
        });
        if (epoch != rebuildEpoch || !IsVisible) return;
        if (code == null || matrix == null)
        {
            ShowEmpty(L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。"));
            return;
        }
        currentCode = code;
        qr.Data = Squares(matrix);
        qr.IsVisible = true;
        emptyNote.IsVisible = false;
        copyBtn.IsEnabled = true;
    }

    private void ShowEmpty(string note)
    {
        currentCode = null;
        qr.IsVisible = false;
        emptyNote.Text = note;
        emptyNote.IsVisible = true;
    }

    /// The code's dark modules as one shape, drawn sharp at any size; the light quiet zone is kept by
    /// a transparent frame square so `Stretch` doesn't crop it.
    private static Geometry Squares(bool[,] matrix)
    {
        var rows = matrix.GetLength(0);
        var cols = matrix.GetLength(1);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            for (var y = 0; y < rows; y++)
                for (var x = 0; x < cols; x++)
                {
                    if (!matrix[y, x]) continue;
                    ctx.BeginFigure(new Point(x, y), true);
                    ctx.LineTo(new Point(x + 1, y));
                    ctx.LineTo(new Point(x + 1, y + 1));
                    ctx.LineTo(new Point(x, y + 1));
                    ctx.EndFigure(true);
                }
            // The frame: two zero-area points at the corners fix the bounds to the whole matrix.
            ctx.BeginFigure(new Point(0, 0), false);
            ctx.LineTo(new Point(0, 0));
            ctx.EndFigure(false);
            ctx.BeginFigure(new Point(cols, rows), false);
            ctx.LineTo(new Point(cols, rows));
            ctx.EndFigure(false);
        }
        return g;
    }
}
