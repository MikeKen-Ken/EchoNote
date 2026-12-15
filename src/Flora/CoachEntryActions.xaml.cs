using Flora.Localization;
using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

public partial class CoachEntryActions : UserControl
{
    private CoachHistoryView? owner;
    private CoachEntry? item;
    private bool saved;

    public CoachEntryActions() => InitializeComponent();

    internal void Bind(CoachHistoryView view, CoachEntry? entry)
    {
        owner = view;
        if (entry?.Id != item?.Id) Tell(null);
        item = entry;
        Visibility = item == null ? Visibility.Collapsed : Visibility.Visible;
        if (item == null) return;
        saved = view.IsFavorite(item.Id);
        UiText.Set(Favorite, "Content", () => saved ? L.T("★ 已收藏") : L.T("☆ 收藏重点"));
        UiText.Set(Favorite, "ToolTip", () => saved ? L.T("取消收藏") : L.T("收藏到本机的「重点与跟进」"));
        Replay.Visibility = view.CanReplay ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Tell(string? message)
    {
        Notice.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(Notice, "Text", () => message == null ? "" : L.T(message));
    }

    private void Locate_Click(object sender, RoutedEventArgs e) => Open(false);
    private void Replay_Click(object sender, RoutedEventArgs e) => Open(true);
    private void Open(bool replay)
    {
        if (item != null && owner != null) Tell(owner.Navigate(item, replay));
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (item == null || owner == null) return;
        Tell(owner.SetFavorite(item.Id, !saved) ? null : "收藏未保存，请检查本机写入权限后重试。");
    }
}
