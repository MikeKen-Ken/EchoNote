using System.Windows;
using System.Windows.Controls;
using Flora.App.ViewModels;

namespace Flora.App.Workspaces;

/// Workspace 2: Unified TodoCenter + FollowupView + Confirmed Action Editor (Research Tab 1).
public partial class ActionsTodosWorkspace : UserControl
{
    public ActionsTodosViewModel ViewModel { get; } = new();
    private MainWindow? host;
    private AppModel? model;
    private WeChatPreference? source;
    private Action? onPrivacyChanged;

    public ActionsTodosWorkspace()
    {
        InitializeComponent();
        TodosView.TodoToggled += () =>
        {
            FollowupViewHost.SourceChanged();
            host?.NotifyTodosChanged();
        };
    }

    internal FollowupView Followup => FollowupViewHost;

    internal void Bind(MainWindow mainWindow, AppModel appModel, WeChatPreference pref, Action privacyChanged)
    {
        host = mainWindow;
        model = appModel;
        source = pref;
        onPrivacyChanged = privacyChanged;
        TodosView.Bind(appModel, id => mainWindow.OpenSearchMeeting(id, ""), () => SelectTab(ActionsTodosSubTab.Confirmed),
            (msg, path) => mainWindow.ShowExportToast(msg, path));
        ConfirmedView.Bind(appModel, () => mainWindow.ChatMessages, () => mainWindow.ChatSourceAvailable,
            entry => ((App)Application.Current).OpenEvidence(entry),
            (entry, gid) => mainWindow.OpenProjectMemory(gid, entry),
            () => { TodosView.Refresh(); FollowupViewHost.SourceChanged(); });
    }

    internal void SelectTab(ActionsTodosSubTab tab, string? activeId = null, string? groupId = null, string? promiseQuote = null)
    {
        ViewModel.ActiveTab = tab;
        TodosTabBtn.IsChecked = tab == ActionsTodosSubTab.Todos;
        FollowupTabBtn.IsChecked = tab == ActionsTodosSubTab.Followup;
        ConfirmedTabBtn.IsChecked = tab == ActionsTodosSubTab.Confirmed;
        SyncActiveTab(activeId, groupId, promiseQuote);
    }

    internal void OpenConfirmedActionsFor(Evidence seed)
    {
        SelectTab(ActionsTodosSubTab.Confirmed);
        ConfirmedView.StartFromEvidence(seed);
    }

    internal void Leave()
    {
        FollowupViewHost.Leave();
        ViewModel.FollowupPrivacyActive = false;
    }

    private void SubTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ViewModel.ActiveTab = FollowupTabBtn.IsChecked == true ? ActionsTodosSubTab.Followup
            : ConfirmedTabBtn.IsChecked == true ? ActionsTodosSubTab.Confirmed
            : ActionsTodosSubTab.Todos;
        SyncActiveTab();
    }

    private void SyncActiveTab(string? activeId = null, string? groupId = null, string? promiseQuote = null)
    {
        var tab = ViewModel.ActiveTab;
        TodosView.Visibility = tab == ActionsTodosSubTab.Todos ? Visibility.Visible : Visibility.Collapsed;
        ConfirmedView.Visibility = tab == ActionsTodosSubTab.Confirmed ? Visibility.Visible : Visibility.Collapsed;
        if (tab == ActionsTodosSubTab.Followup && host != null && model != null && source != null)
        {
            if (promiseQuote != null) FollowupViewHost.PreparePromises(promiseQuote);
            FollowupViewHost.Show(host, model, source, activeId ?? host.CurrentActiveId, groupId);
            ViewModel.FollowupPrivacyActive = true;
        }
        else
        {
            FollowupViewHost.Leave();
            ViewModel.FollowupPrivacyActive = false;
        }
        if (tab == ActionsTodosSubTab.Todos) TodosView.Refresh();
        if (tab == ActionsTodosSubTab.Confirmed) ConfirmedView.Refresh();
        onPrivacyChanged?.Invoke();
    }
}
