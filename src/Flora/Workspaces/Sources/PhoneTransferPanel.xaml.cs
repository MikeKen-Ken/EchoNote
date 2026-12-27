using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App.Workspaces.Sources;

/// LAN phone transfer panel inside SourcesImportWorkspace (absorbs PhoneWindow).
public partial class PhoneTransferPanel : UserControl
{
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private PhoneHost? host;
    private LanReceiver? receiver => host?.Receiver;
    private bool showingInvite;
    private bool busy;

    public PhoneTransferPanel()
    {
        InitializeComponent();
        tick.Tick += (_, _) => OnTick();
        Loaded += (_, _) => { if (host != null) tick.Start(); };
        Unloaded += (_, _) => tick.Stop();
    }

    internal void Bind(PhoneHost? phoneHost)
    {
        host = phoneHost;
        if (host == null)
        {
            StatusText.Text = L.T("手机直传暂不可用");
            StartBtn.IsEnabled = ReplaceBtn.IsEnabled = ForgetBtn.IsEnabled = AddressBox.IsEnabled = false;
            return;
        }
        BackgroundCheck.IsChecked = host.Background;
        BackgroundCheck.IsEnabled = host.Background || receiver?.Paired == true;
        if (receiver != null) StatusText.Text = L.T("已配对，等待手机发送录音。");
        else if (host.Background) StatusText.Text = L.T("等待原局域网恢复，可关闭后台接收后更换地址。");
        if (IsLoaded) tick.Start();
        _ = WorkspaceViewModelBase.SafeRunAsync(LoadAddressesAsync);
    }

    private void OnTick()
    {
        if (host == null || busy) return;
        BackgroundCheck.IsEnabled = host.Background || receiver?.Paired == true;
        StartBtn.IsEnabled = !host.Background && AddressBox.SelectedItem != null;
        if (receiver == null) { AddressBox.IsEnabled = !host.Background; return; }
        if (host.Address != null && !AddressBox.Items.Contains(host.Address)) AddressBox.Items.Add(host.Address);
        AddressBox.SelectedItem = host.Address;
        AddressBox.IsEnabled = false;
        if (showingInvite && !receiver.HasInvitation)
        {
            showingInvite = false;
            QrImage.Source = null;
            StatusText.Text = L.T("二维码已失效，请重新开启接收。");
        }
        else if (!showingInvite && receiver.Paired)
            StatusText.Text = L.T("已配对，等待手机发送录音。");
    }

    private async Task LoadAddressesAsync()
    {
        var found = await Task.Run(() =>
        {
            var list = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                        if (!IPAddress.IsLoopback(a.Address) && LanPeer.Local(a.Address)) list.Add(a.Address.ToString());
            }
            catch (NetworkInformationException) { }
            return list;
        });
        if (host == null) return;
        foreach (var addr in found) if (!AddressBox.Items.Contains(addr)) AddressBox.Items.Add(addr);
        if (host.Address != null && AddressBox.Items.Contains(host.Address)) AddressBox.SelectedItem = host.Address;
        else if (AddressBox.Items.Count > 0 && AddressBox.SelectedIndex < 0) AddressBox.SelectedIndex = 0;

        if (receiver != null) { AddressBox.IsEnabled = false; StatusText.Text = L.T("已配对，等待手机发送录音。"); }
        else if (host.Background) { StartBtn.IsEnabled = AddressBox.IsEnabled = false; }
        else if (AddressBox.Items.Count == 0) { StatusText.Text = L.T("请连接局域网后重试。"); StartBtn.IsEnabled = AddressBox.IsEnabled = false; }
        else if (!busy) { StartBtn.IsEnabled = AddressBox.IsEnabled = true; }
    }

    private void Background_Click(object sender, RoutedEventArgs e)
    {
        if (host == null) return;
        try { host.SetBackground(BackgroundCheck.IsChecked == true); }
        catch { BackgroundCheck.IsChecked = host.Background; Dialog.Warn(Window.GetWindow(this), L.T("手机直传"), L.T("无法保存设置，请检查磁盘空间和权限。")); }
    }

    private void Start_Click(object sender, RoutedEventArgs e) => _ = WorkspaceViewModelBase.SafeRunAsync(() => BeginAsync(false));
    private void Replace_Click(object sender, RoutedEventArgs e) => _ = WorkspaceViewModelBase.SafeRunAsync(() => BeginAsync(true));

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (host == null) return;
        try { if (host.Background) host.SetBackground(false); BackgroundCheck.IsChecked = false; }
        catch { return; }
        Stop();
        AIKey.Remove(PhoneHost.Device);
        StatusText.Text = L.T("已解除配对");
    }

    private void Stop()
    {
        host?.CloseReceiver();
        BackgroundCheck.IsEnabled = false;
        showingInvite = false;
        QrImage.Source = null;
        AddressBox.IsEnabled = true;
    }

    private async Task BeginAsync(bool replace)
    {
        if (host == null || busy || AddressBox.SelectedItem is not string address) return;
        if (!replace && host.Background) return;
        if (replace && AIKey.Read(PhoneHost.Device) != null)
        {
            if (!Dialog.Confirm(Window.GetWindow(this), L.T("手机直传"), L.T("解除当前配对并生成新二维码？"), L.T("重新配对"), danger: true)) return;
            host.SetBackground(false);
            BackgroundCheck.IsChecked = false;
            Stop();
            AIKey.Remove(PhoneHost.Device);
        }
        busy = true;
        StartBtn.IsEnabled = ForgetBtn.IsEnabled = AddressBox.IsEnabled = false;
        try
        {
            var old = receiver;
            Stop();
            AddressBox.IsEnabled = false;
            if (old != null) await old.Completion;
            var identity = AIKey.Read(PhoneHost.Identity) ?? await Task.Run(LanReceiver.CreateIdentity);
            if (!AIKey.Save(PhoneHost.Identity, identity)) throw new IOException();
            LanReceiver? current = null;
            current = host.Open(address, identity,
                endpoint => Dispatcher.InvokeAsync(() => receiver == current &&
                    Dialog.Confirm(Window.GetWindow(this), L.T("手机直传"), L.F("允许来自 {0} 的手机发送录音？", endpoint), L.T("确定"), defaultCancel: true)).Task);
            if (current.Paired) StatusText.Text = L.T("已配对，等待手机发送录音。");
            else
            {
                showingInvite = true;
                QrImage.Source = RenderQrMatrix(ConfigPairing.EncodeQrMatrix(current.Invite().Encode(), 4));
                StatusText.Text = L.T("请在两分钟内扫码，并在电脑确认。");
            }
        }
        catch { Stop(); StatusText.Text = L.T("无法接收，请检查网络和端口。"); }
        finally { busy = false; StartBtn.IsEnabled = ForgetBtn.IsEnabled = true; }
    }

    internal static BitmapSource RenderQrMatrix(bool[,] matrix)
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
