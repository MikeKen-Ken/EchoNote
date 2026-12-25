using System.Windows;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private ProjectMemoryWindow? memoryWindow;
    private DeveloperBriefWindow? briefWindow;
    private string? briefSessionId;
    private MediaImportWindow? importWindow;

    private static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal void OpenProjectMemory(string? groupId, Evidence? seed = null)
    {
        if (libraryClosed) return;
        if (memoryWindow is { IsLoaded: true })
        {
            if (seed == null)
            {
                BringToFront(memoryWindow);
                return;
            }
            if (memoryWindow.WindowState == WindowState.Minimized) memoryWindow.WindowState = WindowState.Normal;
            memoryWindow.Close();
            if (memoryWindow != null)
            {
                BringToFront(memoryWindow);
                return;
            }
        }
        var window = new ProjectMemoryWindow(model, groupId, seed) { Owner = this };
        memoryWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(memoryWindow, window)) memoryWindow = null;
        };
        window.Show();
    }

    private void Memory_Click(object sender, RoutedEventArgs e) =>
        OpenProjectMemory(ActiveId is { } id ? GroupFor(id) : null);

    private void Brief_Click(object sender, RoutedEventArgs e)
    {
        if (libraryClosed) return;
        if (selected == null || model.Store.Get(selected) is not { EndedAt: not null, Lines.Count: > 0 })
        {
            Dialog.Info(this, L.T("开发需求与任务清单"), L.T("请选择一场已结束且有逐字稿的会议。"));
            return;
        }
        if (briefWindow is { IsLoaded: true })
        {
            if (string.Equals(briefSessionId, selected, StringComparison.Ordinal))
            {
                BringToFront(briefWindow);
                return;
            }
            if (briefWindow.WindowState == WindowState.Minimized) briefWindow.WindowState = WindowState.Normal;
            briefWindow.Close();
            if (briefWindow != null)
            {
                BringToFront(briefWindow);
                return;
            }
        }
        var sessionId = selected;
        var window = new DeveloperBriefWindow(model, sessionId) { Owner = this };
        briefWindow = window;
        briefSessionId = sessionId;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(briefWindow, window))
            {
                briefWindow = null;
                briefSessionId = null;
            }
        };
        window.Show();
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

    internal void OpenMediaImport(string? initialFile = null)
    {
        if (libraryClosed) return;
        if (importWindow is { IsLoaded: true })
        {
            BringToFront(importWindow);
            if (!string.IsNullOrWhiteSpace(initialFile) && !importWindow.TryStartFile(initialFile))
                Dialog.Info(importWindow, importWindow.Title, L.T("正在导入其他文件，请等待完成或取消后再拖入。"));
            return;
        }
        var window = new MediaImportWindow(model, initialFile: initialFile) { Owner = this };
        importWindow = window;
        window.Imported += id =>
        {
            if (!libraryClosed) OpenSearchMeeting(id, "");
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(importWindow, window)) importWindow = null;
        };
        window.Show();
    }

    private void ImportMedia_Click(object sender, RoutedEventArgs e) => OpenMediaImport();
}
