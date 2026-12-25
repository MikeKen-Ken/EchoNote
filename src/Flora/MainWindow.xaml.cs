using Flora.Localization;
using Flora.Sync;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace Flora.App;

/// The meeting records: every meeting with its notes and bilingual transcript. Rename, write the
/// notes again, export to Markdown, delete.
public partial class MainWindow : Window
{
    private readonly AppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private string? selected;
    private bool refreshingList;
    private int searchRevision;
    /// A search hit: in the notes, a range of one of their text boxes; in the transcript (whose lines are
    /// only made while in view), the line, which of its two texts, and which hit in that text.
    private sealed record SearchMatch(SelectableText? Box, System.Windows.Documents.TextRange? Range, int Line = -1, bool InDst = false, int Nth = 0)
    {
        public bool Notes => Box != null;
    }
    private readonly List<SearchMatch> searchMatches = [];
    /// What the transcript's lines highlight as they come into view.
    private string highlighted = "";
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private readonly System.Windows.Threading.DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    /// While a meeting runs the store changes several times a second (each line, each translation).
    /// Redrawing the list and the details for each kept the window busy most of the time and every
    /// click waited (issue #1): the list follows at most once a second, and not while minimised.
    private readonly System.Windows.Threading.DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    /// What the notes on show were built from: unchanged, they aren't built again.
    private string? notesKey;
    private string? snapshotsKey;
    private string? snapshotsSessionId;
    private int snapshotsLoadVersion;
    private string? waitingNotesSessionId;
    private int glossaryRevision;
    private bool treeDirty = true;
    private bool liveOnlyPending;
    private bool todoBadgeDirty = true;
    private bool detailDirty;
    private int lastSessionCount;
    private (string Current, SpeakerDisplayMode DefaultMode, string Language)? speakerDisplayBoxKey;
    private (SpeakerDisplayMode DefaultMode, string Language)? speakerDisplayItemsKey;
    private string? templateBoxItemsKey;
    private string? templateBoxSelectedId;
    private readonly Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?> snapshotCache = [];
    private readonly LocalAudioPlayer audioPlayer = new();
    private readonly System.Windows.Threading.DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? currentAudioPath;
    private bool draggingAudioSlider;

    public MainWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        SourceInitialized += (_, _) => Native.InstallMeetingFocusHook(this);
        model.FollowCaptureSetting(this, RefreshCapture);
        if (model.Inbox != null)
        {
            model.Inbox.Queue.MediaReceived += MediaReceived;
            Closed += (_, _) => model.Inbox.Queue.MediaReceived -= MediaReceived;
        }
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        audioTimer.Tick += (_, _) => RefreshAudioBar();
        audioPlayer.StateChanged += () => Dispatcher.BeginInvoke(RefreshAudioBar);
        Closed += (_, _) => { searchTimer.Stop(); listTimer.Stop(); audioTimer.Stop(); audioPlayer.Dispose(); Theme.Changed -= OnThemeChanged; };
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized && listPending) RefreshList(); };
        UiText.Set(this, "Title", () => L.F("{0} · 对话记录", L.T("拾声 · EchoNote")));
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(52, false);
        AppName.Text = Brand.Name;
        // Roomy by default, but never bigger than the screen it opens on.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width * 0.92);
        Height = Math.Min(Height, area.Height * 0.92);
        LinesList.ItemsSource = lines;
        FocusHistory.Open = OpenHighlight;
        SpeechTimeline.Locate = LocateTurn;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Theme.Changed += OnThemeChanged;
        model.Store.Changed += StoreUpdated;
        model.StateChanged += StateUpdated;
        model.DisplaySettingsChanged += DisplaySettingsUpdated;
        model.Sync.Changed += SyncUpdated;
        model.NotesChanged += OnNotesChanged;
        // 加入词库 buttons in the notes show what the glossary knows.
        model.Glossary.Changed += GlossaryUpdated;
        Closed += (_, _) =>
        {
            model.Store.Changed -= StoreUpdated;
            model.StateChanged -= StateUpdated;
            model.DisplaySettingsChanged -= DisplaySettingsUpdated;
            model.Sync.Changed -= SyncUpdated;
            model.Glossary.Changed -= GlossaryUpdated;
            model.NotesChanged -= OnNotesChanged;
            PropertyChangedEventManager.RemoveHandler(L.Instance, LanguageChanged, "Item[]");
        };
        Detail.SizeChanged += (_, e) => DetailHeader.MaxHeight = e.NewSize.Height * .34;
        SessionList.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SessionList.PreviewMouseRightButtonDown += (_, _) => ShowLibrary();
        // Restoring keyboard focus on activation must not navigate away from a live meeting.
        SearchBox.PreviewMouseLeftButtonDown += (_, _) => ShowLibrary();
        SearchBox.PreviewTextInput += (_, _) => ShowLibrary();
        SessionList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.PageDown or Key.PageUp)
                ShowLibrary();
        };
        ConversationSourceChanged += Followup.SourceChanged;
        Closed += (_, _) =>
        {
            ConversationSourceChanged -= Followup.SourceChanged;
            Followup.Leave();
        };
        SetupConversations();
        Refresh();
    }

    private void StoreUpdated() => Dispatcher.BeginInvoke(() => RequestList(liveOnly: true));
    private void StateUpdated() => Dispatcher.BeginInvoke(RefreshSelectedDetails);
    private void DisplaySettingsUpdated() => Dispatcher.BeginInvoke(SyncQuickTextSizeSlider);
    private void SyncUpdated() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        todoBadgeDirty = true;
        if (model.Sync.Status.State == SyncState.Succeeded)
            RefreshTodoBadge();
    });
    private void GlossaryUpdated() => Dispatcher.BeginInvoke(() => { glossaryRevision++; RefreshSelectedDetails(); });

    private void OnThemeChanged() => Dispatcher.BeginInvoke(() =>
    {
        RenderThemeButton();
        notesKey = null;
        snapshotsKey = null;
        if (selected != null) ShowDetail(selected);
    });

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        cachedChatRows = null;
        snapshotsKey = null;
        treeDirty = true;
        Followup.LanguageChanged();
        Refresh();
    }

    public void Refresh()
    {
        treeDirty = true;
        AppName.Text = Brand.Name;
        UiText.Set(ListenBtn, "Content", () => model.IsListening ? L.T("● 收听中 · 点击结束") : L.T("开始收听"));
        ListenBtn.Style = (Style)FindResource(model.IsListening ? "OnAirBtn" : "PrimaryBtn");
        if (model.IsListening && audioPlayer.IsPlaying) audioPlayer.Pause();
        AudioReplayBar.IsEnabled = !model.IsListening;
        FocusHistory.AllowReplay(currentAudioPath != null && !model.IsListening);
        LiveBtn.Visibility = model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        TranslateOn.IsChecked = model.Settings.TranslationOn;
        RenderThemeButton();
        RequestList();
    }

    private void RenderThemeButton()
    {
        var mode = model.Settings.Theme;
        ThemeIcon.Text = Theme.ThemeGlyph(mode);
        var tip = L.F("外观：{0}（点击切换）", Theme.ThemeLabel(mode));
        ThemeBtn.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(ThemeBtn, tip);
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        var next = AppSettings.NextTheme(model.Settings.Theme);
        model.Settings.Theme = next;
        model.SaveSettings();
        Theme.Apply(next);
    }

    /// The list and details again, soon: now if they were last drawn over a second ago, else once
    /// that second is up; when the window is minimised, as it comes back.
    private void RequestList(bool liveOnly = false)
    {
        if (libraryClosed) return;
        Followup.StoreChanged();
        listPending = true;
        if (!liveOnly) liveOnlyPending = false;
        else if (!listTimer.IsEnabled) liveOnlyPending = true;
        if (WindowState == WindowState.Minimized || listTimer.IsEnabled) return;
        var wait = listShown + listTimer.Interval - DateTime.Now;
        if (wait <= TimeSpan.Zero) RefreshList();
        else
        {
            listTimer.Interval = wait;
            listTimer.Start();
        }
    }

    internal LiveMeetingPanel? MeetingPanel => LiveHost.Content as LiveMeetingPanel;

    internal LiveMeetingPanel ShowMeetingPanel(bool ready)
    {
        Followup.Leave();
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        if (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused) SearchBox.Focus();
        var panel = MeetingPanel ?? new LiveMeetingPanel(model, this);
        LiveHost.Content = panel;
        Native.SetMeetingMode(this, true);
        LibraryBody.Visibility = Visibility.Collapsed;
        LiveHost.Visibility = Visibility.Visible;
        if (ready) panel.ShowReady();
        else panel.ShowMeeting();
        return panel;
    }

    internal void RefreshCapture()
    {
        if (libraryClosed) return;
        if (LiveHost.Visibility == Visibility.Visible) MeetingPanel?.ApplyCapturable();
        else model.ApplyCaptureSetting(this, inScope: model.IsListening);
    }

    internal void ShowLibrary()
    {
        var becameVisible = LibraryBody.Visibility != Visibility.Visible;
        if (Followup.Visibility == Visibility.Visible)
        {
            Followup.Leave();
            LibraryBody.Visibility = Visibility.Visible;
        }
        if (LiveHost.Visibility == Visibility.Visible)
        {
            Native.SetMeetingMode(this, false);
            LiveHost.Visibility = Visibility.Collapsed;
            LibraryBody.Visibility = Visibility.Visible;
            // Restore sharing only after the live content has left the screen.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, RefreshCapture);
        }
        if (becameVisible && LibraryBody.Visibility == Visibility.Visible && detailDirty)
        {
            detailDirty = false;
            RefreshSelectedDetails();
        }
    }

    private void Followup_Click(object sender, RoutedEventArgs e)
    {
        if (Followup.IsVisible) return;
        var id = LiveHost.IsVisible ? MeetingPanel?.DisplayedSessionId ?? model.LiveSessionId : ActiveId;
        ShowLibrary();
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        RecordPreview.Clear();
        LibraryBody.Visibility = Visibility.Collapsed;
        Followup.Show(this, model, source, id, id == null ? null : GroupFor(id));
    }

    internal bool OpenSavedHighlight(SavedHighlight star)
    {
        if (!model.Store.GetCoachHistory(star.Meeting).Entries.Any(e => e.Id == star.Entry.Id) ||
            !OpenSearchMeeting(star.Meeting, "")) return false;
        NotesScroll.ScrollToTop();
        if (!FocusHistory.SelectEntry(star.Entry.Id)) return false;
        var warning = OpenHighlight(star.Meeting, star.Entry, false);
        if (warning != null) model.Say(L.T(warning));
        return true;
    }

    private void Live_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowLive();

    private void Settings_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenSettings();

    private void Translate_Click(object sender, RoutedEventArgs e) => model.SetTranslation(TranslateOn.IsChecked == true);

    private void RefreshList(string? targetId = null)
    {
        listTimer.Stop();
        listTimer.Interval = TimeSpan.FromSeconds(1);
        var liveOnly = liveOnlyPending && targetId == null;
        liveOnlyPending = false;
        listPending = false;
        listShown = DateTime.Now;
        var q = SearchBox.Text.Trim();
        SearchHint.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (liveOnly && !treeDirty && treeGroups.Count > 0 && q.Length == 0 && treeQuery.Length == 0 &&
            treeScope == archiveScope && model.LiveSessionId is { } liveId &&
            model.Store.All.Count == lastSessionCount && model.Store.Snapshot(liveId) is { } liveSession)
        {
            var liveRow = treeGroups.SelectMany(g => g.Children).FirstOrDefault(r => r.Id == liveId);
            if (liveRow != null)
            {
                var mark = Mark(liveId);
                var stamp = liveSession.StartedAt.ToLocalTime();
                liveRow.Title = (mark.Favorite ? "★ " : "") + "● " + DisplayTitle(liveSession);
                liveRow.Meta = L.T("会议") + " · " + L.F("{0:MM-dd HH:mm} · {1} · {2} 句", stamp, Minutes(liveSession), liveSession.Lines.Count);
                if (LibraryBody.Visibility != Visibility.Visible)
                {
                    if (selected != null && !IsChat(selected)) detailDirty = true;
                    return;
                }
                if (selected != null && !IsChat(selected)) ShowDetail(selected);
                return;
            }
        }
        var currentCount = model.Store.All.Count;
        if (currentCount != lastSessionCount) todoBadgeDirty = true;
        if (todoBadgeDirty) RefreshTodoBadge();
        var rows = ConversationRows(q);
        treeDirty = false;
        lastSessionCount = currentCount;
        var keep = targetId ?? ActiveId;
        refreshingList = true;
        // Only counts and titles changed (a meeting running): those rows change in place. A new tree
        // would build every row again and drop the scroll position.
        RefreshMeetingTree(rows, q);
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RenderLibraryEmpty(q);
        var shown = treeGroups.SelectMany(g => g.Children).ToList();
        var row = shown.FirstOrDefault(r => r.Id == keep) ?? shown.FirstOrDefault(r => r.Id == rows.FirstOrDefault()?.Id);
        if (row == null)
        {
            LeaveMeeting();
            LeaveChat();
            RenderActions();
            refreshingList = false;
            return;
        }
        // A scope change can rebuild the tree twice before WPF creates any containers.
        // Clear the old binding too, or it can replay a second selection after navigation.
        if (targetId != null || treeGroups.Any(g => g.IsExpanded && g.Children.Contains(row)))
        {
            foreach (var other in shown)
                if (other != row && other.IsSelected) other.IsSelected = false;
            row.IsSelected = true;
        }
        refreshingList = false;
        ShowRow(row.Id);
    }

    private static string Minutes(Session s)
    {
        var m = (int)Math.Round(s.Duration.TotalMinutes);
        return m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
    }

    private void Session_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (!refreshingList && e.NewValue is SessionRow r)
        {
            UiWatch.Time("open meeting", () => ShowRow(r.Id));
        }
    }

    private void ShowDetail(string id)
    {
        detailDirty = false;
        var s = model.Store.Get(id);
        if (s == null) { Detail.Visibility = Visibility.Collapsed; return; }
        var switched = selected != id;
        FocusHistory.ShowFor(model.Store, id);
        if (switched) NotesScroll.ScrollToTop();
        if (switched && (TitleBox.IsKeyboardFocused || UserNotesBox.IsKeyboardFocused)) SearchBox.Focus();
        if (chatId != null) LeaveChat();
        if (switched) LibraryError.Visibility = Visibility.Collapsed;
        selected = id;
        RenderActions();
        Detail.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        if (!TitleBox.IsKeyboardFocused) TitleBox.Text = DisplayTitle(s);
        if (!UserNotesBox.IsKeyboardFocused) UserNotesBox.Text = s.UserNotes ?? "";
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        var starredCount = s.Lines.Count(l => l.Starred == true);
        UserNotesStarBadge.Visibility = starredCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (starredCount > 0) UiText.Set(UserNotesStarText, "Text", () => L.F("★ {0} 句已标星", starredCount));
        UserNotesSavedHint.Foreground = Theme.Grey2;
        UiText.Set(UserNotesSavedHint, "Text", () => L.T("AI 整理纪要时会优先纳入"));
        UiText.Set(MetaText, "Text", () => L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}", s.StartedAt.ToLocalTime(), Minutes(s), s.Lines.Count, (s.Id == model.LiveSessionId ? " · 正在记录" : "")) + LibraryMeta(s.Id));
        if (switched) lines.Clear();
        var displayMode = model.SpeakerDisplayFor(s);
        if (model.Store.Snapshot(id) is { } snap)
        {
            RenderAudioSection(snap);
            LineVM.Sync(lines, snap, displayMode: displayMode, canReplay: currentAudioPath != null && !model.IsListening);
            SpeechTimeline.Show(snap, lines);
            RenderSpeakers(snap);
            RenderSnapshots(snap);
            if (switched || mediaId != id) RenderMedia(id);
        }
        RenderSpeakerDisplayBox(s);
        RenderTemplateBox(s);
        TemplateBox.IsEnabled = model.Inbox?.Automation.Active(id) != true;
        var generating = model.Notes.GeneratingId == id || model.Inbox?.Automation.Active(id) == true;
        var notesErr = !generating && model.Notes.LastFailedId == id ? model.Notes.LastError : null;
        if (!generating && s.Notes == null && model.Inbox?.Automation.Status(id) == InboxAutomation.NotesState.Failed)
            notesErr ??= model.Ai.Usable ? L.T("生成纪要时发生异常，请重试") : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。");
        UiText.Set(NotesBtn, "Content", () => generating ? L.T("整理中…") : s.Notes is { IsEmpty: false } ? L.T("重新整理纪要") : L.T("生成纪要"));
        NotesBtn.IsEnabled = !generating && s.Id != model.LiveSessionId;
        ResumeBtn.Visibility = s.Id != model.LiveSessionId && !model.IsListening ? Visibility.Visible : Visibility.Collapsed;
        InsertLinesBtn.IsEnabled = s.Id != model.LiveSessionId;
        UiText.Set(NotesBtn, "ToolTip", () => generating ? L.T("AI 正在通读整场会议…") : s.Notes?.UpdatedAt is { } at ? L.F("纪要更新于 {0:M月d日 HH:mm}", at.ToLocalTime()) : "");
        var names = SpeakerLabels.Names(s);
        var builtIn = model.TemplateFor(s).BuiltIn;
        var key = string.Join("|", s.Id, L.Language, model.Ai.HasKey, generating, notesErr ?? "", glossaryRevision, builtIn, displayMode,
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            NotesCacheKey(s.Notes));
        if (key == notesKey && NotesHost.Content != null) { QueueSearch(); return; }
        notesKey = key;
        noteLocations.Clear();
        NotesHost.Content = BuildNotesContent(s, generating, notesErr, names, builtIn, displayMode);
        QueueSearch();
    }

    internal static string NotesCacheKey(MeetingNotes? notes)
    {
        if (notes == null || notes.IsEmpty) return "";
        ulong h = 14695981039346656037UL;
        void Add(long v)
        {
            unchecked
            {
                h ^= (ulong)v;
                h *= 1099511628211UL;
            }
        }
        void AddStr(string? value)
        {
            if (string.IsNullOrEmpty(value)) { Add(0); return; }
            Add(value.Length);
            foreach (var ch in value) Add(ch);
        }
        void AddItems(List<NoteItem>? list)
        {
            if (list == null) { Add(-1); return; }
            Add(list.Count);
            foreach (var item in list)
            {
                AddStr(item.Text);
                AddStr(item.Owner);
                AddStr(item.Due);
                Add(item.Done == true ? 1 : 0);
                Add(item.T.HasValue ? BitConverter.DoubleToInt64Bits(item.T.Value) : -1);
            }
        }
        Add(notes.UpdatedAt?.Ticks ?? 0);
        Add(notes.Final ? 1 : 0);
        Add(notes.Covered);
        AddStr(notes.TemplateId);
        AddStr(notes.Title);
        AddStr(notes.Summary);
        Add(notes.Topics.Count);
        foreach (var t in notes.Topics)
        {
            Add(BitConverter.DoubleToInt64Bits(t.Start));
            AddStr(t.Title);
            AddStr(t.Summary);
            Add(t.Points.Count);
            foreach (var p in t.Points) AddStr(p);
        }
        AddItems(notes.Conclusions);
        AddItems(notes.Todos);
        Add(notes.Terms.Count);
        foreach (var term in notes.Terms)
        {
            AddStr(term.Name);
            AddStr(term.Note);
            Add(term.Heard.Count);
            foreach (var heard in term.Heard) AddStr(heard);
        }
        Add(notes.Sections?.Count ?? -1);
        if (notes.Sections != null)
        {
            foreach (var sec in notes.Sections)
            {
                AddStr(sec.Key);
                AddStr(sec.Title);
                AddStr(sec.Style);
                AddItems(sec.Items);
            }
        }
        return $"{notes.UpdatedAt?.Ticks ?? 0}:{notes.Covered}:{(notes.Final ? 1 : 0)}:{h:X16}";
    }

    private UIElement BuildNotesContent(Session s, bool generating, string? notesErr,
        Dictionary<int, string> names, bool builtIn, SpeakerDisplayMode displayMode)
    {
        if (s.Notes is { IsEmpty: false } n)
        {
            var rendered = NotesRenderer.Build(n, s.StartedAt, 14, cards: true, names: names, localizeHeadings: builtIn,
                termExtra: LearnButton, displayMode: displayMode, replay: seconds => OpenAt(s.Id, seconds),
                transcriptTimes: s.Lines.Select(l => l.T).ToHashSet(), onItem: RegisterNote);
            if (!generating && string.IsNullOrEmpty(notesErr)) return rendered;

            var wrap = new StackPanel();
            wrap.Children.Add(BuildNotesStatusBanner(generating, notesErr));
            wrap.Children.Add(rendered);
            return wrap;
        }

        if (generating)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在通读整场会议，整理完整纪要…"),
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 10, 0, 8),
                Foreground = Theme.Primary,
                Background = Theme.PrimarySoft,
                BorderThickness = new Thickness(0),
            });
            stack.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Helper"),
                Margin = new Thickness(0),
                Text = L.T("较长的会议可能需要 10 ~ 40 秒，完成后会自动显示在这里。"),
            });
            return new Border { Style = (Style)FindResource("Panel"), Child = stack };
        }

        if (!string.IsNullOrEmpty(notesErr))
        {
            return BuildNotesStatusBanner(generating: false, notesErr);
        }

        var emptyStack = new StackPanel();
        emptyStack.Children.Add(UiText.Bind(new TextBlock
        {
            Style = (Style)FindResource("Helper"), FontSize = 13, Margin = new Thickness(0),
            Text = model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                   : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"),
        }, ("Text", () => model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                                          : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"))));
        if (s.Id != model.LiveSessionId)
        {
            var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var btn = new Button
            {
                Content = model.Ai.HasKey ? L.T("生成纪要") : L.T("去配置 AI 服务"),
                Style = (Style)FindResource("PrimaryBtn"),
                Padding = new Thickness(16, 6, 16, 6),
            };
            btn.Click += Generate_Click;
            actionRow.Children.Add(btn);
            emptyStack.Children.Add(actionRow);
        }
        return new Border { Style = (Style)FindResource("Panel"), Child = emptyStack };
    }

    private Border BuildNotesStatusBanner(bool generating, string? notesErr)
    {
        var stack = new StackPanel();
        if (generating)
        {
            stack.Children.Add(new TextBlock
            {
                Text = L.T("AI 正在重新整理整场会议纪要…"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
            });
            stack.Children.Add(new ProgressBar
            {
                IsIndeterminate = true,
                Height = 4,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = Theme.Primary,
                Background = Theme.PrimarySoft,
                BorderThickness = new Thickness(0),
            });
            return new Border
            {
                Background = Theme.PrimarySoft,
                BorderBrush = Theme.PrimarySoftBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 12),
                Child = stack,
            };
        }

        stack.Children.Add(new TextBlock
        {
            Text = L.T("纪要生成未完成"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.WarnText,
        });
        stack.Children.Add(new TextBlock
        {
            Text = notesErr ?? L.T("纪要这次没刷新"),
            FontSize = 12.5,
            Foreground = Theme.Ink,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var retry = new Button
        {
            Content = L.T("重试生成"),
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 5, 14, 5),
        };
        retry.Click += Generate_Click;
        actions.Children.Add(retry);
        if (model.Notes.Status is NotesEngine.State.NoKey or NotesEngine.State.InvalidKey)
        {
            var cfg = new Button
            {
                Content = L.T("检查 AI 服务设置"),
                Style = (Style)FindResource("Btn"),
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(8, 0, 0, 0),
            };
            cfg.Click += Settings_Click;
            actions.Children.Add(cfg);
        }
        stack.Children.Add(actions);
        return new Border
        {
            Background = Theme.DangerBg,
            BorderBrush = Theme.DangerBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 0, 12),
            Child = stack,
        };
    }

    private void OnNotesChanged()
    {
        todoBadgeDirty = true;
        RefreshTodoBadge();
        if (waitingNotesSessionId is { } waiting && model.Notes.GeneratingId != waiting)
        {
            waitingNotesSessionId = null;
            if (model.Notes.LastFailedId == waiting && !string.IsNullOrWhiteSpace(model.Notes.LastError))
                model.Say(model.Notes.LastError);
        }
        RefreshSelectedDetails();
    }

    private SpeakersWindow? speakersWindow;
    private AskMeetingWindow? askWindow;
    private TodoCenterWindow? todoWindow;

    private void OnTodoToggled() => Dispatcher.BeginInvoke(() =>
    {
        if (libraryClosed) return;
        todoBadgeDirty = true;
        RefreshTodoBadge();
    });

    private void Todos_Click(object sender, RoutedEventArgs e)
    {
        if (todoWindow is { IsVisible: true })
        {
            todoWindow.Activate();
            return;
        }
        var win = new TodoCenterWindow(model, id =>
        {
            if (OpenSearchMeeting(id, "")) NotesScroll.ScrollToTop();
        }) { Owner = this };
        win.TodoToggled += OnTodoToggled;
        win.Closed += (_, _) =>
        {
            win.TodoToggled -= OnTodoToggled;
            if (todoWindow == win) todoWindow = null;
        };
        todoWindow = win;
        win.Show();
    }

    private void RefreshTodoBadge()
    {
        todoBadgeDirty = false;
        var pending = TodoCenter.CountPendingUnified(model.Store, new ResearchBook(Paths.Roaming));
        TodoBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (pending > 0) TodoBadgeText.Text = pending > 99 ? "99+" : pending.ToString();
    }

    private void AskMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (askWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        askWindow?.Close();
        askWindow = new AskMeetingWindow(model, selected) { Owner = this };
        askWindow.Show();
    }

    private void RenderSpeakers(Session session)
    {
        var voices = SpeakerLabels.VoiceNumbers(session);
        SpeakersPanel.Visibility = voices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(SpeakersCount, "Text", () => L.F("发言人 · {0} 人", voices.Count));
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);
        UiText.Set(SpeakersPreview, "Text", () => string.Join(" · ", voices.OrderBy(v => v.Value).Take(3)
            .Select(v => LineVM.VoiceLabel(session, v.Key, v.Value, names.GetValueOrDefault(v.Value), mode)))
            + (voices.Count > 3 ? $"  +{voices.Count - 3}" : ""));
    }

    private void Speakers_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (speakersWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        speakersWindow?.Close();
        speakersWindow = new SpeakersWindow(model, selected) { Owner = this };
        speakersWindow.Show();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        treeDirty = true;
        if (SearchBox.IsKeyboardFocused) ShowLibrary();
        searchTimer.Stop();
        if (SearchBox.Text.Trim().Length == 0) RefreshList();
        else searchTimer.Start();
    }

    private void QueueSearch()
    {
        var revision = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (revision != searchRevision) return;
            var query = SearchBox.Text.Trim();
            var relocate = query != appliedQuery || selected != appliedSession;
            var previousIndex = searchIndex;
            if (query.Length == 0)
            {
                ClearHighlights();
                searchMatches.Clear();
                searchIndex = -1;
                appliedQuery = query;
                appliedSession = selected;
                SearchNavigation.Visibility = Visibility.Collapsed;
                return;
            }
            searchMatches.Clear();
            searchIndex = -1;
            foreach (var box in SelectableText.Descendants(NotesHost))
                foreach (var range in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, range));
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                AddHits(i, lines[i].Src, false);
                if (lines[i].DstVisibility == Visibility.Visible) AddHits(i, lines[i].Dst ?? "", true);
            }
            void AddHits(int line, string text, bool dst)
            {
                var n = 0;
                for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
                    searchMatches.Add(new SearchMatch(null, null, line, dst, n++));
            }
            highlighted = query;
            foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight(query);
            appliedQuery = query;
            appliedSession = selected;
            SearchNavigation.Visibility = Visibility.Visible;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else
            {
                searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previousIndex, 0, searchMatches.Count - 1);
                SearchCount.Text = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
            }
        }));
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        UpdateLayout();
        var (box, range) = match.Notes ? (match.Box, match.Range) : LineHit(match);
        if (box != null)
        {
            var rect = range?.Start.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward) ?? Rect.Empty;
            if (rect.IsEmpty) box.BringIntoView();
            else box.BringIntoView(rect);
        }
        SearchCount.Text = $"{searchIndex + 1} / {searchMatches.Count}";
    }

    /// A transcript hit's box and range: its line is brought into view first, which makes it.
    private (SelectableText? Box, System.Windows.Documents.TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(match.Line);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(match.Line) is not DependencyObject item) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        var ranges = box?.Highlight(highlighted);
        return (box, ranges?.ElementAtOrDefault(match.Nth));
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    /// A transcript line coming into view takes the search's highlight.
    private void LineBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not SelectableText box || box.DataContext is not LineVM) return;
        if (highlighted.Length == 0 && !box.HasHighlight) return;
        box.Highlight(highlighted);
    }

    /// A recycled virtualizing container keeps search highlights in sync with the new row.
    private void LineBox_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not SelectableText box || box.DataContext is not LineVM) return;
        if (highlighted.Length == 0 && !box.HasHighlight) return;
        box.Highlight(highlighted);
    }

    private void ClearHighlights()
    {
        highlighted = "";
        foreach (var box in searchMatches.Where(m => m.Box != null).Select(m => m.Box!).Distinct()) box.Highlight("");
        foreach (var box in SelectableText.Descendants(LinesList)) box.Highlight("");
    }

    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(-1));
    private void NextMatch_Click(object sender, RoutedEventArgs e) => UiWatch.Time("search move", () => MoveSearch(1));

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ShowLibrary();
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshList();
            e.Handled = true;
            return;
        }
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
        if (chatId != null) MoveChatHit(step);
        else MoveSearch(step);
        e.Handled = true;
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        await ((App)Application.Current).ToggleListening();
        Refresh();
    }

    private async void ResumeMeeting_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        await ResumeSessionAsync(selected);
    }

    private async Task ResumeSessionAsync(string sessionId)
    {
        if (model.IsListening) return;
        await ((App)Application.Current).ResumeMeeting(sessionId);
        Refresh();
    }

    private void InsertLines_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected == model.LiveSessionId) return;
        var snap = model.Store.Snapshot(selected);
        if (snap == null) return;
        var entries = InsertLinesWindow.Ask(this, snap, model.Settings.SpeakerDisplay);
        if (entries == null || entries.Count == 0) return;
        var added = model.Store.InsertLines(selected, entries);
        if (added > 0)
        {
            ShowDetail(selected);
            model.Say(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added));
        }
    }

    private bool fillingTemplates;
    private bool fillingSpeakerDisplay;

    private static string SpeakerDisplayLabel(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };

    private void RenderSpeakerDisplayBox(Session s)
    {
        if (SpeakerDisplayBox.IsDropDownOpen) return;
        var current = s.SpeakerDisplay?.ToString() ?? "";
        var itemsKey = (model.Settings.SpeakerDisplay, L.Language);
        var fullKey = (current, model.Settings.SpeakerDisplay, L.Language);
        if (SpeakerDisplayBox.Items.Count > 0 && speakerDisplayBoxKey == fullKey &&
            string.Equals((SpeakerDisplayBox.SelectedItem as ComboBoxItem)?.Tag as string, current, StringComparison.Ordinal))
            return;

        fillingSpeakerDisplay = true;
        if (SpeakerDisplayBox.Items.Count > 0 && speakerDisplayItemsKey == itemsKey)
        {
            var matched = SpeakerDisplayBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, current, StringComparison.Ordinal));
            SpeakerDisplayBox.SelectedItem = matched ?? SpeakerDisplayBox.Items[0];
            speakerDisplayBoxKey = fullKey;
            fillingSpeakerDisplay = false;
            return;
        }
        SpeakerDisplayBox.Items.Clear();
        var options = new (string Tag, string Text)[]
        {
            ("", L.F("跟随默认（{0}）", SpeakerDisplayLabel(model.Settings.SpeakerDisplay))),
            (nameof(SpeakerDisplayMode.Name), L.T("仅姓名")),
            (nameof(SpeakerDisplayMode.NameWithNumber), L.T("姓名（编号）")),
            (nameof(SpeakerDisplayMode.NumberOnly), L.T("仅编号（匿名）")),
        };
        foreach (var (tag, text) in options)
        {
            var item = new ComboBoxItem { Content = text, Tag = tag };
            SpeakerDisplayBox.Items.Add(item);
            if (tag == current) SpeakerDisplayBox.SelectedItem = item;
        }
        if (SpeakerDisplayBox.SelectedItem == null && SpeakerDisplayBox.Items.Count > 0) SpeakerDisplayBox.SelectedIndex = 0;
        speakerDisplayItemsKey = itemsKey;
        speakerDisplayBoxKey = fullKey;
        fillingSpeakerDisplay = false;
    }

    private void SpeakerDisplay_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingSpeakerDisplay || selected == null || SpeakerDisplayBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SpeakerDisplayMode? picked = Enum.TryParse<SpeakerDisplayMode>(tag, out var parsed) ? parsed : null;
        var s = model.Store.Get(selected);
        if (s == null || s.SpeakerDisplay == picked) return;
        model.Store.SetSpeakerDisplay(selected, picked);
        ShowDetail(selected);
    }

    /// The meeting's template: its own pick, else the default (marked so).
    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        var chosen = model.TemplateFor(s).Id;
        var templates = model.Templates;
        var keyBuilder = new System.Text.StringBuilder();
        keyBuilder.Append(L.Language).Append('|').Append(model.Settings.DefaultTemplateId);
        foreach (var t in templates)
            keyBuilder.Append('|').Append(t.Id).Append('\u001F').Append(t.BuiltIn ? '1' : '0')
                .Append('\u001F').Append(t.Name).Append('\u001F').Append(t.Description);
        var itemsKey = keyBuilder.ToString();
        if (TemplateBox.Items.Count > 0 && string.Equals(templateBoxItemsKey, itemsKey, StringComparison.Ordinal))
        {
            if (string.Equals(templateBoxSelectedId, chosen, StringComparison.Ordinal) &&
                string.Equals((TemplateBox.SelectedItem as ComboBoxItem)?.Tag as string, chosen, StringComparison.Ordinal))
                return;
            fillingTemplates = true;
            var matched = TemplateBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, chosen, StringComparison.Ordinal));
            if (matched != null) TemplateBox.SelectedItem = matched;
            templateBoxSelectedId = chosen;
            fillingTemplates = false;
            return;
        }
        fillingTemplates = true;
        TemplateBox.Items.Clear();
        foreach (var t in templates)
        {
            var item = UiText.Bind(new ComboBoxItem
            {
                Content = t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name, Tag = t.Id, ToolTip = t.BuiltIn ? L.T(t.Description) : t.Description,
            }, ("Content", () => t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : t.BuiltIn ? L.T(t.Name) : t.Name));
            TemplateBox.Items.Add(item);
            if (t.Id == chosen) TemplateBox.SelectedItem = item;
        }
        templateBoxItemsKey = itemsKey;
        templateBoxSelectedId = chosen;
        fillingTemplates = false;
    }

    /// A new template for this meeting: rewrite its notes in that shape (a live meeting picks it up
    /// at its next update).
    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not ComboBoxItem { Tag: string tid }) return;
        var s = model.Store.Get(selected);
        if (s == null || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        if (selected == model.LiveSessionId)
        {
            UiText.Set(NotesBtn, "ToolTip", () => L.T("下一次更新起按新模板整理"));
            model.Notes.UpdateNow();
            return;
        }
        if (model.Ai.HasKey && s.Lines.Count > 0)
        {
            model.Notes.Generate(selected);
            ShowDetail(selected);
            NotesScroll.ScrollToTop();
        }
    }

    private void Glossary_Click(object sender, RoutedEventArgs e) => ((App)Application.Current).OpenGlossary();

    /// Under a name or term the AI found misheard: add it to the glossary, or say it is there.
    private UIElement? LearnButton(NoteTerm t)
    {
        if (t.Heard.Count == 0 || t.Name.Trim().Length == 0) return null;
        if (model.Glossary.Knows(t.Name, t.Heard))
            return new TextBlock { Text = L.T("✓ 已在词库"), FontSize = 11, Foreground = Theme.OnAir, Margin = new Thickness(0, 4, 0, 0) };
        var b = new Button
        {
            Content = L.T("＋ 加入词库"), Style = (Style)FindResource("GhostBtn"), FontSize = 11, Padding = new Thickness(0, 2, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-2, 2, 0, 0),
            ToolTip = L.F("以后识别成「{0}」时自动改成「{1}」", string.Join("、", t.Heard), t.Name),
        };
        b.Click += (_, _) =>
        {
            model.Glossary.Learn(t.Name, t.Heard, t.Note);
            model.Say(L.F("「{0}」已加入词库", t.Name));
        };
        return b;
    }

    /// Right-click on a transcript line: copy, correct the selected word into the glossary, or edit/delete the line.
    private void Src_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not SelectableText box) return;
        var picked = box.Selection.Text.Trim();
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem
        {
            Header = usable ? L.F("改正「{0}」并加入词库…", picked) : L.T("选中认错的字，可以改正并加入词库"),
            IsEnabled = usable,
        };
        fix.Click += (_, _) => FixWord(picked);
        menu.Items.Add(fix);
        if (box.DataContext is LineVM vm && selected != null)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = L.T("编辑此句…") };
            edit.Click += (_, _) => EditLine(vm);
            menu.Items.Add(edit);
            var del = new MenuItem
            {
                Header = L.T("删除此句"),
                Foreground = Theme.Danger,
            };
            del.Click += (_, _) => DeleteLineConfirm(vm);
            menu.Items.Add(del);
        }
        box.ContextMenu = menu;
    }

    private void EditLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm }) return;
        e.Handled = true;
        EditLine(vm);
    }

    private void EditLine(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var line = s.Lines.FirstOrDefault(l => l.Id == vm.Id);
        if (line == null) return;
        if (LineEditWindow.Ask(this, vm.Who, vm.Time, line.Src, line.Dst) is not { } answer) return;
        if (answer.Deleted)
        {
            if (model.DeleteLine(id, vm.Id))
            {
                ShowDetail(id);
                model.Say(L.T("已删除该句"));
            }
            return;
        }
        if (model.UpdateLineText(id, vm.Id, answer.Src, answer.Dst))
        {
            ShowDetail(id);
            model.Say(L.T("已保存修改"));
        }
    }

    private void DeleteLineConfirm(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        if (s.Lines.All(l => l.Id != vm.Id)) return;
        if (!LineEditWindow.ConfirmDelete(this)) return;
        if (model.DeleteLine(id, vm.Id))
        {
            ShowDetail(id);
            model.Say(L.T("已删除该句"));
        }
    }

    private void FixWord(string heard)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var count = s.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
        if (TermFixWindow.Ask(this, heard, count) is not { } answer) return;
        if (answer.Text == heard)
        {
            // Written right already: keep the spelling, so sound-alikes are corrected to it.
            model.Glossary.Learn(heard, []);
            model.Say(L.F("「{0}」已加入词库", heard));
            return;
        }
        model.Glossary.Learn(answer.Text, [heard]);
        var changed = answer.Everywhere ? model.CorrectMeeting(id, heard, answer.Text) : 0;
        model.Say(changed > 0 ? L.F("已加入词库，这场会议改正了 {0} 处", changed) : L.F("「{0}」已加入词库", answer.Text));
    }

    private void Templates_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).OpenTemplates(selected is { } id ? model.TemplateFor(model.Store.Get(id)).Id : null);

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        StartGenerateNotes(selected);
    }

    private void StartGenerateNotes(string id)
    {
        if (model.Inbox?.Automation.Active(id) == true) return;
        var s = model.Store.Get(id);
        if (s == null) return;
        if (!model.Ai.HasKey)
        {
            model.Say(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            ((App)Application.Current).OpenSettings();
            return;
        }
        if (s.Lines.Count == 0)
        {
            model.Say(L.T("这场会议还没有对话内容"));
            return;
        }
        waitingNotesSessionId = id;
        NotesScroll.ScrollToTop();
        model.Notes.Generate(id);
        notesKey = null;
        ShowDetail(id);
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var items = new (string Label, string Format)[]
        {
            ("Word 文档 (.docx)", "docx"),
            ("Markdown (.md)", "md"),
            ("文本 (.txt)", "txt"),
            ("双语字幕 (.srt)", "srt-bilingual"),
            ("原文字幕 (.srt)", "srt-source"),
            ("双语字幕 (.vtt)", "vtt-bilingual"),
        };
        foreach (var (label, fmt) in items)
        {
            if (fmt == "srt-bilingual") menu.Items.Add(new Separator());
            var item = UiText.Bind(new MenuItem(), ("Header", () => L.T(label)));
            item.Click += (_, _) => ExportTo(fmt);
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void ExportTo(string format)
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        var name = string.Concat(s.DisplayTitle.Split(Path.GetInvalidFileNameChars()));
        var (extension, filter) = format switch
        {
            "docx" => (".docx", L.T("Word 文档 (.docx)")),
            "md" => (".md", "Markdown (.md)"),
            "srt-bilingual" => (".srt", L.T("双语字幕 (.srt)")),
            "srt-source" => (".srt", L.T("原文字幕 (.srt)")),
            "vtt-bilingual" => (".vtt", L.T("双语字幕 (.vtt)")),
            _ => (".txt", L.T("文本 (.txt)")),
        };
        var dlg = new SaveFileDialog { FileName = name + extension, Filter = filter + "|*" + extension, DefaultExt = extension, AddExtension = true };
        if (dlg.ShowDialog(this) != true) return;
        var temporary = dlg.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var utf8NoBom = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            switch (format)
            {
                case "docx":
                    File.WriteAllBytes(temporary, WordExport.Create(s, model.Settings.SpeakerDisplay));
                    break;
                case "srt-bilingual":
                    File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
                case "srt-source":
                    File.WriteAllText(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.SourceOnly, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
                case "vtt-bilingual":
                    File.WriteAllText(temporary, TranscriptExport.Vtt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, model.Settings.SpeakerDisplay), utf8NoBom);
                    break;
                default:
                    File.WriteAllText(temporary, TranscriptExport.Markdown(s, model.Settings.SpeakerDisplay));
                    break;
            }
            File.Move(temporary, dlg.FileName, overwrite: true);
            Native.Open(Path.GetDirectoryName(dlg.FileName)!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Debug($"export: failed {error.GetType().Name}");
            Dialog.Confirm(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"), L.T("确定"));
        }
        finally { if (File.Exists(temporary)) { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
    }

    private void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        if (!Dialog.Confirm(this, L.F("删除「{0}」？", session.DisplayTitle), L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        LibraryAction(() => model.Store.Delete(id));
        todoBadgeDirty = true;
        if (selected == id && model.Store.Get(id) == null) selected = null;
        RefreshList();
    }

    // Keep the settings row and at least two tree rows reachable even with both live and merge controls.
    private void Sidebar_SizeChanged(object sender, SizeChangedEventArgs e) =>
        SidebarTools.MaxHeight = Math.Max(100, e.NewSize.Height - 148);

    private void Title_LostFocus(object sender, RoutedEventArgs e) => SaveTitle();

    private void UserNotes_TextChanged(object sender, TextChangedEventArgs e)
    {
        UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UserNotes_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UserNotesCard.BorderBrush = Theme.Primary;
    }

    private void UserNotes_LostFocus(object sender, RoutedEventArgs e)
    {
        UserNotesCard.BorderBrush = Theme.Line;
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var next = string.IsNullOrWhiteSpace(UserNotesBox.Text) ? null : UserNotesBox.Text.Trim();
        if (string.Equals(s.UserNotes, next, StringComparison.Ordinal)) return;
        model.Store.SetUserNotes(id, next);
        UserNotesSavedHint.Foreground = Theme.OnAir;
        UserNotesSavedHint.Text = L.T("✓ 已保存");
    }

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var prevState = WindowState;
        byte[]? png;
        try
        {
            WindowState = WindowState.Minimized;
            await Task.Delay(180);
            png = ScreenSnipWindow.Capture();
        }
        finally
        {
            if (!libraryClosed)
            {
                WindowState = prevState == WindowState.Minimized ? WindowState.Normal : prevState;
                if (LiveHost.IsVisible) Native.PresentMeeting(this);
                else Activate();
            }
        }
        if (png == null) return;
        var t = s.Id == model.LiveSessionId
            ? Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds)
            : s.Lines.LastOrDefault()?.T ?? 0;
        model.AttachSnapshot(id, t, png);
        ShowDetail(id);
    }

    private static System.Windows.Media.Imaging.BitmapSource? TryDecodeImage(string path, int? decodePixelWidth = null)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            if (decodePixelWidth is { } w) bmp.DecodePixelWidth = w;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            Log.Debug($"snapshot: decode failed ({ex.GetType().Name})");
            return null;
        }
    }

    private void RenderSnapshots(Session session)
    {
        var items = session.Snapshots;
        if (items == null || items.Count == 0)
        {
            snapshotsLoadVersion++;
            snapshotsKey = null;
            snapshotsSessionId = null;
            SnapshotsStrip.Children.Clear();
            SnapshotsCard.Visibility = Visibility.Collapsed;
            return;
        }
        var ordered = items.OrderBy(x => x.T).ToList();
        var keyParts = new System.Text.StringBuilder();
        keyParts.Append(session.Id).Append('|').Append(model.Ai.HasKey ? '1' : '0').Append('|').Append(L.Language);
        foreach (var snap in ordered)
        {
            keyParts.Append('|').Append(snap.Id).Append(':').Append(snap.FileName)
                .Append(':').Append(snap.CreatedAt.Ticks)
                .Append(':').Append(snap.Caption?.Length ?? -1);
            if (!string.IsNullOrEmpty(snap.Caption)) keyParts.Append(':').Append(snap.Caption);
        }
        var nextKey = keyParts.ToString();
        if (nextKey == snapshotsKey) return;
        snapshotsKey = nextKey;

        // Avoid flashing thumbnails and delete buttons from the previous session while decoding asynchronously.
        if (!string.Equals(snapshotsSessionId, session.Id, StringComparison.Ordinal))
        {
            snapshotsSessionId = session.Id;
            SnapshotsStrip.Children.Clear();
            SnapshotsCard.Visibility = Visibility.Collapsed;
        }

        // Keep cache bounded to the active session.
        foreach (var stale in snapshotCache.Keys.Where(k => k.SessionId != session.Id).ToList())
            snapshotCache.Remove(stale);

        var version = ++snapshotsLoadVersion;
        var folder = Path.Combine(model.Store.SessionFolder(session.Id), "snapshots");
        var existingCache = new Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?>(snapshotCache);
        _ = LoadAndRenderSnapshotsAsync(version, session.Id, session.StartedAt.ToLocalTime(), model.Ai.HasKey, folder, ordered, existingCache);
    }

    private async Task LoadAndRenderSnapshotsAsync(
        int version,
        string sessionId,
        DateTime localStart,
        bool hasAiKey,
        string folder,
        List<MeetingSnapshot> ordered,
        Dictionary<(string SessionId, string SnapId, string FileName, DateTime MtimeUtc), System.Windows.Media.Imaging.BitmapSource?> existingCache)
    {
        var loaded = await Task.Run(() =>
        {
            var list = new List<(MeetingSnapshot Snap, string ImgPath, bool Exists, DateTime MtimeUtc, System.Windows.Media.Imaging.BitmapSource? Image)>(ordered.Count);
            foreach (var snap in ordered)
            {
                var imgPath = Path.Combine(folder, snap.FileName);
                var exists = File.Exists(imgPath);
                var mtime = DateTime.MinValue;
                if (exists)
                {
                    try { mtime = File.GetLastWriteTimeUtc(imgPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { exists = false; }
                }
                System.Windows.Media.Imaging.BitmapSource? bmp = null;
                if (exists)
                {
                    var cacheKey = (sessionId, snap.Id, snap.FileName, mtime);
                    if (!existingCache.TryGetValue(cacheKey, out bmp))
                        bmp = TryDecodeImage(imgPath, decodePixelWidth: 360);
                }
                list.Add((snap, imgPath, exists, mtime, bmp));
            }
            return list;
        });

        if (libraryClosed || version != snapshotsLoadVersion || selected != sessionId) return;

        SnapshotsStrip.Children.Clear();
        SnapshotsCard.Visibility = Visibility.Visible;
        SnapshotsCountText.Text = L.F("{0} 张截图", ordered.Count);

        foreach (var (snap, imgPath, exists, mtime, bmp) in loaded)
        {
            if (!exists) continue;
            snapshotCache[(sessionId, snap.Id, snap.FileName, mtime)] = bmp;

            var tile = new Border
            {
                Width = 204,
                Background = Theme.FieldBg,
                BorderBrush = Theme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 10, 0),
            };
            var stack = new StackPanel();

            var capturedPath = imgPath;
            var capturedTime = NotesPrompt.ClockAt(localStart, snap.T);
            var thumbBorder = new Border
            {
                Height = 104,
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Cursor = bmp != null ? Cursors.Hand : Cursors.Arrow,
                Background = bmp != null ? System.Windows.Media.Brushes.Black : Theme.SurfaceAlt,
                Child = bmp != null
                    ? new Image { Source = bmp, Stretch = System.Windows.Media.Stretch.UniformToFill }
                    : new TextBlock
                    {
                        Text = L.T("截图无法读取"),
                        FontSize = 11.5,
                        Foreground = Theme.Grey,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                ToolTip = bmp != null ? L.T("点击查看大图") : L.T("截图文件已损坏或暂不可读取"),
            };
            if (bmp != null)
                thumbBorder.MouseLeftButtonUp += (_, _) => ShowImageLightbox(capturedPath, capturedTime, snap.Caption);
            stack.Children.Add(thumbBorder);

            var meta = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var delBtn = new Button
            {
                Content = "×",
                Style = (Style)FindResource("GhostBtn"),
                FontSize = 12,
                Padding = new Thickness(5, 0, 5, 0),
                ToolTip = L.T("删除截图"),
            };
            var snapId = snap.Id;
            var sid = sessionId;
            delBtn.Click += (_, _) =>
            {
                model.Store.RemoveSnapshot(sid, snapId);
                ShowDetail(sid);
            };
            DockPanel.SetDock(delBtn, Dock.Right);
            meta.Children.Add(delBtn);

            if (bmp != null && string.IsNullOrWhiteSpace(snap.Caption) && hasAiKey)
            {
                var visionBtn = new Button
                {
                    Content = L.T("AI 识图"),
                    Style = (Style)FindResource("GhostBtn"),
                    FontSize = 11,
                    Foreground = Theme.Primary,
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(0, 0, 2, 0),
                };
                visionBtn.Click += async (_, _) =>
                {
                    visionBtn.IsEnabled = false;
                    visionBtn.Content = L.T("识图中…");
                    var ok = await model.DescribeSnapshotAsync(sid, snapId);
                    if (!ok) model.Say(L.T("当前模型暂不支持识图，请换用支持视觉的模型"));
                    ShowDetail(sid);
                };
                DockPanel.SetDock(visionBtn, Dock.Right);
                meta.Children.Add(visionBtn);
            }

            meta.Children.Add(new TextBlock
            {
                Text = capturedTime,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Primary,
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(meta);

            if (!string.IsNullOrWhiteSpace(snap.Caption))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = snap.Caption,
                    FontSize = 11.5,
                    Foreground = Theme.Grey,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 46,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 4, 0, 0),
                    ToolTip = snap.Caption,
                });
            }

            tile.Child = stack;
            SnapshotsStrip.Children.Add(tile);
        }
    }

    private void ShowImageLightbox(string imagePath, string clock, string? caption)
    {
        if (!File.Exists(imagePath)) return;
        var full = TryDecodeImage(imagePath);
        if (full == null)
        {
            model.Say(L.T("截图文件已损坏或暂不可读取"));
            return;
        }

        var win = new Window
        {
            Owner = this,
            Title = $"{L.T("会议截图")} · {clock}",
            Width = Math.Min(1100, SystemParameters.WorkArea.Width * 0.85),
            Height = Math.Min(760, SystemParameters.WorkArea.Height * 0.85),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x18, 0x22)),
        };
        var dock = new DockPanel();
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var capBar = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x22, 0x33)),
                Padding = new Thickness(18, 12, 18, 12),
                Child = new TextBlock
                {
                    Text = caption,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            DockPanel.SetDock(capBar, Dock.Bottom);
            dock.Children.Add(capBar);
        }
        dock.Children.Add(new Image { Source = full, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(14) });
        win.Content = dock;
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog();
    }

    private void ExpandNotes_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, text);
            UserNotesBox.Text = text ?? "";
            UserNotesPlaceholder.Visibility = string.IsNullOrEmpty(UserNotesBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            UserNotesSavedHint.Foreground = Theme.OnAir;
            UserNotesSavedHint.Text = L.T("✓ 已保存");
        }) { Owner = this }.ShowDialog();
    }

    private void RenderAudioSection(Session session)
    {
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(session.Id));
        ApplyAudioPath(path);
    }

    private void ApplyAudioPath(string? path)
    {
        if (!string.Equals(path, currentAudioPath, StringComparison.OrdinalIgnoreCase))
        {
            audioTimer.Stop();
            audioPlayer.Unload();
        }
        currentAudioPath = path;
        FocusHistory.AllowReplay(path != null && !model.IsListening);
        AudioReplayBar.IsEnabled = !model.IsListening;
        AudioReplayBar.Visibility = path != null ? Visibility.Visible : Visibility.Collapsed;
        AudioFileActions.Visibility = AudioReplayBar.Visibility;
        foreach (var line in lines) line.CanReplay = path != null;
        AudioFileMissing.Visibility = path == null && selected != model.Store.LiveId ? Visibility.Visible : Visibility.Collapsed;
        if (path != null)
        {
            audioPlayer.Load(path);
            RefreshAudioBar();
        }
    }

    private void RefreshAudioBar()
    {
        if (currentAudioPath == null || !audioPlayer.IsLoaded)
        {
            audioTimer.Stop();
            return;
        }
        AudioPlayBtn.Content = audioPlayer.IsPlaying ? "⏸" : "▶";
        var pos = audioPlayer.PositionSeconds;
        var dur = Math.Max(0.1, audioPlayer.DurationSeconds);
        AudioClockText.Text = $"{TranscriptExport.Clock(pos)} / {TranscriptExport.Clock(dur)}";
        if (!draggingAudioSlider)
        {
            AudioSlider.Maximum = dur;
            AudioSlider.Value = Math.Clamp(pos, 0, dur);
        }
        if (audioPlayer.IsPlaying && !audioTimer.IsEnabled) audioTimer.Start();
        else if (!audioPlayer.IsPlaying && audioTimer.IsEnabled) audioTimer.Stop();
    }

    internal int QuoteIndex(double seconds, string exactText, string? lineId = null)
    {
        var matches = Enumerable.Range(0, lines.Count).Where(i => lines[i].T == seconds && lines[i].Src == exactText &&
            (string.IsNullOrEmpty(lineId) || lines[i].Id == lineId)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : -1;
    }

    internal bool OpenAt(string id, double seconds, string? exactText = null, string? lineId = null)
    {
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (!double.IsFinite(seconds) || seconds < 0 || !OpenSearchMeeting(id, "") || lines.Count == 0) return false;
        var at = exactText == null ? Enumerable.Range(0, lines.Count).MinBy(i => Math.Abs(lines[i].T - seconds))
            : QuoteIndex(seconds, exactText, lineId);
        if (at < 0) return false;
        LineVM.Locate(lines, lines[at].Id);
        ShowTranscriptAt(at);
        // Even meetings whose audio has expired can take the reader to the spoken line.
        if (currentAudioPath != null) PlayEvidence(id, lines[at].T);
        return true;
    }

    private void ShowTranscriptAt(int at)
    {
        UpdateLayout();
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(at);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(at) is FrameworkElement row) row.BringIntoView();
    }

    private void PlayLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        PlayEvidence(id, vm.T);
    }

    private bool LocateTurn(string id, string lineId, double seconds)
    {
        if (selected != id || !lines.Any(l => l.Id == lineId && l.T == seconds)) return false;
        int at = LineVM.Locate(lines, lineId);
        ShowTranscriptAt(at);
        return true;
    }

    private string? OpenHighlight(string id, CoachEntry entry, bool replay)
    {
        if (replay && audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (selected != id || model.Store.Snapshot(id, freezeLines: true) is not { } session ||
            entry.Resolve(session) is not { } target)
            return "原话已删除或无法唯一定位。";
        if (!LocateTurn(id, target.Id, target.T)) return "原话已删除或无法唯一定位。";
        if (replay && TryReplay(id, target.T) is { } warning) return warning;
        return entry.MatchesQuote(target.Src) ? null : "逐字稿已修改，重点保留当时的原话。";
    }

    internal string? ReplayStoppedHighlight(string id, CoachEntry entry)
    {
        if (model.IsListening || !OpenSearchMeeting(id, "")) return "原话已删除或无法唯一定位。";
        NotesScroll.ScrollToTop();
        FocusHistory.SelectEntry(entry.Id);
        var warning = OpenHighlight(id, entry, true);
        if (warning != null) model.Say(L.T(warning));
        return warning;
    }

    private void PlayEvidence(string id, double seconds)
    {
        if (TryReplay(id, seconds) is { } warning) model.Say(L.T(warning));
    }

    private string? TryReplay(string id, double seconds)
    {
        if (selected != id || model.Store.Get(id) == null) return "原话已删除或无法唯一定位。";
        if (model.IsListening) return "收听中仅定位文字，结束后可回听。";
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path);
        if (path == null) return "本场会议未保留本地录音，可在「设置 › 会议」开启录音回听";
        if (!audioPlayer.IsLoaded) return "录音暂时无法播放，请检查文件和输出设备。";
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= audioPlayer.DurationSeconds)
            return "此处没有对应录音，已保留文字定位。";
        try
        {
            audioPlayer.PlayFrom(path, Math.Max(0, seconds - 0.3));
            RefreshAudioBar();
            return null;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: replay failed ({ex.GetType().Name})");
            audioPlayer.Unload();
            return "录音暂时无法播放，请检查文件和输出设备。";
        }
    }

    private void AudioPlay_Click(object sender, RoutedEventArgs e)
    {
        if (model.IsListening || currentAudioPath == null) return;
        if (!audioPlayer.IsLoaded) audioPlayer.Load(currentAudioPath);
        audioPlayer.Toggle();
        RefreshAudioBar();
    }

    private void AudioSlider_Down(object sender, MouseButtonEventArgs e) => draggingAudioSlider = true;

    private void AudioSlider_Up(object sender, MouseButtonEventArgs e)
    {
        draggingAudioSlider = false;
        if (audioPlayer.IsLoaded)
        {
            audioPlayer.Seek(AudioSlider.Value);
            RefreshAudioBar();
        }
    }

    private void AudioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (draggingAudioSlider && audioPlayer.IsLoaded)
            AudioClockText.Text = $"{TranscriptExport.Clock(AudioSlider.Value)} / {TranscriptExport.Clock(audioPlayer.DurationSeconds)}";
    }

    private void AudioDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        if (!Dialog.Confirm(this, L.T("删除本场本地录音？"), L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"), L.T("删除"), danger: true))
            return;
        audioTimer.Stop();
        audioPlayer.Unload();
        currentAudioPath = null;
        var folder = model.Store.SessionFolder(id);
        AudioArchive.DeleteAudioFiles(folder);
        var path = AudioArchive.FindAudioFile(folder);
        model.Store.SetHasAudio(id, path != null);
        ApplyAudioPath(path);
    }

    private void StarLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private void LineSpeaker_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || selected is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, model, id, vm, () => ShowDetail(id));
    }

    private void Title_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        SaveTitle();
        Keyboard.ClearFocus();
    }

    private void SaveTitle()
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var t = TitleBox.Text.Trim();
        if (t.Length > 0 && t != DisplayTitle(s))
        {
            model.Store.Rename(id, t);
            _ = model.TryAutoExportAsync(id, quiet: true);
        }
    }

    internal static string DisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN"
            || (!session.Title.StartsWith("会议 ") && string.IsNullOrWhiteSpace(session.Notes?.Title))) return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = System.Globalization.CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }
}
