using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Flora.App.ViewModels;
using Flora.Localization;
using Flora.Sync;

namespace Flora.App.Workspaces.Settings;

/// Inline Cloud Pairing QR / PIN panel inside Settings Category 5 (absorbs PairingWindow).
public partial class SettingsPairingPanel : UserControl
{
    private AppModel? model;
    private string currentPin = ConfigPairing.GenerateStrongPin();
    private string? currentCode;
    private int rebuildEpoch;

    public SettingsPairingPanel() => InitializeComponent();

    public void Bind(AppModel appModel)
    {
        model = appModel;
        RefreshOptions();
        if (BodyPanel.Visibility == Visibility.Visible)
            _ = WorkspaceViewModelBase.SafeRunAsync(RebuildAsync);
    }

    private void RefreshOptions()
    {
        if (model == null) return;
        var hasSync = !string.IsNullOrWhiteSpace(model.Settings.Sync.ServerUrl)
            && !string.IsNullOrWhiteSpace(model.Settings.Sync.Username)
            && !string.IsNullOrWhiteSpace(SyncSecrets.ReadPassword());
        var activeAi = model.Settings.ActiveProvider();
        var hasAi = activeAi != null && !string.IsNullOrWhiteSpace(activeAi.BaseUrl) && !string.IsNullOrWhiteSpace(activeAi.Model)
            && (activeAi.Info.KeyOptional || !string.IsNullOrWhiteSpace(AIKey.Read(activeAi.Id)));

        IncludeSyncBox.Content = hasSync ? L.T("包含云同步配置（含账号密码与端到端口令）") : L.T("包含云同步配置（尚未保存云同步凭据）");
        IncludeSyncBox.IsEnabled = hasSync;
        if (!hasSync) IncludeSyncBox.IsChecked = false;
        else if (BodyPanel.Visibility != Visibility.Visible) IncludeSyncBox.IsChecked = true;

        IncludeAiBox.Content = hasAi ? L.F("包含当前 AI 服务（{0}，含 API Key）", model.Ai.Describe) : L.T("包含当前 AI 服务（尚未配置 AI 服务）");
        IncludeAiBox.IsEnabled = hasAi;
        if (!hasAi) IncludeAiBox.IsChecked = false;
        else if (BodyPanel.Visibility != Visibility.Visible) IncludeAiBox.IsChecked = true;
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var open = BodyPanel.Visibility != Visibility.Visible;
        BodyPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ToggleBtn.Content = L.T(open ? "收起配对码" : "生成手机配对码");
        if (open)
        {
            RefreshOptions();
            _ = WorkspaceViewModelBase.SafeRunAsync(RebuildAsync);
        }
    }

    private void Option_Click(object sender, RoutedEventArgs e) =>
        _ = WorkspaceViewModelBase.SafeRunAsync(RebuildAsync);

    private void Regen_Click(object sender, RoutedEventArgs e)
    {
        currentPin = ConfigPairing.GenerateStrongPin();
        _ = WorkspaceViewModelBase.SafeRunAsync(RebuildAsync);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(currentCode)) return;
        try
        {
            Clipboard.SetDataObject(currentCode, true);
            CopyStatus.Text = L.T("✓ 已复制到剪贴板，请在手机端粘贴并输入上方配对解锁码");
            CopyStatus.Visibility = Visibility.Visible;
        }
        catch { CopyStatus.Text = L.T("剪贴板暂时被占用，请再点一次复制"); CopyStatus.Visibility = Visibility.Visible; }
    }

    private async Task RebuildAsync()
    {
        if (model == null) return;
        var epoch = ++rebuildEpoch;
        CopyStatus.Visibility = Visibility.Collapsed;
        PinText.Text = ConfigPairing.FormatPin(currentPin);
        var incSync = IncludeSyncBox.IsChecked == true;
        var incAi = IncludeAiBox.IsChecked == true;
        var pin = currentPin;
        if (!incSync && !incAi)
        {
            currentCode = null; QrImage.Source = null; QrImage.Visibility = Visibility.Collapsed;
            EmptyNote.Text = L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。");
            EmptyNote.Visibility = Visibility.Visible; CopyBtn.IsEnabled = false;
            return;
        }
        CopyBtn.IsEnabled = false;
        try
        {
            var res = await Task.Run<(string? Code, BitmapSource? Image)>(() =>
            {
                var payload = ConfigPairing.BuildPayload(model.Settings, incSync, incAi);
                if (payload.Sync == null && payload.Ai == null) return (null, null);
                var code = ConfigPairing.Encode(payload, pin);
                return (code, RenderMatrix(ConfigPairing.EncodeQrMatrix(code, 2)));
            });
            if (epoch != rebuildEpoch) return;
            if (res.Code == null || res.Image == null)
            {
                currentCode = null; QrImage.Source = null; QrImage.Visibility = Visibility.Collapsed;
                EmptyNote.Text = L.T("请先勾选至少一项已保存的配置（云同步或 AI 服务）。");
                EmptyNote.Visibility = Visibility.Visible; CopyBtn.IsEnabled = false;
                return;
            }
            currentCode = res.Code;
            QrImage.Source = res.Image;
            QrImage.Visibility = Visibility.Visible;
            EmptyNote.Visibility = Visibility.Collapsed;
            CopyBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            Log.Debug($"pairing: rebuild failed ({ex.GetType().Name})");
            if (epoch != rebuildEpoch) return;
            currentCode = null; QrImage.Source = null; QrImage.Visibility = Visibility.Collapsed;
            EmptyNote.Text = L.T("无法生成加密二维码，请检查本机配置后重试。");
            EmptyNote.Visibility = Visibility.Visible; CopyBtn.IsEnabled = false;
        }
    }

    private static BitmapSource RenderMatrix(bool[,] matrix)
    {
        var rows = matrix.GetLength(0);
        var cols = matrix.GetLength(1);
        var stride = cols * 4;
        var pixels = new byte[rows * stride];
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                var off = y * stride + x * 4;
                if (matrix[y, x]) { pixels[off] = 0x35; pixels[off + 1] = 0x22; pixels[off + 2] = 0x1E; pixels[off + 3] = 0xFF; }
                else { pixels[off] = 0xFF; pixels[off + 1] = 0xFF; pixels[off + 2] = 0xFF; pixels[off + 3] = 0xFF; }
            }
        var bmp = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }
}
