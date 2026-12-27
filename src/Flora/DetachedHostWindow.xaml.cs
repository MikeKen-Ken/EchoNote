using System.Windows;
using System.Windows.Input;
using Flora.Localization;

namespace Flora.App;

/// Single reusable pop-out Window hosting secondary-monitor inspector views
/// (AI Ask & Timeline, DevBrief, Scratchpad, Speakers) with built-in Tier A capture protection.
public partial class DetachedHostWindow : Window
{
    private readonly AppModel model;
    private readonly bool isPrivacySensitive;
    private Action<UIElement>? onReattach;
    private bool reattaching;

    public DetachedHostWindow(AppModel model, string title, UIElement content, bool isPrivacySensitive = true, Action<UIElement>? onReattach = null)
    {
        this.model = model;
        this.isPrivacySensitive = isPrivacySensitive;
        this.onReattach = onReattach;
        InitializeComponent();
        Icon = Icons.Mark(64, false);
        Title = title;
        HeaderTitle.Text = title;
        HostContent.Content = content;

        model.FollowCaptureSetting(this, ApplyCapturable);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                ReattachAndClose();
            }
        };
        Closing += (_, _) => ReleaseContent();
    }

    public void ApplyCapturable()
    {
        var applied = model.ApplyCaptureSetting(this, inScope: isPrivacySensitive);
        if (!isPrivacySensitive)
        {
            PrivacyPill.Visibility = Visibility.Collapsed;
            return;
        }
        PrivacyPill.Visibility = Visibility.Visible;
        if (model.Settings.HideFromCaptures && applied)
        {
            PrivacyPill.Background = Theme.PrimarySoft;
            PrivacyPill.BorderBrush = Theme.PrimarySoftBorder;
            PrivacyPillText.Foreground = Theme.Primary;
            PrivacyPillText.Text = L.T("对方看不到");
        }
        else
        {
            PrivacyPill.Background = Theme.WarnBg;
            PrivacyPill.BorderBrush = Theme.WarnBorder;
            PrivacyPillText.Foreground = Theme.WarnText;
            PrivacyPillText.Text = L.T("共享中可见");
        }
    }

    private void Reattach_Click(object sender, RoutedEventArgs e) => ReattachAndClose();

    internal void ReattachAndClose()
    {
        if (reattaching) return;
        ReleaseContent();
        Close();
    }

    private void ReleaseContent()
    {
        if (reattaching) return;
        reattaching = true;
        var content = HostContent.Content as UIElement;
        HostContent.Content = null;
        var callback = onReattach;
        onReattach = null;
        if (content != null) callback?.Invoke(content);
    }
}
