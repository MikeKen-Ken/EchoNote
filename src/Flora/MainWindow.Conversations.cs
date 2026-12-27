using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.Localization;

namespace Flora.App;

public partial class MainWindow
{
    private readonly ConversationShelf shelf = new(Paths.Roaming);
    private IReadOnlyDictionary<string, ConversationMark> marks = new Dictionary<string, ConversationMark>();
    private readonly WeChatPreference source = ((App)Application.Current).SearchPreference;
    private readonly WeChatSharedCache chatCache = ((App)Application.Current).WeChatCache;
    private IDisposable? chatCacheLease;
    private WeChatFolder? chatFolder;
    private IReadOnlyDictionary<string, ChatThread> threads = new Dictionary<string, ChatThread>();
    private string? linkedFolder, chatId, tagOwner, notice;
    private bool libraryClosed, resetting, marksFailed;
    private IReadOnlyDictionary<string, ChatThread>? cachedChatThreads;
    private IReadOnlyDictionary<string, ConversationMark>? cachedChatMarks;
    private string? cachedChatQuery;
    private int cachedChatScope = -1;
    private int cachedChatOrigin = -1;
    private bool cachedChatFavorite;
    private List<(DateTime? Stamp, SessionRow Row)>? cachedChatRows;
    private CancellationTokenSource? listSearchCts;
    private int listSearchVersion;
    private (string Query, int Scope, int Origin, bool FavOnly, List<SessionRow> Rows)? cachedAsyncSearch;
    internal Task ConversationsReady => chatCache.CurrentTask;
    internal event Action? ConversationSourceChanged;
    internal bool ChatSourceAvailable => chatFolder != null;
    internal bool ChatIncomplete => chatFolder is { Limited: true } or { Skipped: > 0 } || notice != null;
    internal IReadOnlyList<WeChatMessage> ChatMessages => chatFolder?.Messages ?? [];
    private string? ActiveId => selected ?? chatId;
    private static bool IsChat(string id) => id.StartsWith("w:", StringComparison.Ordinal);
    private static string MarkKey(string id) => IsChat(id) ? id : ConversationShelf.Meeting(id);
    private ConversationMark Mark(string id) => marks.GetValueOrDefault(MarkKey(id), ConversationMark.Empty);
    private string? GroupFor(string id) => !IsChat(id) ? model.Store.GroupOf(id)
        : Mark(id).Group is { } group && model.Store.Groups.Any(g => g.Id == group) ? group : null;
    private bool Archived(string id) => IsChat(id) ? Mark(id).Archived : model.Store.IsArchived(id);

    private void SetupConversations()
    {
        ReadMarks();
        chatCache.Updated += OnSharedWeChatUpdated;
        chatCacheLease = chatCache.Attach();
        Closed += (_, _) =>
        {
            libraryClosed = true;
            listSearchCts?.Cancel();
            listSearchCts?.Dispose();
            listSearchCts = null;
            chatCache.Updated -= OnSharedWeChatUpdated;
            chatCacheLease?.Dispose();
            chatCacheLease = null;
            chatFolder = null;
            threads = WeChatSharedState.EmptyThreads;
            ChatRows.ItemsSource = null;
            ConversationSourceChanged?.Invoke();
        };
        var current = chatCache.Current;
        if (current.FolderPath != null || current.Folder != null || current.ReadFailed)
            ApplySharedWeChatState(current);
        _ = chatCache.EnsureLoadedAsync();
    }

    private void ReadMarks()
    {
        try { marks = shelf.Read(); marksFailed = false; }
        catch { marksFailed = true; }
    }

    private void OnSharedWeChatUpdated(WeChatSharedState state)
    {
        if (libraryClosed) return;
        ApplySharedWeChatState(state);
    }

    private void ApplySharedWeChatState(WeChatSharedState state)
    {
        linkedFolder = state.FolderPath;
        if (state.ReadFailed)
        {
            notice = "微信目录暂不可用，将自动重试。";
            if (chatFolder != null || threads.Count > 0)
                ReplaceChats(null, WeChatSharedState.EmptyThreads);
            ShowNotice();
            return;
        }
        if (state.Folder == null)
        {
            notice = null;
            if (chatFolder != null || threads.Count > 0)
                ReplaceChats(null, WeChatSharedState.EmptyThreads);
            ShowNotice();
            return;
        }
        notice = state.Folder.Limited || state.Folder.Skipped > 0
            ? "部分微信文件未读取，请在「微信来源」中检查。"
            : null;
        if (!ReferenceEquals(chatFolder, state.Folder) || !ReferenceEquals(threads, state.Threads))
            ReplaceChats(state.Folder, state.Threads);
        ShowNotice();
    }

    private void ReplaceChats(WeChatFolder? folder, IReadOnlyDictionary<string, ChatThread> list)
    {
        chatFolder = folder;
        threads = list;
        cachedChatRows = null;
        InvalidateAsyncSearch();
        treeDirty = true;
        ConversationSourceChanged?.Invoke();
        RefreshList();
    }

    private void ShowNotice(string? error = null)
    {
        var key = error ?? (marksFailed ? "无法读取本机记录，请刷新。" : notice);
        LibraryNotice.Visibility = key == null ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(LibraryNotice, "Text", () => key == null ? "" : L.T(key));
    }

    private void InvalidateAsyncSearch()
    {
        cachedAsyncSearch = null;
        listSearchVersion++;
        listSearchCts?.Cancel();
    }

    private bool HasCachedAsyncSearch(string q) =>
        cachedAsyncSearch is { } c
        && string.Equals(c.Query, q, StringComparison.Ordinal)
        && c.Scope == archiveScope
        && c.Origin == OriginFilter.SelectedIndex
        && c.FavOnly == (FavoriteOnly.IsChecked == true);

    private void StartAsyncConversationSearch(string q)
    {
        listSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        listSearchCts = cts;
        var token = cts.Token;
        var version = ++listSearchVersion;
        var scope = archiveScope;
        var origin = OriginFilter.SelectedIndex;
        var favOnly = FavoriteOnly.IsChecked == true;
        var chatSnapshot = threads;
        var markSnapshot = marks;
        var liveId = model.LiveSessionId;
        var store = model.Store;
        var tag = q.StartsWith('#');
        var tagQuery = tag ? q[1..].Trim() : "";
        var lang = L.Language;

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var sessions = store.All;
                var computed = ComputeConversationRows(
                    q, tag, tagQuery, sessions, store, chatSnapshot, markSnapshot,
                    scope, origin, favOnly, liveId, token);
                token.ThrowIfCancellationRequested();
                Dispatcher.BeginInvoke(() =>
                {
                    if (libraryClosed || token.IsCancellationRequested || version != listSearchVersion) return;
                    if (!string.Equals(lang, L.Language, StringComparison.Ordinal)) return;
                    if (SearchBox.Text.Trim() != q || archiveScope != scope || OriginFilter.SelectedIndex != origin || (FavoriteOnly.IsChecked == true) != favOnly)
                        return;
                    cachedAsyncSearch = (q, scope, origin, favOnly, computed);
                    RefreshList();
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidOperationException)
            {
                // Concurrent mutation while scanning a session; retry lazily on next refresh.
            }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (ReferenceEquals(listSearchCts, cts)) listSearchCts = null;
                    cts.Dispose();
                });
            }
        }, token);
    }

    private static List<SessionRow> ComputeConversationRows(
        string q,
        bool tag,
        string tagQuery,
        IReadOnlyList<Session> sessions,
        SessionStore store,
        IReadOnlyDictionary<string, ChatThread> chatSnapshot,
        IReadOnlyDictionary<string, ConversationMark> markSnapshot,
        int scope,
        int origin,
        bool favOnly,
        string? liveId,
        CancellationToken ct)
    {
        var rows = new List<(DateTime? Stamp, SessionRow Row)>();
        bool Include(ConversationMark mark) => (!favOnly || mark.Favorite) && (!tag || mark.MatchesTag(tagQuery));
        bool MatchesScope(bool archived) => scope == 1 || (scope == 2 ? archived : !archived);
        static string Title(ConversationMark mark, string title) => (mark.Favorite ? "★ " : "") + title;

        if (origin != 2)
        {
            foreach (var raw in sessions)
            {
                ct.ThrowIfCancellationRequested();
                var archived = store.IsArchived(raw.Id);
                if (!MatchesScope(archived)) continue;
                var mark = markSnapshot.GetValueOrDefault(ConversationShelf.Meeting(raw.Id), ConversationMark.Empty);
                if (!Include(mark)) continue;
                var s = raw.Id == liveId ? (store.Snapshot(raw.Id) ?? raw) : raw;
                var stamp = s.StartedAt.ToLocalTime();
                var displayTitle = DisplayTitle(s);
                if (!tag && q.Length > 0 && !SessionSearch.Matches(s, q) &&
                    !displayTitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !stamp.ToString("yyyy-MM-dd HH:mm").Contains(q) &&
                    s.UserNotes?.Contains(q, StringComparison.OrdinalIgnoreCase) != true &&
                    !SpeakerLabels.Names(s).Values.Any(n => n.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                    !mark.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                var m = (int)Math.Round(s.Duration.TotalMinutes);
                var mins = m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
                rows.Add((stamp, new SessionRow(s.Id, Title(mark, (s.Id == liveId ? "● " : "") + displayTitle),
                    L.T("会议") + " · " + L.F("{0:MM-dd HH:mm} · {1} · {2} 句", stamp, mins, s.Lines.Count))
                    { Archived = archived }));
            }
        }
        if (origin != 1)
        {
            foreach (var chat in chatSnapshot.Values)
            {
                ct.ThrowIfCancellationRequested();
                var mark = markSnapshot.GetValueOrDefault(chat.Id, ConversationMark.Empty);
                if (!Include(mark) || !MatchesScope(mark.Archived)) continue;
                if (!tag && q.Length > 0 && !mark.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !chat.Messages.Any(m => m.Matches(q))) continue;
                var time = chat.Last?.ToString("MM-dd HH:mm") ?? L.T("日期不详");
                rows.Add((chat.Last, new SessionRow(chat.Id, Title(mark, chat.Title),
                    L.T("微信") + " · " + time + " · " + L.F("{0} 条消息", chat.Messages.Length)) { Archived = mark.Archived }));
            }
        }
        return rows.OrderByDescending(r => r.Stamp).Select(r => r.Row).ToList();
    }

    private List<SessionRow> ConversationRows(string q)
    {
        if (q.Length > 0 && HasCachedAsyncSearch(q))
            return cachedAsyncSearch!.Value.Rows;

        var rows = new List<(DateTime? Stamp, SessionRow Row)>();
        bool tag = q.StartsWith('#');
        bool Include(ConversationMark mark) => (FavoriteOnly.IsChecked != true || mark.Favorite)
            && (!tag || mark.MatchesTag(q[1..].Trim()));
        static string Title(ConversationMark mark, string title) => (mark.Favorite ? "★ " : "") + title;
        if (OriginFilter.SelectedIndex != 2)
            foreach (var s in model.Store.All)
            {
                if (!InLibraryScope(s)) continue;
                var mark = Mark(s.Id);
                if (!Include(mark)) continue;
                var stamp = s.StartedAt.ToLocalTime();
                if (!tag && q.Length > 0 && !SessionSearch.Matches(s, q) &&
                    !DisplayTitle(s).Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !stamp.ToString("yyyy-MM-dd HH:mm").Contains(q) &&
                    s.UserNotes?.Contains(q, StringComparison.OrdinalIgnoreCase) != true &&
                    !SpeakerLabels.Names(s).Values.Any(n => n.Contains(q, StringComparison.OrdinalIgnoreCase)) &&
                    !mark.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add((stamp, new SessionRow(s.Id, Title(mark, (s.Id == model.LiveSessionId ? "● " : "") + DisplayTitle(s)),
                    L.T("会议") + " · " + L.F("{0:MM-dd HH:mm} · {1} · {2} 句", stamp, Minutes(s), s.Lines.Count))
                    { Archived = model.Store.IsArchived(s.Id) }));
            }
        if (OriginFilter.SelectedIndex != 1)
        {
            var favOnly = FavoriteOnly.IsChecked == true;
            if (cachedChatRows != null &&
                ReferenceEquals(cachedChatThreads, threads) &&
                ReferenceEquals(cachedChatMarks, marks) &&
                cachedChatQuery == q &&
                cachedChatScope == archiveScope &&
                cachedChatOrigin == OriginFilter.SelectedIndex &&
                cachedChatFavorite == favOnly)
            {
                rows.AddRange(cachedChatRows);
            }
            else
            {
                var chatList = new List<(DateTime? Stamp, SessionRow Row)>();
                foreach (var chat in threads.Values)
                {
                    var mark = Mark(chat.Id);
                    if (!Include(mark) || !MatchesArchiveScope(chat.Id)) continue;
                    if (!tag && q.Length > 0 && !mark.Tags.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !chat.Messages.Any(m => m.Matches(q))) continue;
                    var time = chat.Last?.ToString("MM-dd HH:mm") ?? L.T("日期不详");
                    chatList.Add((chat.Last, new SessionRow(chat.Id, Title(mark, chat.Title),
                        L.T("微信") + " · " + time + " · " + L.F("{0} 条消息", chat.Messages.Length)) { Archived = mark.Archived }));
                }
                rows.AddRange(chatList);
                cachedChatThreads = threads;
                cachedChatMarks = marks;
                cachedChatQuery = q;
                cachedChatScope = archiveScope;
                cachedChatOrigin = OriginFilter.SelectedIndex;
                cachedChatFavorite = favOnly;
                cachedChatRows = chatList;
            }
        }
        return rows.OrderByDescending(r => r.Stamp).Select(r => r.Row).ToList();
    }

    private void Origin_Changed(object sender, SelectionChangedEventArgs e) => ConversationFilter_Click(sender, e);
    private void ConversationFilter_Click(object sender, RoutedEventArgs e)
    {
        if (SessionList == null || resetting) return;
        treeDirty = true;
        InvalidateAsyncSearch();
        if (Followup?.IsVisible == true) ShowLibrary();
        SetMergeMode(false);
        searchTimer.Stop();
        RefreshList();
    }

    private void ResetConversationFilters()
    {
        resetting = true;
        FavoriteOnly.IsChecked = false;
        OriginFilter.SelectedIndex = 0;
        resetting = false;
        SetMergeMode(false);
    }

    private void RenderActions()
    {
        var id = ActiveId;
        var mark = id == null ? ConversationMark.Empty : Mark(id);
        if (tagOwner != id) EndTags();
        FavoriteBtn.IsEnabled = TagsBtn.IsEnabled = id != null && !marksFailed;
        ArchiveBtn.IsEnabled = id != null && id != model.Store.LiveId && (!IsChat(id) || !marksFailed);
        GroupBtn.IsEnabled = id != null && (!IsChat(id) || !marksFailed);
        TimelineBtn.IsEnabled = id != null;
        BriefBtn.IsEnabled = selected != null;
        UiText.Set(FavoriteBtn, "Content", () => mark.Favorite ? L.T("★ 已收藏") : L.T("☆ 收藏"));
        bool archived = id != null && Archived(id);
        UiText.Set(ArchiveBtn, "Content", () => archived ? L.T("恢复") : L.T("归档"));
        TagLine.Text = string.Join("   ", mark.Tags.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(x => "#" + x));
        TagLine.ToolTip = TagLine.Text;
        TagLine.Visibility = TagLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowNotice();
    }

    private bool SaveMark(string id, ConversationMark mark)
    {
        if (id != ActiveId || libraryClosed || marksFailed) return false;
        try
        {
            marks = shelf.Save(MarkKey(id), Mark(id), mark);
            cachedChatRows = null;
            InvalidateAsyncSearch();
            treeDirty = true;
            RefreshList();
            return true;
        }
        catch (ArgumentException) { ShowNotice("用逗号分隔，最多 10 个标签，每个不超过 32 字。"); }
        catch
        {
            ReadMarks();
            RefreshList();
            ShowNotice("保存失败，请核对本机记录和写入权限后重试。");
        }
        return false;
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveId is { } id) SaveMark(id, Mark(id) with { Favorite = !Mark(id).Favorite });
    }

    private void Archive_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveId is not { } id || id == model.Store.LiveId) return;
        if (IsChat(id)) SaveMark(id, Mark(id) with { Archived = !Archived(id) });
        else LibraryAction(() => { model.Store.SetArchived(id, !Archived(id)); todoBadgeDirty = true; treeDirty = true; RefreshList(); });
    }

    private void Tags_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveId is not { } id) return;
        tagOwner = id;
        TagEditor.Text = Mark(id).Tags;
        TagForm.Visibility = Visibility.Visible;
        TagEditor.Focus();
        TagEditor.SelectAll();
    }
    private void EndTags() { tagOwner = null; TagForm.Visibility = Visibility.Collapsed; TagEditor.Clear(); }
    private void CancelTags_Click(object sender, RoutedEventArgs e) => EndTags();
    private void TagEditor_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SaveTags_Click(sender, e); e.Handled = true; }
        if (e.Key == Key.Escape) { EndTags(); e.Handled = true; }
    }
    private void SaveTags_Click(object sender, RoutedEventArgs e)
    {
        if (tagOwner is { } id && id == ActiveId && SaveMark(id, Mark(id) with { Tags = TagEditor.Text }))
        {
            EndTags();
            if (!IsChat(id)) _ = model.TryAutoExportAsync(id, quiet: true);
        }
    }


    internal void MoveConversation(string id, string? group)
    {
        if (id != ActiveId || (group != null && !model.Store.Groups.Any(g => g.Id == group))) return;
        if (IsChat(id))
        {
            if (SaveMark(id, Mark(id) with { Group = group })) ConversationSourceChanged?.Invoke();
        }
        else
        {
            var before = model.Store.GroupOf(id);
            LibraryAction(() => { model.Store.MoveToGroup(id, group); treeDirty = true; RefreshList(id); });
            if (group != null && group != before &&
                model.Store.GroupOf(id) == group &&
                model.Store.GroupExportFolder(group) != null &&
                model.Store.Get(id) is { EndedAt: not null })
            {
                _ = model.TryAutoExportAsync(id, quiet: true);
            }
        }
        // Expand only the destination actually saved, including a previously collapsed source.
        if (GroupFor(id) == group)
            foreach (var node in treeGroups.Where(g => g.Children.Any(r => r.Id == id))) node.IsExpanded = true;
    }

    private void PopulateMoves(ContextMenu menu, string id)
    {
        void Add(string? group, string label)
        {
            var item = new MenuItem { Header = new TextBlock { Text = label, MaxWidth = 260,
                TextTrimming = TextTrimming.CharacterEllipsis }, IsChecked = GroupFor(id) == group, IsCheckable = true };
            item.Click += (_, _) => MoveConversation(id, group);
            menu.Items.Add(item);
        }
        var create = new MenuItem { Header = "＋ " + L.T("新建分组") };
        create.Click += (_, _) =>
        {
            var dialog = new GroupNameWindow(model.Store) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.Created != null) MoveConversation(id, dialog.Created.Id);
        };
        menu.Items.Add(create);
        Add(null, DefaultTitleFor(id));
        foreach (var group in model.Store.Groups) Add(group.Id, group.Name);
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveId is not { } id) return;
        var menu = new ContextMenu { PlacementTarget = GroupBtn };
        PopulateMoves(menu, id);
        menu.IsOpen = true;
    }

    private string? chatQuery;
    private int[] chatHits = [];
    private void LeaveMeeting()
    {
        if (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused) SearchBox.Focus();
        selected = null;
        detailDirty = false;
        snapshotsLoadVersion++;
        snapshotsKey = null;
        snapshotsSessionId = null;
        FocusHistory.ShowFor(model.Store, null);
        SpeechTimeline.Show(null, lines);
        ApplyAudioPath(null);
        lines.Clear();
        searchRevision++;
        ClearHighlights();
        searchMatches.Clear();
        appliedSession = null;
        SearchNavigation.Visibility = Detail.Visibility = Visibility.Collapsed;
    }

    private void LeaveChat()
    {
        var wasVisible = ChatDetail.Visibility == Visibility.Visible;
        chatId = chatQuery = null;
        chatHits = [];
        ChatRows.ItemsSource = null;
        ChatTitle.Text = ChatMeta.Text = ChatPosition.Text = "";
        ChatDetail.Visibility = Visibility.Collapsed;
        if (wasVisible) RefreshCapture();
    }

    private void ShowRow(string id)
    {
        if (!IsChat(id)) { ShowDetail(id); return; }
        if (!threads.TryGetValue(id, out var chat)) return;
        if (selected != null) LeaveMeeting();
        var q = SearchBox.Text.Trim();
        bool sameChat = chatId == id;
        var old = sameChat ? ChatRows.SelectedItem as WeChatMessage : null;
        chatId = id;
        EmptyText.Visibility = Detail.Visibility = Visibility.Collapsed;
        ChatDetail.Visibility = Visibility.Visible;
        RefreshCapture();
        ChatTitle.Text = chat.Title;
        ChatMeta.Text = L.T("微信") + " · " + L.F("{0} 条消息", chat.Messages.Length) +
            (GroupFor(id) is { } group ? " · " + model.Store.Groups.FirstOrDefault(g => g.Id == group)?.Name : "");
        if (!sameChat || chatQuery != q || !ReferenceEquals(ChatRows.ItemsSource, chat.Messages))
        {
            chatHits = q.Length == 0 || q.StartsWith('#') ? [] : Enumerable.Range(0, chat.Messages.Length)
                .Where(i => chat.Messages[i].Matches(q)).ToArray();
            ChatRows.ItemsSource = chat.Messages;
            var pos = old == null || q != chatQuery ? -1 : Array.IndexOf(chat.Messages, old);
            chatQuery = q;
            SelectChatLine(pos >= 0 ? pos : chatHits.Length > 0 ? chatHits[0] : chat.Messages.Length - 1);
        }
        ChatPositionChanged();
        RenderActions();
    }

    private void SelectChatLine(int i)
    {
        if (i < 0 || i >= ChatRows.Items.Count) return;
        ChatRows.SelectedIndex = i;
        ChatRows.ScrollIntoView(ChatRows.SelectedItem);
    }
    private void ChatSelection_Changed(object sender, SelectionChangedEventArgs e) => ChatPositionChanged();
    private void ChatPositionChanged()
    {
        int i = ChatRows.SelectedIndex;
        ChatTask.IsEnabled = ChatRemember.IsEnabled = i >= 0;
        NextChat.IsEnabled = PrevChat.IsEnabled = chatHits.Length > 0;
        int hit = Array.BinarySearch(chatHits, i);
        ChatPosition.Text = chatHits.Length == 0 ? $"{i + 1} / {ChatRows.Items.Count}" : $"{Math.Max(0, hit + 1)} / {chatHits.Length}";
    }
    private void MoveChatHit(int step)
    {
        if (chatHits.Length == 0) return;
        int n = Array.BinarySearch(chatHits, ChatRows.SelectedIndex);
        int next = n < 0 ? ~n + (step > 0 ? 0 : -1) : n + step;
        SelectChatLine(chatHits[(next + chatHits.Length) % chatHits.Length]);
    }
    private void PrevChat_Click(object sender, RoutedEventArgs e) => MoveChatHit(-1);
    private void NextChat_Click(object sender, RoutedEventArgs e) => MoveChatHit(1);
    internal string? ProjectForMessage(Evidence entry)
    {
        if (entry.ConversationId is not { } id) return null;
        try { return new ResearchBook(Paths.Roaming).Read().ChatProjects.GetValueOrDefault(entry.Key) ?? GroupFor(id); }
        catch { return null; }
    }

    private void ChatRemember_Click(object sender, RoutedEventArgs e)
    {
        if (chatId is { } id && ChatRows.SelectedItem is WeChatMessage message)
        {
            var entry = Evidence.From(message);
            OpenProjectMemory(ProjectForMessage(entry), entry);
        }
    }
    private void ChatTask_Click(object sender, RoutedEventArgs e)
    {
        if (ChatRows.SelectedItem is WeChatMessage message) ResearchWindow.OpenLibrary(this, Evidence.From(message));
    }
    private void Review_Click(object sender, RoutedEventArgs e) => ResearchWindow.OpenLibrary(this);

    private readonly Dictionary<(EvidenceKind, string, double?), FrameworkElement> noteLocations = [];
    private void RegisterNote(NoteSection section, NoteItem item, FrameworkElement element)
    {
        var kind = TodoCenter.IsTodoSection(section) ? EvidenceKind.Task : EvidenceKind.Decision;
        if (kind == EvidenceKind.Task || section.Key == "conclusions")
            noteLocations.TryAdd((kind, item.Text, item.T is >= 0 and <= 31536000 ? item.T : null), element);
    }

    internal bool OpenLine(ConversationLine line, bool replay = true)
    {
        if (line.Entry.Meeting is { } meeting)
        {
            if (line.Entry.Kind == EvidenceKind.Quote)
            {
                if (line.Entry.Seconds is not { } t) return false;
                if (string.IsNullOrEmpty(line.LineId))
                    return replay && OpenAt(meeting, t, line.Text, line.Entry.QuoteLineId);
                if (!ConversationTimeline.MeetingsCurrent([line], model.Store.Snapshot, model.Settings.SpeakerDisplay) ||
                    !OpenSearchMeeting(meeting, "") || !LocateTurn(meeting, line.LineId, t)) return false;
                if (replay && currentAudioPath != null) PlayEvidence(meeting, t);
                return true;
            }
            if (!OpenSearchMeeting(meeting, "") ||
                !noteLocations.TryGetValue((line.Entry.Kind, line.Text, line.Entry.Seconds), out var location)) return false;
            UpdateLayout();
            location.BringIntoView();
            return true;
        }
        if (line.Entry.ConversationId is not { } id || !threads.TryGetValue(id, out var chat)) return false;
        var index = Array.FindIndex(chat.Messages, m => Evidence.From(m).Key == line.Entry.Key);
        if (index < 0) return false;
        ShowLibrary();
        ResetConversationFilters();
        if (!MatchesArchiveScope(id)) AllScope.IsChecked = true;
        SearchBox.Clear();
        RefreshList(id);
        foreach (var g in treeGroups.Where(g => g.Children.Any(c => c.Id == id))) g.IsExpanded = true;
        SelectChatLine(index);
        return chatId == id;
    }
}
