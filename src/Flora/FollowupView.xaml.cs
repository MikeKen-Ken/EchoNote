using Flora.Localization;
using System.Windows;
using System.Windows.Controls;

namespace Flora.App;

public partial class FollowupView : UserControl
{
    private sealed record Scope(string? Id, string Label);
    private sealed record Row(string Key, string Title, string Source, SavedHighlight? Star = null,
        CommitmentCandidate? Promise = null, ReviewChange? Change = null)
    {
        public ConversationLine? Latest => Promise?.Line ?? Change?.After;
        public bool Matches(string q) => q.Length == 0 || Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            Source.Contains(q, StringComparison.OrdinalIgnoreCase) || Latest?.Matches(q) == true ||
            Change?.Before.Matches(q) == true || Promise?.Owner.Contains(q, StringComparison.OrdinalIgnoreCase) == true ||
            Promise?.Due.Contains(q, StringComparison.OrdinalIgnoreCase) == true ||
            Star is { Entry: var e } && new[] { e.Quote, e.Reply, e.Question, e.Need, e.Risk, e.Scope, e.Acceptance, e.Missing, e.Difference }
                .Any(s => s?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
    }

    private sealed record Draft(CommitmentCandidate Original, string Title, string Owner, string Due, int State);
    // In this window only. Never write a draft or a copy of the chat to the profile.
    private readonly Dictionary<string, Draft> drafts = new();
    private bool discarded, staleDraft;

    private MainWindow host = null!;
    private AppModel model = null!;
    private WeChatPreference source = null!;
    private readonly ResearchBook book = new(Paths.Roaming);
    private string? active;
    private Row[] rows = [];
    private HashSet<string> meetingIds = [];
    private MeetingReview? cached;
    private int revision;
    private CancellationTokenSource? loading;
    private CancellationTokenSource? saving;
    private bool pendingSourceReload;
    private string? pendingSourceSelection;
    private bool pendingPromiseMode;
    private string? pendingPromiseQuote;
    private bool setup, filling, editing, busy;
    private SavedHighlight? undo;
    private long lastRemoval;
    internal Task Ready { get; private set; } = Task.CompletedTask;
    private int Mode => ModePick.SelectedIndex;
    private string? Group => (ScopePick.SelectedItem as Scope)?.Id;

    public FollowupView() => InitializeComponent();

    internal void PreparePromises(string? quote = null)
    {
        pendingPromiseMode = true;
        pendingPromiseQuote = string.IsNullOrWhiteSpace(quote) ? null : quote.Trim();
    }

    internal void FocusPromises(string? quote = null)
    {
        if (host == null || Visibility != Visibility.Visible || editing || busy) return;
        pendingPromiseMode = false;
        pendingPromiseQuote = string.IsNullOrWhiteSpace(quote) ? null : quote.Trim();
        setup = true;
        Query.Clear();
        ModePick.SelectedIndex = 1;
        setup = false;
        Reload();
    }

    internal void Show(MainWindow window, AppModel app, WeChatPreference preference, string? id, string? group)
    {
        host = window;
        model = app;
        source = preference;
        active = id;
        setup = true;
        Query.Clear();
        BindScopes(group);
        if (pendingPromiseMode)
        {
            pendingPromiseMode = false;
            ModePick.SelectedIndex = 1;
        }
        Visibility = Visibility.Visible;
        setup = false;
        Reload();
    }

    private void BindScopes(string? group)
    {
        var options = model.Store.Groups.Select(g => new Scope(g.Id, g.Name)).ToList();
        options.Insert(0, new Scope(null, L.T("当前对话")));
        ScopePick.ItemsSource = options;
        ScopePick.SelectedItem = options.FirstOrDefault(g => g.Id == group) ?? options.FirstOrDefault();
    }

    internal void LanguageChanged()
    {
        if (Visibility != Visibility.Visible) return;
        var selection = (Results.SelectedItem as Row)?.Key;
        KeepDraft();
        setup = true;
        BindScopes(Group);
        setup = false;
        InvalidateReview();
        Reload(selection);
    }

    internal void Leave()
    {
        if (Visibility != Visibility.Visible) return;
        KeepDraft();
        Visibility = Visibility.Collapsed;
        loading?.Cancel();
        loading = null;
        saving?.Cancel();
        saving = null;
        pendingSourceReload = false;
        pendingSourceSelection = null;
        pendingPromiseMode = false;
        pendingPromiseQuote = null;
        setup = true;
        ScopePick.ItemsSource = null;
        Query.Clear();
        active = null;
        cached = null;
        Reset();
        setup = false;
    }

    private void Reset()
    {
        rows = [];
        meetingIds.Clear();
        Results.ItemsSource = null;
        ClearDetails();
        undo = null;
        Undo.Visibility = Visibility.Collapsed;
        Tell(null);
    }

    private void KeepDraft()
    {
        if (editing && !staleDraft && Results.SelectedItem is Row { Promise: { } promise } row)
            drafts[row.Key] = new(promise, Subject.Text, Person.Text, Deadline.Text, Progress.SelectedIndex);
    }

    private void ForgetRemovedDrafts(bool checkChat)
    {
        foreach (var (key, draft) in drafts.ToArray())
        {
            var line = draft.Original.Line;
            if (line.Chat ? !checkChat || host.ChatMessages.Any(m => m.ConversationId == line.Entry.ConversationId &&
                m.Text == line.Text && m.Sender == line.Speaker && Evidence.From(m) == line.Entry)
                : line.Entry.Meeting is { } meeting && model.Store.Get(meeting) != null) continue;
            drafts.Remove(key);
            discarded = true;
        }
    }

    private void RestoreDraft(string? selection)
    {
        var row = rows.FirstOrDefault(r => r.Key == selection && drafts.ContainsKey(r.Key)) ??
            rows.FirstOrDefault(r => drafts.ContainsKey(r.Key));
        if (row?.Promise is not { } p || !drafts.TryGetValue(row.Key, out var draft)) return;
        var old = draft.Original.Line;
        if (p.Ambiguous || p.Line.Entry.Key != old.Entry.Key || p.Line.LineId != old.LineId ||
            p.Line.Text != old.Text || p.Line.Chat && p.Line.Speaker != old.Speaker)
        {
            drafts.Remove(row.Key);
            discarded = true;
            return;
        }
        if (!ReferenceEquals(Results.SelectedItem, row))
        {
            if (!row.Matches(Query.Text.Trim())) Query.Clear();
            ApplyFilter(row.Key);
        }
        // A competing save is different from an unlinked source. Keep the original draft
        // available to copy until the user chooses to discard it, including after navigation.
        staleDraft = !LinkedAction.SameVersion(p.Action, draft.Original.Action);
        filling = true;
        Subject.Text = draft.Title;
        // An untouched suggestion must follow a speaker correction or a switch to number-only mode.
        Person.Text = !staleDraft && draft.Owner == draft.Original.Owner ? p.Owner : draft.Owner;
        Deadline.Text = draft.Due;
        Progress.SelectedIndex = draft.State;
        filling = false;
        LockDraft(true);
        Tell(staleDraft ? "待办已在其他窗口更改。可复制草稿，点「放弃修改」查看最新内容。" : "已恢复本窗口中未保存的修改。");
    }

    internal void SourceChanged()
    {
        InvalidateReview();
        KeepDraft();
        ForgetRemovedDrafts(checkChat: true);
        if (Visibility != Visibility.Visible || Mode is 0 or 3) return;
        // Clear the previous list immediately, even if another row is being edited.
        var key = (Results.SelectedItem as Row)?.Key;
        if (saving != null)
        {
            pendingSourceReload = true;
            pendingSourceSelection = key;
            return;
        }
        LockDraft(false);
        Reload(key);
    }

    private bool ScopeInvalid() => Mode is 1 or 2 && Group is { } group &&
        (!model.Store.Groups.Any(g => g.Id == group) || meetingIds.Any(id => model.Store.GroupOf(id) != group)) ||
        meetingIds.Count != 0 && !meetingIds.IsSubsetOf(model.Store.All.Select(m => m.Id));

    internal void StoreChanged()
    {
        if (Visibility != Visibility.Visible && drafts.Count == 0) return;
        InvalidateReview();
        if (drafts.Count > 0) ForgetRemovedDrafts(checkChat: false);
        if (Visibility != Visibility.Visible) return;
        if (ScopeInvalid())
        {
            KeepDraft();
            ForgetRemovedDrafts(checkChat: false);
            LockDraft(false);
            Reload();
            return;
        }
        // Transcription can send many updates per minute. Leave a valid editor uninterrupted.
        if (Mode is 1 or 2 && !busy && !editing) Tell("对话已更新，可刷新查看。");
    }

    private void InvalidateReview()
    {
        cached = null;
        revision++;
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (setup || host == null || Visibility != Visibility.Visible) return;
        Query.Clear();
        Reload();
    }
    private void Scope_Changed(object sender, SelectionChangedEventArgs e)
    {
        InvalidateReview();
        if (!setup && host != null && Visibility == Visibility.Visible && Mode is 1 or 2) Reload();
    }
    private void Query_Changed(object sender, TextChangedEventArgs e)
    {
        if (!setup && host != null && loading == null && !editing) ApplyFilter();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        InvalidateReview();
        Reload();
    }
    private void Back_Click(object sender, RoutedEventArgs e) => host.LeaveFollowup();
    private void Reload(string? selection = null) => Ready = ReloadAsync(selection);

    private async Task ReloadAsync(string? selection)
    {
        loading?.Cancel();
        using var run = loading = new CancellationTokenSource();
        var ct = run.Token;
        var mode = Mode;
        var id = active;
        var group = Group;
        var display = model.Settings.SpeakerDisplay;
        var messages = host.ChatMessages;
        var generation = revision;
        var analyzed = cached;
        ScopePick.Visibility = mode is 0 or 3 ? Visibility.Collapsed : Visibility.Visible;
        Reset();
        Help.Text = mode switch
        {
            0 => L.T("搜索本机所有会议的收藏，包含已归档会议。"),
            3 => L.T("搜索本机所有会议的重点，包括未收藏的内容。"),
            1 => L.T("本机筛选可能的承诺。搜索原话、负责人或期限，确认后才会保存。"),
            _ => L.T("按同一主题对照时间、数量和范围。仅供核对，不自动修改原约定。")
        };
        Empty.Visibility = Visibility.Visible;
        Empty.Text = L.T("正在搜索…");
        try
        {
            var result = await Task.Run(() =>
            {
                if (mode is 0 or 3)
                {
                    var stars = MeetingReview.Highlights(model.Store, mode == 3, ct, out var partial);
                    return (Rows: stars.Select(s => new Row(s.Meeting + "/" + s.Entry.Id, s.Entry.Focus,
                        $"{s.Started.ToLocalTime():yyyy-MM-dd} · {s.Title} · {TranscriptExport.Clock(s.Entry.At)}", Star: s)).ToArray(), Partial: partial);
                }
                var review = analyzed ??= MeetingReview.Load(model.Store, id, group, messages, new ConversationShelf(Paths.Roaming).Read(),
                    book.Read(), display, ct);
                return (Rows: mode == 1
                    ? review.Promises.Select(p => new Row(p.Line.Entry.Key + "/" + p.Line.LineId, p.Action?.Title ?? p.Line.Text, Describe(p.Line),
                        Promise: p)).ToArray()
                    : review.Changes.Select(c => new Row(c.After.Entry.Key, c.After.Text, Describe(c.After), Change: c)).ToArray(),
                    Partial: false);
            }, ct);
            if (loading != run || ct.IsCancellationRequested) return;
            if (mode is 1 or 2 && revision == generation) cached = analyzed;
            rows = result.Rows;
            foreach (var row in rows)
            {
                if ((row.Star?.Meeting ?? row.Latest?.Entry.Meeting) is { } m) meetingIds.Add(m);
                if (row.Change?.Before.Entry.Meeting is { } earlier) meetingIds.Add(earlier);
            }
            if (generation != revision && ScopeInvalid()) { Reload(); return; }
            if (mode == 1)
                rows = rows.Select(row => row with { Title = StateLabel(row.Promise!.Action) + " · " + row.Title }).ToArray();
            if (result.Partial) Tell("部分重点记录未能读取。");
            else if (mode is 1 or 2 && host.ChatIncomplete) Tell("部分微信文件未读取，请在「微信来源」中检查。");
            ApplyFilter(selection);
            if (mode == 1)
            {
                RestoreDraft(selection);
                if (discarded && !staleDraft) Tell("来源已变化，已清除未保存的草稿。");
                discarded = false;
                if (!editing && !string.IsNullOrEmpty(pendingPromiseQuote))
                {
                    var targetQuote = pendingPromiseQuote;
                    pendingPromiseQuote = null;
                    var matched = Results.Items.OfType<Row>().FirstOrDefault(r =>
                            !string.IsNullOrEmpty(r.Latest?.Text) && string.Equals(r.Latest.Text, targetQuote, StringComparison.Ordinal))
                        ?? Results.Items.OfType<Row>().FirstOrDefault(r =>
                            !string.IsNullOrEmpty(r.Latest?.Text) && (
                                r.Latest.Text.Contains(targetQuote, StringComparison.OrdinalIgnoreCase) ||
                                targetQuote.Contains(r.Latest.Text, StringComparison.OrdinalIgnoreCase)));
                    if (matched != null)
                    {
                        Results.SelectedItem = matched;
                        Results.ScrollIntoView(matched);
                    }
                    else if (Status.Visibility != Visibility.Visible)
                    {
                        Tell("已切换到「承诺跟进」，请核对原话并手动确认保存。");
                    }
                }
            }
            else
            {
                pendingPromiseQuote = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (loading == run)
            {
                Log.Debug($"review: read failed ({ex.GetType().Name})");
                Empty.Text = L.T("无法读取本机记录，请刷新。");
            }
        }
        finally { if (loading == run) loading = null; }
    }

    private static string StateLabel(LinkedAction? action) => L.T(action?.State switch
    {
        ActionState.Open => "待处理", ActionState.Changed => "已变更", ActionState.Done => "已完成", _ => "待确认"
    });

    private static string Describe(ConversationLine line) => line.Chat ? line.Source :
        string.Join(" · ", new[] { line.When?.ToString("yyyy-MM-dd HH:mm"), line.Source, line.Speaker }
            .Where(x => !string.IsNullOrEmpty(x)));

    private void ApplyFilter(string? key = null)
    {
        var q = Query.Text.Trim();
        var list = rows.Where(r => r.Matches(q)).ToArray();
        Results.ItemsSource = list;
        var selected = list.FirstOrDefault(r => r.Key == key) ?? list.FirstOrDefault();
        Results.SelectedItem = selected;
        if (selected != null)
        {
            Results.ScrollIntoView(selected);
            if (selected.Star is { } star) FullText.Text = Preview(star.Entry, q);
        }
        else ClearDetails();
        Empty.Visibility = list.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = q.Length > 0 ? L.T("没有匹配的记录") : Mode switch
        {
            0 => L.T("在实时重点或重点记录里点击「收藏重点」，就能在这里回看。"),
            3 => L.T("还没有重点记录。"),
            1 => L.T("当前范围没有识别到明确的交付承诺。"),
            _ => L.T("没有找到可对照的前后原话。请将相关会议和微信对话移到同一项目分组。")
        };
    }

    // Surface the matching field directly, even if the words only occur in the AI's
    // suggested reply or a missing acceptance criterion, not in the meeting quote.
    private static string Preview(CoachEntry e, string query)
    {
        var headline = e.Focus + "\n\n" + e.Quote;
        if (query.Length == 0 || headline.Contains(query, StringComparison.OrdinalIgnoreCase)) return headline;
        (string Key, string? Text)[] details =
        [
            (e.FromMe ? "下一步建议" : "建议这样说", e.Reply), ("可能的诉求 · AI 推测", e.Need), ("需要留意", e.Risk), ("可以追问", e.Question),
            ("需求拆解", e.Scope), ("提到的验收条件", e.Acceptance), ("还需问清", e.Missing), ("可能有变更 · 待确认", e.Difference)
        ];
        var match = details.FirstOrDefault(d => d.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        return match.Text == null ? headline : $"{e.Focus}\n\n{L.T(match.Key)}\n{match.Text}\n\n{e.Quote}";
    }

    private void ClearDetails()
    {
        staleDraft = false;
        filling = true;
        FullText.Text = PriorText.Text = SourceLabel.Text = PriorSource.Text = Category.Text = "";
        foreach (var box in new[] { Subject, Person, Deadline })
        {
            box.Clear();
            // Undo must never restore a different conversation's text after unlinking.
            box.IsUndoEnabled = false;
            box.IsUndoEnabled = true;
        }
        ContentArea.Visibility = Visibility.Collapsed;
        SaveChangeMemory.Visibility = Visibility.Collapsed;
        filling = busy = false;
        LockDraft(false);
    }

    private void Result_Changed(object sender, SelectionChangedEventArgs e)
    {
        ClearDetails();
        if (Results.SelectedItem is not Row row) return;
        filling = true;
        Category.Text = row.Promise is { } promise ? StateLabel(promise.Action) :
            row.Change != null ? L.T("后续原话 · 可能有变更") :
            row.Star?.Favorite == true ? L.T("已收藏的重点") : L.T("重点记录");
        SourceLabel.Text = row.Source;
        FullText.Text = row.Star is { } h ? Preview(h.Entry, Query.Text.Trim()) : row.Latest!.Text;
        Unsave.Visibility = row.Star == null ? Visibility.Collapsed : Visibility.Visible;
        Unsave.Content = row.Star?.Favorite == true ? L.T("取消收藏") : L.T("收藏重点");
        OpenSource.Content = row.Star != null ? L.T("查看完整重点") : L.T("查看原话");
        SaveChangeMemory.Visibility = row.Change == null ? Visibility.Collapsed : Visibility.Visible;
        PriorBlock.Visibility = row.Change == null ? Visibility.Collapsed : Visibility.Visible;
        if (row.Change is { } change)
        {
            PriorText.Text = change.Before.Text;
            PriorSource.Text = Describe(change.Before);
        }
        Conflict.Visibility = row.Promise?.Ambiguous == true ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = row.Promise is { Ambiguous: false } ? Visibility.Visible : Visibility.Collapsed;
        if (row.Promise is { Ambiguous: false } p)
        {
            Subject.Text = p.Action?.Title ?? p.Line.Text;
            Person.Text = p.Owner;
            Deadline.Text = p.Due;
            Progress.SelectedIndex = (int)(p.Action?.State ?? ActionState.Open);
            Confirm.Content = p.Action == null ? L.T("确认并保存") : L.T("保存修改");
        }
        ContentArea.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
        filling = false;
        LockDraft(false);
    }

    private void Tell(string? key)
    {
        Status.Visibility = string.IsNullOrEmpty(key) ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(Status, "Text", () => key == null ? "" : L.T(key));
    }

    private void LockDraft(bool dirty)
    {
        editing = dirty;
        Refresh.IsEnabled = ModePick.IsEnabled = ScopePick.IsEnabled = Results.IsEnabled = Query.IsEnabled =
            Back.IsEnabled = OpenSource.IsEnabled = OpenPrior.IsEnabled = SaveChangeMemory.IsEnabled = !editing && !busy;
        Editor.IsEnabled = !busy;
        CancelEdit.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        Subject.IsReadOnly = Person.IsReadOnly = Deadline.IsReadOnly = staleDraft;
        Progress.IsEnabled = !staleDraft;
        Confirm.IsEnabled = !staleDraft && !string.IsNullOrWhiteSpace(Subject.Text);
    }

    private void Edited(object sender, RoutedEventArgs e)
    {
        if (!filling && Results?.SelectedItem is Row { Promise: not null }) LockDraft(true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is Row row) drafts.Remove(row.Key);
        Result_Changed(Results, null!);
        Tell(null);
    }

    private void Unsave_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Row { Star: { } star } row || lastRemoval != 0 && Environment.TickCount64 - lastRemoval < 400) return;
        if (!model.Store.SetCoachFavorite(star.Meeting, star.Entry.Id, !star.Favorite))
        {
            Tell("收藏未保存，请检查本机写入权限后重试。");
            return;
        }
        lastRemoval = Environment.TickCount64;
        if (Mode == 3)
        {
            rows[Array.IndexOf(rows, row)] = row with { Star = star with { Favorite = !star.Favorite } };
            ApplyFilter(row.Key);
            Tell(star.Favorite ? "已取消收藏" : "已收藏的重点");
            return;
        }
        undo = star;
        rows = rows.Where(r => r.Key != row.Key).ToArray();
        ApplyFilter();
        Tell("已取消收藏");
        Undo.Visibility = Visibility.Visible;
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (undo == null) return;
        if (!model.Store.SetCoachFavorite(undo.Meeting, undo.Entry.Id, true))
        {
            Tell("收藏未保存，请检查本机写入权限后重试。");
            return;
        }
        Reload(undo.Meeting + "/" + undo.Entry.Id);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Row row || editing || busy) return;
        if (row.Star != null)
        {
            if (!host.OpenSavedHighlight(row.Star)) Tell("来源不可用");
            return;
        }
        var line = sender == OpenPrior ? row.Change?.Before : row.Latest;
        if (line == null || !host.OpenLine(line, replay: false)) Tell("来源不可用");
    }

    private void SaveChangeMemory_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Row { Change: { } change } || editing || busy) return;
        string? GroupOfLine(ConversationLine line) =>
            line.Entry.Meeting is { } meeting ? model.Store.GroupOf(meeting)
            : line.Chat ? host.ProjectForMessage(line.Entry) : null;
        var groupId = Group ?? GroupOfLine(change.After) ?? GroupOfLine(change.Before);
        var latestText = change.After.Text.Trim();
        var priorExcerpt = Evidence.Excerpt(change.Before.Text.Trim(), "", 120);
        var sourceText = $"{L.T("需求变化")} · {Describe(change.After)}";
        var banner = L.F("此前原话（{0}）：{1}", Describe(change.Before), priorExcerpt);
        var dialog = ProjectMemoryWindow.ForDraft(model, groupId, MemoryKind.Requirement, latestText, sourceText, banner);
        dialog.Owner = host;
        dialog.ShowDialog();
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (busy || staleDraft || Results.SelectedItem is not Row { Promise: { Ambiguous: false } p } row ||
            string.IsNullOrWhiteSpace(Subject.Text) || Progress.SelectedIndex < 0) return;
        using var run = saving = new CancellationTokenSource();
        busy = true;
        LockDraft(editing);
        var group = Group;
        var display = model.Settings.SpeakerDisplay;
        try
        {
            // Re-check both the source and project before persisting the user's edit. The
            // underlying export may have been unlinked, moved, or changed since the list loaded.
            var current = await Task.Run(() => MeetingReview.Confirmable(p.Line, id => model.Store.Snapshot(id, freezeLines: true), display)
                && ConversationTimeline.ChatsCurrent([p.Line], source, run.Token), run.Token);
            if (saving != run || run.IsCancellationRequested) return;
            var data = book.Read();
            var existing = data.Actions.FirstOrDefault(a => a.Sources.Contains(p.Line.Entry.Key));
            var assigned = p.Line.Entry.Meeting is { } id ? model.Store.GroupOf(id) :
                data.ChatProjects.GetValueOrDefault(p.Line.Entry.Key) ??
                new ConversationShelf(Paths.Roaming).Read().GetValueOrDefault(p.Line.Entry.ConversationId!)?.Group;
            if (!current || group != null && group != assigned || !LinkedAction.SameVersion(p.Action, existing))
            {
                Tell("来源或跟进状态已变更，请放弃修改后刷新。");
                return;
            }
            var saved = book.Confirm(existing?.Id, Subject.Text, Person.Text, Deadline.Text, (ActionState)Progress.SelectedIndex,
                [p.Line.Entry.Key], DateTime.UtcNow, p.Line.LineId, expected: p.Action);
            drafts.Remove(row.Key);
            InvalidateReview();
            var next = row with { Title = StateLabel(saved) + " · " + saved.Title,
                Promise = new(p.Line, saved.Owner, saved.Due, saved) };
            rows[Array.IndexOf(rows, row)] = next;
            ApplyFilter(row.Key);
            Tell("已保存到「研究与复盘」。");
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (StaleActionException) { Tell("来源或跟进状态已变更，请放弃修改后刷新。"); }
        catch (Exception ex)
        {
            if (saving == run)
            {
                Log.Debug($"review: confirm failed ({ex.GetType().Name})");
                Tell("保存失败，请核对本机记录和写入权限后重试。");
            }
        }
        finally
        {
            bool reloadAfter = false;
            string? reloadKey = null;
            if (saving == run)
            {
                saving = null;
                busy = false;
                LockDraft(editing);
                if (pendingSourceReload && Visibility == Visibility.Visible)
                {
                    reloadAfter = true;
                    reloadKey = pendingSourceSelection;
                    pendingSourceReload = false;
                    pendingSourceSelection = null;
                }
            }
            if (reloadAfter)
            {
                LockDraft(false);
                Reload(reloadKey);
            }
        }
    }

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var across = e.NewSize.Width >= 700;
        Workspace.ColumnDefinitions[0].Width = new GridLength(across ? .42 : 1, GridUnitType.Star);
        Workspace.ColumnDefinitions[1].Width = across ? new GridLength(.58, GridUnitType.Star) : new GridLength(0);
        Workspace.RowDefinitions[0].Height = new GridLength(across ? 1 : .34, GridUnitType.Star);
        Workspace.RowDefinitions[1].Height = across ? new GridLength(0) : new GridLength(.66, GridUnitType.Star);
        Grid.SetColumn(DetailPanel, across ? 1 : 0);
        Grid.SetRow(DetailPanel, across ? 0 : 1);
        DetailPanel.Margin = across ? new Thickness(10, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }
}
