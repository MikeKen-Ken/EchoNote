using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Flora.App.ViewModels;
using Flora.Localization;

namespace Flora.App.Workspaces.Proactive;

public partial class PreMeetingCandidateCard : UserControl
{
    public sealed class CandidateItemVM : INotifyPropertyChanged
    {
        private bool isChecked;
        public required PreMeetingCandidate Candidate { get; init; }
        public string Id => Candidate.Id;
        public string KindLabel => Candidate.Kind switch
        {
            RecallCandidateKind.Memory => L.T("记忆"),
            RecallCandidateKind.Todo => L.T("待办"),
            _ => L.T("历史"),
        };
        public string Title => Candidate.Title;
        public string Snippet => Candidate.Snippet;
        public string SourceLabel => Candidate.SourceLabel;
        public Visibility SourceVisibility => string.IsNullOrWhiteSpace(Candidate.SourceLabel) ? Visibility.Collapsed : Visibility.Visible;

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

    private readonly ObservableCollection<CandidateItemVM> items = [];
    private AppModel? model;
    private string? activeGroupId;
    private Action<ProjectNote[]>? onConfirmed;

    public bool HasCandidates => items.Count > 0;
    public ProjectNote[] ConfirmedNotes { get; private set; } = [];

    public PreMeetingCandidateCard()
    {
        InitializeComponent();
        CandidateList.ItemsSource = items;
        UpdateUiState();
    }

    public void Bind(AppModel appModel, Action<ProjectNote[]>? confirmedCallback = null)
    {
        model = appModel;
        onConfirmed = confirmedCallback;
    }

    public void SetGroup(string? groupId)
    {
        var normalized = string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();
        if (string.Equals(activeGroupId, normalized, StringComparison.Ordinal) && model != null)
            return;
        activeGroupId = normalized;
        ConfirmedNotes = [];
        if (model == null || normalized == null)
        {
            items.Clear();
            model?.ClearPreMeetingRecall();
            UpdateUiState();
            return;
        }
        _ = WorkspaceViewModelBase.SafeRunAsync(() => ReloadAsync(SeedQueryBox.Text));
    }

    public void ResetConfirmation()
    {
        ConfirmedNotes = [];
        foreach (var item in items) item.IsChecked = false;
        UpdateUiState();
    }

    private void QueryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || string.IsNullOrWhiteSpace(activeGroupId)) return;
        _ = WorkspaceViewModelBase.SafeRunAsync(() => ReloadAsync(SeedQueryBox.Text));
    }

    private void SeedQueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        QueryBtn_Click(sender, e);
    }

    private async Task ReloadAsync(string? seedQuery)
    {
        if (model == null || string.IsNullOrWhiteSpace(activeGroupId)) return;
        var found = await model.LoadPreMeetingCandidatesAsync(activeGroupId, seedQuery);
        ConfirmedNotes = [];
        items.Clear();
        foreach (var c in found)
        {
            var vm = new CandidateItemVM { Candidate = c, IsChecked = false };
            vm.PropertyChanged += (_, _) => UpdateUiState();
            items.Add(vm);
        }
        UpdateUiState();
    }

    private void ConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || string.IsNullOrWhiteSpace(activeGroupId)) return;
        var checkedIds = items.Where(i => i.IsChecked).Select(i => i.Id).ToArray();
        ConfirmedNotes = model.ConfirmPreMeetingCandidates(activeGroupId, checkedIds);
        UpdateUiState();
        onConfirmed?.Invoke(ConfirmedNotes);
    }

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in items) i.IsChecked = false;
        ConfirmedNotes = model != null && !string.IsNullOrWhiteSpace(activeGroupId)
            ? model.ConfirmPreMeetingCandidates(activeGroupId, [])
            : [];
        UpdateUiState();
        onConfirmed?.Invoke(ConfirmedNotes);
    }

    private void UpdateUiState()
    {
        var anyItems = items.Count > 0;
        var checkedCount = items.Count(i => i.IsChecked);
        EmptyHint.Visibility = !anyItems ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Text = string.IsNullOrWhiteSpace(activeGroupId)
            ? L.T("请先选择一个项目分组，仅在该分组本地记录内召回。")
            : L.T("当前分组暂无匹配的本地记忆、待办或历史纪要。");
        ConfirmBtn.IsEnabled = anyItems && checkedCount > 0;
        ClearBtn.IsEnabled = anyItems && (checkedCount > 0 || ConfirmedNotes.Length > 0);
        StatusText.Foreground = ConfirmedNotes.Length > 0 ? Theme.OnAirText : Theme.NightMuted;
        StatusText.Text = ConfirmedNotes.Length > 0
            ? L.F("已确认 {0} 条背景（仅确认条目可进入 AI 参谋）", ConfirmedNotes.Length)
            : L.T("未确认前不会进入 AI 参谋或云端提示词");
    }
}
