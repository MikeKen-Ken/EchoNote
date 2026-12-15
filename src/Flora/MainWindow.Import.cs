using System.Windows;

namespace Flora.App;

public partial class MainWindow
{
    private void Memory_Click(object sender, RoutedEventArgs e) =>
        new ProjectMemoryWindow(model, ActiveId is { } id ? GroupFor(id) : null) { Owner = this }.ShowDialog();

    private void Brief_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || model.Store.Get(selected) is not { EndedAt: not null, Lines.Count: > 0 })
        {
            MessageBox.Show(this, Flora.Localization.L.T("请选择一场已结束且有逐字稿的会议。"));
            return;
        }
        new DeveloperBriefWindow(model, selected) { Owner = this }.ShowDialog();
    }

    private void Inbox_Click(object sender, RoutedEventArgs e) => InboxWindow.ShowFor(this, model);

    private void WeChat_Click(object sender, RoutedEventArgs e) =>
        WeChatWindow.OpenFor(this, SearchBox.Text);

    internal bool OpenSearchMeeting(string id, string term)
    {
        if (model.Store.Snapshot(id) is not { } session) return false;
        ShowLibrary();
        ResetConversationFilters();
        SearchBox.Focus();
        if (!InLibraryScope(session)) AllScope.IsChecked = true;
        // Dates and personal notes are searchable here even if the original library filter omits them.
        SearchBox.Text = SessionSearch.Matches(session, term)
            || DisplayTitle(session).Contains(term, StringComparison.OrdinalIgnoreCase) ? term : "";
        searchTimer.Stop();
        RefreshList(id);
        if (selected != id) return false;
        foreach (var group in treeGroups)
            if (group.Children.Any(row => row.Id == id)) group.IsExpanded = true;
        return true;
    }

    private void ImportMedia_Click(object sender, RoutedEventArgs e)
    {
        var window = new MediaImportWindow(model) { Owner = this };
        if (window.ShowDialog() != true || window.ImportedId is not { } id) return;
        OpenSearchMeeting(id, "");
    }
}
