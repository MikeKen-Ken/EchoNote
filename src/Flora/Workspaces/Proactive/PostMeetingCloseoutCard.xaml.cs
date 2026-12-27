using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Flora.Localization;

namespace Flora.App.Workspaces.Proactive;

public partial class PostMeetingCloseoutCard : UserControl
{
    public sealed class CheckItemVM : INotifyPropertyChanged
    {
        private bool isChecked;
        public required string Id { get; init; }
        public required string Label { get; init; }
        public bool CanToggle { get; init; } = true;
        public bool IsChecked
        {
            get => isChecked;
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<CheckItemVM> todoItems = [];
    private readonly ObservableCollection<CheckItemVM> termItems = [];
    private readonly ObservableCollection<CheckItemVM> memoryItems = [];
    private AppModel? model;
    private PostMeetingCloseoutBundle? currentBundle;

    public string? BoundSessionId => currentBundle?.SessionId;

    public PostMeetingCloseoutCard()
    {
        InitializeComponent();
        TodosList.ItemsSource = todoItems;
        TermsList.ItemsSource = termItems;
        MemoriesList.ItemsSource = memoryItems;
    }

    public void Bind(AppModel appModel, PostMeetingCloseoutBundle? bundle)
    {
        model = appModel;
        currentBundle = bundle;
        ResultText.Text = "";
        todoItems.Clear();
        termItems.Clear();
        memoryItems.Clear();

        if (bundle == null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var t in bundle.Todos)
        {
            var meta = string.Join(" · ", new[] { t.Owner, t.Due }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var label = string.IsNullOrEmpty(meta) ? t.Text : $"{t.Text} ({meta})";
            if (t.AlreadyConfirmed) label = L.F("{0} [已确认]", label);
            todoItems.Add(new CheckItemVM { Id = t.Id, Label = label, CanToggle = !t.AlreadyConfirmed, IsChecked = !t.AlreadyConfirmed });
        }
        TodosSection.Visibility = todoItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var term in bundle.Terms)
        {
            var heard = term.Heard.Count > 0 ? $" ← {string.Join(", ", term.Heard)}" : "";
            termItems.Add(new CheckItemVM { Id = term.Id, Label = $"{term.Name}{heard}", IsChecked = true });
        }
        TermsSection.Visibility = termItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var mem in bundle.Memories)
            memoryItems.Add(new CheckItemVM { Id = mem.Id, Label = $"[{mem.Kind}] {mem.Text}", IsChecked = true });
        MemoriesSection.Visibility = memoryItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FillTargetGroups(bundle.GroupId);

        McpSection.Visibility = bundle.CanAuthorizeMcp ? Visibility.Visible : Visibility.Collapsed;
        AuthorizeMcpCheck.IsEnabled = bundle.CanAuthorizeMcp && !bundle.AlreadyAuthorizedMcp;
        AuthorizeMcpCheck.IsChecked = bundle.CanAuthorizeMcp && !bundle.AlreadyAuthorizedMcp;
        AuthorizeMcpLabel.Text = bundle.AlreadyAuthorizedMcp
            ? L.T("此会议已在 meeting-access.json 授权列表中")
            : L.T("将此会议加入 meeting-access.json（允许 IDE MCP 只读查询）");
        IdePromptPreview.Text = bundle.IdeMcpPrompt;
        Visibility = Visibility.Visible;
    }

    private void FillTargetGroups(string? defaultGroupId)
    {
        TargetGroupBox.Items.Clear();
        if (model == null) return;
        TargetGroupBox.Items.Add(new ComboBoxItem { Content = L.T("未选分组"), Tag = "" });
        ComboBoxItem? match = TargetGroupBox.Items[0] as ComboBoxItem;
        foreach (var g in model.Store.Groups)
        {
            var item = new ComboBoxItem { Content = g.Name, Tag = g.Id };
            TargetGroupBox.Items.Add(item);
            if (string.Equals(g.Id, defaultGroupId, StringComparison.Ordinal)) match = item;
        }
        TargetGroupBox.SelectedItem = match;
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || currentBundle == null) return;
        var todoIds = todoItems.Where(i => i.IsChecked && i.CanToggle).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var termIds = termItems.Where(i => i.IsChecked).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var memIds = memoryItems.Where(i => i.IsChecked).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var targetGroup = (TargetGroupBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var authMcp = AuthorizeMcpCheck.IsEnabled && AuthorizeMcpCheck.IsChecked == true;

        var res = model.ConfirmPostMeetingBundle(
            currentBundle,
            new PostMeetingConfirmSelection(todoIds, termIds, memIds, authMcp, string.IsNullOrWhiteSpace(targetGroup) ? null : targetGroup));

        if (authMcp && !string.IsNullOrWhiteSpace(currentBundle.IdeMcpPrompt))
            TryCopy(currentBundle.IdeMcpPrompt);

        var summary = L.F("已确认收口：待办 +{0}、词库 +{1}、记忆 +{2}{3}",
            res.AddedTodos, res.AddedTerms, res.AddedMemories, res.AuthorizedMcp ? L.T("、已授权 MCP 并复制指令") : "");
        model.Say(summary);
        Visibility = Visibility.Collapsed;
    }

    private void CopyPromptBtn_Click(object sender, RoutedEventArgs e)
    {
        if (currentBundle == null || string.IsNullOrWhiteSpace(currentBundle.IdeMcpPrompt)) return;
        if (TryCopy(currentBundle.IdeMcpPrompt))
        {
            ResultText.Text = L.T("已复制 IDE MCP 指令");
            model?.Say(L.T("已复制 IDE MCP 指令"));
        }
    }

    private void DismissBtn_Click(object sender, RoutedEventArgs e)
    {
        if (currentBundle != null) model?.DismissPostMeetingBundle(currentBundle.SessionId);
        Visibility = Visibility.Collapsed;
    }

    private static bool TryCopy(string text)
    {
        try { Clipboard.SetDataObject(text, true); return true; }
        catch { return false; }
    }
}
