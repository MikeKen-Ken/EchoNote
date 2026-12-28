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
    private readonly record struct AsyncSearchKey(
        string Query,
        int Scope,
        int Origin,
        bool FavOnly,
        long StoreMutationVersion,
        IReadOnlyDictionary<string, ConversationMark> Marks,
        IReadOnlyDictionary<string, ChatThread> Threads,
        string Lang);

    private CancellationTokenSource? listSearchCts;
    private int listSearchVersion;
    private (AsyncSearchKey Key, List<SessionRow> Rows)? cachedAsyncSearch;
    private AsyncSearchKey? activeAsyncSearchKey;
    private string? pendingAsyncSelectId;
    internal Task ConversationsReady => chatCache.CurrentTask;
    internal event Action? ConversationSourceChanged;
    internal bool ChatSourceAvailable => chatFolder != null;
    internal bool ChatIncomplete => chatFolder is { Limited: true } or { Skipped: > 0 } || notice != null;
    internal IReadOnlyList<WeChatMessage> ChatMessages => chatFolder?.Messages ?? [];
    private string? ActiveId => selected ?? chatId;
    private static bool IsChat(string id) => id.StartsWith("w:", StringComparison.Ordinal);
    private static string MarkKey(string id) => IsChat(id) ? id : ConversationShelf.Meeting(id);
    private ConversationMark Mark(string id) => marks.GetValueOrDefault(MarkKey(id), ConversationMark.Empty);
    internal string? GroupFor(string id) => !IsChat(id) ? model.Store.GroupOf(id)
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
            activeAsyncSearchKey = null;
            pendingAsyncSelectId = null;
            chatCache.Updated -= OnSharedWeChatUpdated;
            chatCacheLease?.Dispose();
            chatCacheLease = null;
            chatFolder = null;
            threads = WeChatSharedState.EmptyThreads;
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
        RecordsWorkspace.ShowLibraryNotice(key);
    }

    private void InvalidateAsyncSearch()
    {
        cachedAsyncSearch = null;
        activeAsyncSearchKey = null;
        pendingAsyncSelectId = null;
        listSearchVersion++;
        listSearchCts?.Cancel();
    }

    private AsyncSearchKey CurrentAsyncSearchKey(string q) => new(
        q,
        archiveScope,
        OriginFilter.SelectedIndex,
        FavoriteOnly.IsChecked == true,
        model.Store.StoreMutationVersion,
        marks,
        threads,
        L.Language);

    private static bool SameAsyncSearchKey(AsyncSearchKey a, AsyncSearchKey b) =>
        string.Equals(a.Query, b.Query, StringComparison.Ordinal)
        && a.Scope == b.Scope
        && a.Origin == b.Origin
        && a.FavOnly == b.FavOnly
        && a.StoreMutationVersion == b.StoreMutationVersion
        && ReferenceEquals(a.Marks, b.Marks)
        && ReferenceEquals(a.Threads, b.Threads)
        && string.Equals(a.Lang, b.Lang, StringComparison.Ordinal);

    private bool HasCachedAsyncSearch(string q) =>
        cachedAsyncSearch is { } c && SameAsyncSearchKey(c.Key, CurrentAsyncSearchKey(q));

    private void StartAsyncConversationSearch(string q) => StartAsyncConversationSearchWithSelect(q, null);

    private void StartAsyncConversationSearchWithSelect(string q, string? selectId)
    {
        var key = CurrentAsyncSearchKey(q);
        if (listSearchCts != null && activeAsyncSearchKey is { } active && SameAsyncSearchKey(active, key))
        {
            if (selectId != null) pendingAsyncSelectId = selectId;
            return;
        }

        listSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        listSearchCts = cts;
        activeAsyncSearchKey = key;
        pendingAsyncSelectId = selectId;
        var token = cts.Token;
        var version = ++listSearchVersion;
        var store = model.Store;
        var liveId = model.LiveSessionId;
        var tag = q.StartsWith('#');
        var tagQuery = tag ? q[1..].Trim() : "";

        _ = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var sessions = store.All;
                var computed = ComputeConversationRows(
                    q, tag, tagQuery, sessions, store, key.Threads, key.Marks,
                    key.Scope, key.Origin, key.FavOnly, liveId, token);
                token.ThrowIfCancellationRequested();
                Dispatcher.BeginInvoke(() =>
                {
                    if (libraryClosed || token.IsCancellationRequested || version != listSearchVersion) return;
                    if (!SameAsyncSearchKey(key, CurrentAsyncSearchKey(SearchBox.Text.Trim())))
                        return;
                    var nextSelectId = pendingAsyncSelectId;
                    if (ReferenceEquals(listSearchCts, cts))
                    {
                        listSearchCts = null;
                        activeAsyncSearchKey = null;
                        pendingAsyncSelectId = null;
                    }
                    cachedAsyncSearch = (key, computed);
                    RefreshList(nextSelectId);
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
                    if (ReferenceEquals(listSearchCts, cts))
                    {
                        listSearchCts = null;
                        activeAsyncSearchKey = null;
                        pendingAsyncSelectId = null;
                    }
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
        if (q.Length > 0)
            return HasCachedAsyncSearch(q) ? cachedAsyncSearch!.Value.Rows : [];

        var rows = new List<(DateTime? Stamp, SessionRow Row)>();
        bool Include(ConversationMark mark) => FavoriteOnly.IsChecked != true || mark.Favorite;
        static string Title(ConversationMark mark, string title) => (mark.Favorite ? "★ " : "") + title;
        if (OriginFilter.SelectedIndex != 2)
            foreach (var s in model.Store.All)
            {
                if (!InLibraryScope(s)) continue;
                var mark = Mark(s.Id);
                if (!Include(mark)) continue;
                var stamp = s.StartedAt.ToLocalTime();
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
        if (activeWorkspace != WorkspaceKind.Records) ShowLibrary();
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

    internal void RenderActions()
    {
        var id = ActiveId;
        var mark = id == null ? ConversationMark.Empty : Mark(id);
        if (tagOwner != id) EndTags();
        RecordsWorkspace.RenderActionToolbar(
            hasId: id != null,
            canEditMarks: id != null && (!IsChat(id) || !marksFailed),
            canArchive: id != null && id != model.Store.LiveId && (!IsChat(id) || !marksFailed),
            hasSessionSelected: selected != null,
            favorite: mark.Favorite,
            archived: id != null && Archived(id),
            tags: mark.Tags);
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

    internal void ToggleFavoriteActive()
    {
        if (ActiveId is { } id) SaveMark(id, Mark(id) with { Favorite = !Mark(id).Favorite });
    }

    internal void ToggleArchiveActive()
    {
        if (ActiveId is not { } id || id == model.Store.LiveId) return;
        if (IsChat(id)) SaveMark(id, Mark(id) with { Archived = !Archived(id) });
        else LibraryAction(() => { model.Store.SetArchived(id, !Archived(id)); todoBadgeDirty = true; treeDirty = true; RefreshList(); });
    }

    internal void BeginEditTags()
    {
        if (ActiveId is not { } id) return;
        tagOwner = id;
        RecordsWorkspace.BeginEditTagsUi(Mark(id).Tags);
    }

    internal void EndTags()
    {
        tagOwner = null;
        RecordsWorkspace.EndTagsUi();
    }

    internal void HandleTagEditorKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitTags(); e.Handled = true; }
        if (e.Key == Key.Escape) { EndTags(); e.Handled = true; }
    }

    internal void CommitTags()
    {
        if (tagOwner is { } id && id == ActiveId && SaveMark(id, Mark(id) with { Tags = RecordsWorkspace.EditedTagsText }))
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
            if (PromptCreateGroup() is { } created)
            {
                expandedGroups[ProjectKey(created.Id)] = true;
                MoveConversation(id, created.Id);
            }
        };
        menu.Items.Add(create);
        Add(null, DefaultTitleFor(id));
        foreach (var group in model.Store.Groups) Add(group.Id, group.Name);
    }

    internal void OpenMoveGroupMenu(FrameworkElement target)
    {
        if (ActiveId is not { } id) return;
        var menu = new ContextMenu { PlacementTarget = target };
        PopulateMoves(menu, id);
        menu.IsOpen = true;
    }

    private void ShowRow(string id)
    {
        if (!IsChat(id)) { ShowDetail(id); return; }
        if (!threads.TryGetValue(id, out var chat)) return;
        selected = null;
        chatId = id;
        ShowLibrary();
        RecordsWorkspace.ShowChatThread(chat, SearchBox.Text.Trim());
        RenderActions();
        RefreshCapture();
    }

    internal string? ProjectForMessage(Evidence entry)
    {
        if (entry.ConversationId is not { } id) return null;
        try { return new ResearchBook(Paths.Roaming).Read().ChatProjects.GetValueOrDefault(entry.Key) ?? GroupFor(id); }
        catch { return null; }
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
                    !OpenSearchMeeting(meeting, "") || !RecordsWorkspace.LocateTurn(meeting, line.LineId, t)) return false;
                if (replay && RecordsWorkspace.HasAudio) RecordsWorkspace.ReplayAt(meeting, t);
                return true;
            }
            if (!OpenSearchMeeting(meeting, "")) return false;
            return RecordsWorkspace.TryBringNoteIntoView(line.Entry.Kind, line.Text, line.Entry.Seconds);
        }
        if (line.Entry.ConversationId is not { } id || !threads.TryGetValue(id, out _)) return false;
        return RecordsWorkspace.OpenChatEvidence(line.Entry);
    }
}
