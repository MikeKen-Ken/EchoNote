using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Flora.Localization;

namespace Flora.App;

/// Displays an offline PIN-encrypted QR code and copyable pairing string so the user can transfer
/// cloud sync + AI provider settings from Windows to Android in seconds without typing long keys.
public sealed class PairingWindow : Window
{
    private readonly AppModel model;
    private readonly CheckBox includeSyncBox;
    private readonly CheckBox includeAiBox;
    private readonly Image qrImage;
    private readonly TextBlock emptyNote;
    private readonly TextBlock pinText;
    private readonly TextBlock copyStatus;
    private readonly Button copyBtn;

    private string currentPin = ConfigPairing.GeneratePin();
    private string? currentCode;
    private int copyEpoch;
    private int rebuildEpoch;

    public PairingWindow(AppModel model)
    {
        this.model = model;
        Title = L.T("同步配置到手机");
        Width = 456;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Background = Theme.Surface;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        root.Children.Add(new TextBlock
        {
            Text = L.T("同步配置到手机"),
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
        });
        root.Children.Add(new TextBlock
        {
            Text = L.T("在手机版拾声的「设置 › 云同步」里扫码、选截图或粘贴加密配对码，即可一键导入。全程本机加密，不经过任何服务器。"),
            FontSize = 12.5,
            Foreground = Theme.Grey,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 14),
        });

        var hasSync = !string.IsNullOrWhiteSpace(model.Settings.Sync.ServerUrl)
            && !string.IsNullOrWhiteSpace(model.Settings.Sync.Username)
            && !string.IsNullOrWhiteSpace(Sync.SyncSecrets.ReadPassword());
        var activeAi = model.Settings.ActiveProvider();
        var hasAi = activeAi != null
            && !string.IsNullOrWhiteSpace(activeAi.BaseUrl)
            && !string.IsNullOrWhiteSpace(activeAi.Model)
            && (activeAi.Info.KeyOptional || !string.IsNullOrWhiteSpace(AIKey.Read(activeAi.Id)));

        includeSyncBox = new CheckBox
        {
            Content = hasSync
                ? L.T("包含云同步配置（含账号密码与端到端口令）")
                : L.T("包含云同步配置（尚未保存云同步凭据）"),
            IsChecked = hasSync,
            IsEnabled = hasSync,
            FontSize = 13,
            Foreground = Theme.Ink,
            Margin = new Thickness(0, 0, 0, 8),
        };
        includeSyncBox.Checked += (_, _) => Rebuild();
        includeSyncBox.Unchecked += (_, _) => Rebuild();
        root.Children.Add(includeSyncBox);

        includeAiBox = new CheckBox
        {
            Content = hasAi
                ? L.F("包含当前 AI 服务（{0}，含 API Key）", model.Ai.Describe)
                : L.T("包含当前 AI 服务（尚未配置 AI 服务）"),
            IsChecked = hasAi,
            IsEnabled = hasAi,
            FontSize = 13,
            Foreground = Theme.Ink,
            Margin = new Thickness(0, 0, 0, 14),
        };
        includeAiBox.Checked += (_, _) => Rebuild();
        includeAiBox.Unchecked += (_, _) => Rebuild();
        root.Children.Add(includeAiBox);

        var qrBox = new Border
        {
            Background = Theme.OnPrimaryText,
            BorderBrush = Theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 14),
        };
        var qrGrid = new Grid { Width = 228, Height = 228 };
        qrImage = new Image
        {
            Width = 228,
            Height = 228,
            Stretch = Stretch.Uniform,
        };
        RenderOptions.SetBitmapScalingMode(qrImage, BitmapScalingMode.NearestNeighbor);
        emptyNote = new TextBlock
        {
            Text = L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。"),
            FontSize = 12.5,
            Foreground = Theme.Grey,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12),
        };
        qrGrid.Children.Add(qrImage);
        qrGrid.Children.Add(emptyNote);
        qrBox.Child = qrGrid;
        root.Children.Add(qrBox);

        var pinCard = new Border
        {
            Background = Theme.PrimarySoft,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 16),
        };
        var pinRow = new DockPanel();
        var regenBtn = new Button
        {
            Style = (Style)FindResource("GhostBtn"),
            Content = L.T("换一个"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        regenBtn.Click += (_, _) =>
        {
            currentPin = ConfigPairing.GeneratePin();
            Rebuild();
        };
        DockPanel.SetDock(regenBtn, Dock.Right);
        pinRow.Children.Add(regenBtn);

        var pinInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        pinInfo.Children.Add(new TextBlock
        {
            Text = L.T("6 位配对解锁码（手机导入时输入）"),
            FontSize = 11.5,
            Foreground = Theme.Grey,
        });
        pinText = new TextBlock
        {
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = Theme.Primary,
            Margin = new Thickness(0, 2, 0, 0),
        };
        pinInfo.Children.Add(pinText);
        pinRow.Children.Add(pinInfo);
        pinCard.Child = pinRow;
        root.Children.Add(pinCard);

        copyStatus = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.OnAir,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(copyStatus);

        var footer = new DockPanel();
        var closeBtn = new Button
        {
            Style = (Style)FindResource("Btn"),
            Content = L.T("关闭"),
            Padding = new Thickness(20, 6, 20, 6),
        };
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);

        copyBtn = new Button
        {
            Style = (Style)FindResource("PrimaryBtn"),
            Content = L.T("复制加密配对码"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(16, 6, 16, 6),
        };
        copyBtn.Click += async (_, _) =>
        {
            var code = currentCode;
            if (string.IsNullOrEmpty(code)) return;
            var epoch = ++copyEpoch;
            // Paint the green confirmation first so click feedback is instant even if Win32 clipboard contends with an emulator bridge.
            copyBtn.Content = L.T("✓ 已复制配对码");
            copyBtn.Background = Theme.OnAir;
            copyStatus.Text = L.T("✓ 已复制到剪贴板，请在手机端粘贴并输入上方 6 位解锁码");
            copyStatus.Visibility = Visibility.Visible;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
            if (!TryCopyClipboard(code))
            {
                copyStatus.Text = L.T("剪贴板暂时被占用，请再点一次复制");
                copyBtn.Content = L.T("复制加密配对码");
                copyBtn.ClearValue(BackgroundProperty);
                return;
            }
            await Task.Delay(2500);
            if (epoch == copyEpoch && IsLoaded)
            {
                copyBtn.Content = L.T("复制加密配对码");
                copyBtn.ClearValue(BackgroundProperty);
            }
        };
        footer.Children.Add(copyBtn);
        root.Children.Add(footer);

        Content = root;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => Rebuild();
    }

    private static bool TryCopyClipboard(string text)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
        return false;
    }

    private async void Rebuild()
    {
        var epoch = ++rebuildEpoch;
        copyEpoch++;
        copyBtn.Content = L.T("复制加密配对码");
        copyBtn.ClearValue(BackgroundProperty);
        copyStatus.Visibility = Visibility.Collapsed;
        pinText.Text = $"{currentPin[..3]} {currentPin[3..]}";

        var includeSync = includeSyncBox.IsChecked == true;
        var includeAi = includeAiBox.IsChecked == true;
        var pin = currentPin;

        if (!includeSync && !includeAi)
        {
            currentCode = null;
            qrImage.Source = null;
            qrImage.Visibility = Visibility.Collapsed;
            emptyNote.Text = L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。");
            emptyNote.Visibility = Visibility.Visible;
            copyBtn.IsEnabled = false;
            return;
        }

        copyBtn.IsEnabled = false;
        if (qrImage.Source == null)
        {
            qrImage.Visibility = Visibility.Collapsed;
            emptyNote.Text = L.T("正在生成加密二维码…");
            emptyNote.Visibility = Visibility.Visible;
        }

        (string? Code, BitmapSource? Image) result;
        try
        {
            result = await Task.Run<(string? Code, BitmapSource? Image)>(() =>
            {
                var payload = ConfigPairing.BuildPayload(model.Settings, includeSync, includeAi);
                if (payload.Sync == null && payload.Ai == null) return (null, null);
                var code = ConfigPairing.Encode(payload, pin);
                var matrix = ConfigPairing.EncodeQrMatrix(code, quietZone: 2);
                return (code, RenderMatrix(matrix));
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"pairing: rebuild failed ({ex.GetType().Name})");
            if (epoch != rebuildEpoch || !IsLoaded) return;
            currentCode = null;
            qrImage.Source = null;
            qrImage.Visibility = Visibility.Collapsed;
            emptyNote.Text = L.T("无法生成加密二维码，请检查本机配置后重试。");
            emptyNote.Visibility = Visibility.Visible;
            copyBtn.IsEnabled = false;
            return;
        }

        if (epoch != rebuildEpoch || !IsLoaded) return;

        if (result.Code == null || result.Image == null)
        {
            currentCode = null;
            qrImage.Source = null;
            qrImage.Visibility = Visibility.Collapsed;
            emptyNote.Text = L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。");
            emptyNote.Visibility = Visibility.Visible;
            copyBtn.IsEnabled = false;
            return;
        }

        currentCode = result.Code;
        qrImage.Source = result.Image;
        qrImage.Visibility = Visibility.Visible;
        emptyNote.Visibility = Visibility.Collapsed;
        copyBtn.IsEnabled = true;
    }

    internal static BitmapSource RenderMatrix(bool[,] matrix)
    {
        var rows = matrix.GetLength(0);
        var cols = matrix.GetLength(1);
        var stride = cols * 4;
        var pixels = new byte[rows * stride];
        for (var y = 0; y < rows; y++)
        {
            for (var x = 0; x < cols; x++)
            {
                var off = y * stride + x * 4;
                if (matrix[y, x])
                {
                    // Dark ink (#1E2235) in BGRA32.
                    pixels[off] = 0x35;
                    pixels[off + 1] = 0x22;
                    pixels[off + 2] = 0x1E;
                    pixels[off + 3] = 0xFF;
                }
                else
                {
                    pixels[off] = 0xFF;
                    pixels[off + 1] = 0xFF;
                    pixels[off + 2] = 0xFF;
                    pixels[off + 3] = 0xFF;
                }
            }
        }
        var bmp = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }
}
