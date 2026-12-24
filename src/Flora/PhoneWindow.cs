using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Flora.Localization;

namespace Flora.App;

internal sealed class PhoneWindow : Window
{
    private readonly CheckBox background = new() { Margin = new Thickness(0, 10, 0, 4) };
    private readonly ComboBox addresses = new() { MinWidth = 180, Padding = new Thickness(7) };
    private readonly Image qr = new() { Width = 220, Height = 220, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly PhoneHost host;
    private LanReceiver? receiver => host.Receiver;
    private bool showingInvite;
    private bool busy;
    private bool closed;
    private Button start, forget;

    public PhoneWindow(PhoneHost host)
    {
        this.host = host;
        UiText.Set(this, "Title", () => L.T("手机直传"));
        Width = 500;
        Height = 625;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Ground");
        SetResourceReference(ForegroundProperty, "Ink");
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        var panel = new StackPanel { Margin = new Thickness(22) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(UiText.Bind(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(0,0,0,14) },
            ("Text", () => L.T("首次扫码配对，地址变化后请重新配对。默认关窗停止接收。启用后台接收后，拾声在托盘运行时仍能收取录音并回传结果。"))));
        panel.Children.Add(addresses);
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(buttons);
        start = UiText.Bind(new Button { Style = (Style)FindResource("PrimaryBtn"), Margin = new Thickness(0,0,8,4) },
            ("Content", () => L.T("开启接收")));
        forget = UiText.Bind(new Button { Style = (Style)FindResource("Btn") }, ("Content", () => L.T("解除配对")));
        var replace = UiText.Bind(new Button { Style = (Style)FindResource("Btn"), Margin = new Thickness(0,0,8,4) },
            ("Content", () => L.T("重新配对")));
        replace.Click += async (_, _) => await Begin(true);
        buttons.Children.Add(start);
        buttons.Children.Add(replace);
        buttons.Children.Add(forget);
        UiText.Set(background, "Content", () => L.T("配对后允许后台接收"));
        background.IsChecked = host.Background;
        background.IsEnabled = host.Background || receiver?.Paired == true;
        background.Click += (_, _) =>
        {
            try
            {
                host.SetBackground(background.IsChecked == true);
                if (!host.Background && receiver == null) status.Text = "";
            }
            catch
            {
                background.IsChecked = host.Background;
                MessageBox.Show(this, L.T("无法保存设置，请检查磁盘空间和权限。"));
            }
        };
        panel.Children.Add(background);
        panel.Children.Add(status);
        panel.Children.Add(qr);
        start.IsEnabled = false;
        addresses.IsEnabled = false;
        if (receiver != null)
        {
            status.Text = L.T("已配对，等待手机发送录音。");
        }
        else if (host.Background) status.Text = L.T("等待原局域网恢复，可关闭后台接收后更换地址。");
        _ = LoadAddressesAsync();
        start.Click += async (_, _) => await Begin();
        forget.Click += (_, _) =>
        {
            if (!DisableBackground()) return;
            Stop();
            AIKey.Remove(PhoneHost.Device);
            status.Text = L.T("已解除配对");
        };
        tick.Tick += (_, _) =>
        {
            if (busy) return;
            background.IsEnabled = host.Background || receiver?.Paired == true;
            start.IsEnabled = !host.Background && addresses.SelectedItem != null;
            if (receiver == null)
            {
                addresses.IsEnabled = !host.Background;
                if (host.Background) status.Text = L.T("等待原局域网恢复，可关闭后台接收后更换地址。");
                return;
            }
            if (host.Address != null && !addresses.Items.Contains(host.Address)) addresses.Items.Add(host.Address);
            addresses.SelectedItem = host.Address;
            addresses.IsEnabled = false;
            if (showingInvite && !receiver.HasInvitation)
            {
                showingInvite = false;
                qr.Source = null;
                status.Text = L.T("二维码已失效，请重新开启接收。");
            }
            if (!showingInvite && receiver.Paired)
            {
                status.Text = L.T("已配对，等待手机发送录音。");
            }
        };
        Closed += (_, _) => { closed = true; tick.Stop(); if (!host.Background) Stop(); };
        tick.Start();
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
        if (closed) return;
        foreach (var addr in found)
            if (!addresses.Items.Contains(addr)) addresses.Items.Add(addr);
        if (host.Address != null && addresses.Items.Contains(host.Address)) addresses.SelectedItem = host.Address;
        else if (addresses.Items.Count > 0 && addresses.SelectedIndex < 0) addresses.SelectedIndex = 0;
        if (receiver != null)
        {
            addresses.IsEnabled = false;
            status.Text = L.T("已配对，等待手机发送录音。");
        }
        else if (host.Background)
        {
            start.IsEnabled = addresses.IsEnabled = false;
            status.Text = L.T("等待原局域网恢复，可关闭后台接收后更换地址。");
        }
        else if (addresses.Items.Count == 0)
        {
            status.Text = L.T("请连接局域网后重试。");
            start.IsEnabled = false;
            addresses.IsEnabled = false;
        }
        else if (!busy)
        {
            start.IsEnabled = true;
            addresses.IsEnabled = true;
        }
    }

    private bool DisableBackground()
    {
        try
        {
            if (host.Background) host.SetBackground(false);
            background.IsChecked = false;
            return true;
        }
        catch
        {
            MessageBox.Show(this, L.T("无法保存设置，请检查磁盘空间和权限。"));
            return false;
        }
    }

    private void Stop()
    {
        host.CloseReceiver();
        background.IsEnabled = false;
        showingInvite = false;
        qr.Source = null;
        addresses.IsEnabled = true;
    }

    private async Task Begin(bool replace = false)
    {
        if (busy || addresses.SelectedItem is not string address) return;
        if (!replace && host.Background) return;
        if (replace && AIKey.Read(PhoneHost.Device) != null)
        {
            if (MessageBox.Show(this, L.T("解除当前配对并生成新二维码？"), Title, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!DisableBackground()) return;
            Stop();
            AIKey.Remove(PhoneHost.Device);
        }
        busy = true;
        start.IsEnabled = forget.IsEnabled = addresses.IsEnabled = false;
        try
        {
            var old = receiver;
            Stop();
            addresses.IsEnabled = false;
            if (old != null) await old.Completion;
            var identity = AIKey.Read(PhoneHost.Identity);
            if (identity == null)
            {
                identity = await Task.Run(LanReceiver.CreateIdentity);
                if (!IsVisible || !AIKey.Save(PhoneHost.Identity, identity)) throw new IOException();
            }
            if (!IsVisible) return;
            LanReceiver? current = null;
            current = host.Open(address, identity,
                endpoint => Dispatcher.InvokeAsync(() => IsVisible && receiver == current &&
                    MessageBox.Show(this, L.F("允许来自 {0} 的手机发送录音？", endpoint), Title, MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes).Task);
            if (current.Paired) status.Text = L.T("已配对，等待手机发送录音。");
            else
            {
                showingInvite = true;
                qr.Source = PairingWindow.RenderMatrix(ConfigPairing.EncodeQrMatrix(current.Invite().Encode(), 4));
                status.Text = L.T("请在两分钟内扫码，并在电脑确认。");
            }
        }
        catch { Stop(); status.Text = L.T("无法接收，请检查网络和端口。"); }
        finally { busy = false; start.IsEnabled = forget.IsEnabled = true; }
    }

}
