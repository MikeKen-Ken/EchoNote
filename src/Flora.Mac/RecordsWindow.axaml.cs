using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Flora.Localization;

namespace Flora.Mac;

/// The meeting records (the Windows app's MainWindow): every meeting with its notes and bilingual
/// transcript. Rename, write the notes again, export, merge, ask, delete.
public partial class RecordsWindow : Window
{
    private readonly MacAppModel model;
    private readonly ObservableCollection<LineVM> lines = [];
    private string? selected;
    private bool refreshingList;
    private int searchRevision;
    /// A search hit: in the notes, one of their text blocks; in the transcript (whose lines are only
    /// made while in view), the line and which of its two texts.
    private sealed record SearchMatch(SelectableTextBlock? Box, int Line = -1, bool InDst = false)
    {
        public bool Notes => Box != null;
    }
    private readonly List<SearchMatch> searchMatches = [];
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    /// While a meeting runs the store changes several times a second: the list follows at most once a
    /// second, and not while minimised (the Windows app's issue #1).
    private readonly DispatcherTimer listTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime listShown;
    private bool listPending;
    /// What the notes on show were built from: unchanged, they aren't built again.
    private string? notesKey;
    private string? waitingNotesSessionId;
    private int glossaryRevision;
    private readonly MacAudioPlayer audioPlayer = new();
    private readonly DispatcherTimer audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private const int MaxThumbCacheEntries = 32;
    private readonly LinkedList<string> thumbCacheOrder = new();
    private readonly Dictionary<string, (Bitmap Bitmap, LinkedListNode<string> Node)> thumbCache = new(StringComparer.Ordinal);
    private int snapshotsRenderGen;
    private bool isClosed;
    private string? currentAudioPath;
    private double currentAudioStart;
    private bool draggingAudioSlider;
    private bool showingSaveAlert;

    internal bool IsPrivacySensitiveView => PrivacyUxPolicies.IsMacRecordsPrivacySensitive(
        model.IsListening, DetailCloseoutHost.Content != null, lines.Any(l => l.IsEditing),
        askWindow is { IsVisible: true }, speakersWindow is { IsVisible: true });

    public RecordsWindow() : this(null!) { }

    public RecordsWindow(MacAppModel model)
    {
        this.model = model;
        InitializeComponent();
        if (model == null) return;
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshList(); };
        listTimer.Tick += (_, _) => { listTimer.Stop(); RefreshList(); };
        audioTimer.Tick += (_, _) => RefreshAudioBar();
        audioPlayer.PlaybackRate = (float)AppSettings.ClampPlaybackRate(model.Settings.AudioPlaybackRate);
        UpdateAudioSpeedButton();
        audioPlayer.StateChanged += () => Dispatcher.UIThread.Post(RefreshAudioBar);
        UiText.Set(this, TitleProperty, () => L.F("{0} · 会议记录", Brand.Name));
        Icon = Icons.Window();
        Logo.Source = Icons.Mark(52, false);
        // The Aa slider at the current size from the start: a slider first shown at 0 is pulled up to
        // its minimum, and that change would be taken for the user's.
        TextSize_Click(null, new RoutedEventArgs());
        LinesList.ItemsSource = lines;
        LinesList.Tag = "";
        HookAudioSlider();
        HookShortcuts();
        L.Changed += Refresh;
        Palette.ThemeChanged += OnThemeChanged;
        ReadingScale.Instance.PropertyChanged += OnReadingScaleChanged;
        void StoreChanged() => Dispatcher.UIThread.Post(RequestList);
        void StateChanged() => Dispatcher.UIThread.Post(() => { Refresh(); RefreshSelectedDetails(); model.RefreshCaptureSetting(); });
        void GlossaryChanged() => Dispatcher.UIThread.Post(() => { glossaryRevision++; RefreshSelectedDetails(); });
        void LineVmChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(LineVM.IsEditing)) model.RefreshCaptureSetting(); }
        lines.CollectionChanged += (_, e) =>
        {
            if (e.OldItems != null) foreach (LineVM vm in e.OldItems) vm.PropertyChanged -= LineVmChanged;
            if (e.NewItems != null) foreach (LineVM vm in e.NewItems) vm.PropertyChanged += LineVmChanged;
        };
        DetailCloseoutHost.PropertyChanged += (_, e) => { if (e.Property == ContentControl.ContentProperty) model.RefreshCaptureSetting(); };
        model.FollowCaptureSetting(this, () => IsPrivacySensitiveView);
        model.Store.Changed += StoreChanged; model.StateChanged += StateChanged;
        model.NotesChanged += OnNotesChanged; model.Glossary.Changed += GlossaryChanged;
        model.SaveAlert += OnSaveAlert; model.SaveAlertCleared += OnSaveAlertCleared;
        if (model.LatestSaveAlert is { } alert) ShowSaveError(alert.Message);
        WireProactive();
        Closed += (_, _) =>
        {
            UnwireProactive();
            isClosed = true; snapshotsRenderGen++;
            searchTimer.Stop(); listTimer.Stop(); audioTimer.Stop(); audioPlayer.Dispose();
            SnapshotsStrip.Children.Clear(); ClearThumbCache();
            L.Changed -= Refresh; Palette.ThemeChanged -= OnThemeChanged;
            ReadingScale.Instance.PropertyChanged -= OnReadingScaleChanged;
            model.Store.Changed -= StoreChanged; model.StateChanged -= StateChanged;
            model.NotesChanged -= OnNotesChanged; model.Glossary.Changed -= GlossaryChanged;
            model.SaveAlert -= OnSaveAlert; model.SaveAlertCleared -= OnSaveAlertCleared;
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized && listPending) RefreshList();
        };
        Refresh();
    }

    private void OnSaveAlert(string msg, bool _) => Dispatcher.UIThread.Post(() => ShowSaveError(msg));
    private void OnSaveAlertCleared() => Dispatcher.UIThread.Post(ClearSaveError);
    private void ShowSaveError(string msg) { showingSaveAlert = true; LibraryError.Text = msg; LibraryError.IsVisible = true; }
    private void ClearSaveError() { if (!showingSaveAlert) return; showingSaveAlert = false; LibraryError.Text = ""; LibraryError.IsVisible = false; }

    private void OnReadingScaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => { if (!isClosed && selected != null) ShowDetail(selected, keepTab: true); });

    private void OnThemeChanged() => Dispatcher.UIThread.Post(() =>
    {
        RenderThemeButton();
        notesKey = null;
        if (selected != null) ShowDetail(selected, keepTab: true);
    });

    public void Refresh()
    {
        AppName.Text = Brand.Name;
        UiText.Set(ListenBtn, ContentControl.ContentProperty, () => model.IsListening ? L.T("● 收听中 · 点击结束") : L.T("开始收听"));
        ListenBtn.Classes.Set("primary", !model.IsListening);
        ListenBtn.Classes.Set("onair", model.IsListening);
        LiveBtn.IsVisible = model.IsListening;
        TranslateOn.IsChecked = model.Settings.TranslationOn;
        RenderThemeButton();
        RequestList();
    }

    private void RenderThemeButton()
    {
        var mode = model.Settings.Theme;
        ThemeIconPath.Data = Geometry.Parse(Glyphs.ThemeIcon(mode));
        var tip = L.F("外观：{0}（点击切换）", Palette.ThemeLabel(mode));
        ToolTip.SetTip(ThemeBtn, tip);
        Avalonia.Automation.AutomationProperties.SetName(ThemeBtn, tip);
    }

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        var next = AppSettings.NextTheme(model.Settings.Theme);
        model.Settings.Theme = next;
        model.Settings.Save();
        Palette.Apply(next);
    }

    /// The list and details again, soon: now if they were last drawn over a second ago, else once
    /// that second is up; when the window is minimised, as it comes back.
    private void RequestList()
    {
        listPending = true;
        if (WindowState == WindowState.Minimized || listTimer.IsEnabled) return;
        var wait = listShown + TimeSpan.FromSeconds(1) - DateTime.Now;
        if (wait <= TimeSpan.Zero) RefreshList();
        else
        {
            listTimer.Interval = wait;
            listTimer.Start();
        }
    }

    private void Live_Click(object? sender, RoutedEventArgs e) => App.Instance.ShowLive();
    private void Templates_Click(object? sender, RoutedEventArgs e) =>
        App.Instance.OpenTemplates(selected is { } id ? model.TemplateFor(model.Store.Get(id)).Id : null);
    private void Glossary_Click(object? sender, RoutedEventArgs e) => App.Instance.OpenGlossary();
    private void Settings_Click(object? sender, RoutedEventArgs e) => App.Instance.OpenSettings();

    private void Translate_Click(object? sender, RoutedEventArgs e) => model.SetTranslation(TranslateOn.IsChecked == true);

    private void RefreshList()
    {
        listTimer.Stop();
        listPending = false;
        listShown = DateTime.Now;
        RefreshTodoBadge();
        var q = (SearchBox.Text ?? "").Trim();
        var rows = model.Store.All
            .Where(InLibraryScope)
            .Where(s => SessionSearch.Matches(s, q) || (q.Length > 0 && DisplayTitle(s).Contains(q, StringComparison.OrdinalIgnoreCase)))
            .Select(s => new SessionRow(s.Id, (s.Id == model.LiveSessionId ? "● " : "") + DisplayTitle(s),
                L.F("{0:MM-dd HH:mm} · {1} · {2} 句", s.StartedAt.ToLocalTime(), Minutes(s), s.Lines.Count))
                { Archived = model.Store.IsArchived(s.Id) })
            .ToList();
        var keep = selected;
        refreshingList = true;
        // Only counts and titles changed (a meeting running): those rows change in place. A new tree
        // would build every row again and drop the scroll position.
        if (!UpdateMeetingTree(rows, q)) BuildMeetingTree(rows, q);
        EmptyText.IsVisible = rows.Count == 0;
        RenderLibraryEmpty(q);
        var shown = treeGroups.SelectMany(g => g.Children).ToList();
        var row = shown.FirstOrDefault(r => r.Id == keep) ?? shown.FirstOrDefault(r => r.Id == rows.FirstOrDefault()?.Id);
        if (row == null)
        {
            selected = null;
            lines.Clear();
            refreshingList = false;
            searchRevision++;
            ClearHighlights();
            searchMatches.Clear();
            SearchNavigation.IsVisible = false;
            Detail.IsVisible = false;
            return;
        }
        row.IsSelected = true;
        refreshingList = false;
        ShowDetail(row.Id, keepTab: true);
    }

    private static string Minutes(Session s)
    {
        var m = (int)Math.Round(s.Duration.TotalMinutes);
        return m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
    }

    private void Session_Selected(object? sender, SelectionChangedEventArgs e)
    {
        if (!refreshingList && e.AddedItems.Count > 0 && e.AddedItems[0] is SessionRow r && r.Id != selected) ShowDetail(r.Id, keepTab: false);
    }

    private async void Snip_Click(object? sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        await model.Snip(id, Hide, () =>
        {
            Show();
            Activate();
        });
        if (selected == id) ShowDetail(id, keepTab: true);
    }

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        var window = new MediaImportWindow(model);
        await window.ShowDialog(this);
        if (window.ImportedId is not { } id) return;
        Refresh();
        ShowSession(id, notes: false);
    }

    /// Opens a meeting, as from the to-do centre or the panel's 查看纪要.
    public void ShowSession(string id, bool notes)
    {
        if (model.Store.Get(id) is not { } s) return;
        if (!InLibraryScope(s))
        {
            ActiveScope.IsChecked = false;
            archiveScope = 1;
        }
        selected = id;
        SearchBox.Text = "";
        RefreshList();
        ShowTab(notes);
    }

    /// Searches at once (the snapshot's 网关), without waiting for typing to pause.
    public void SearchFor(string query)
    {
        SearchBox.Text = query;
        searchTimer.Stop();
        RefreshList();
    }

    private void ShowDetail(string id, bool keepTab)
    {
        var s = model.Store.Get(id);
        if (s == null) { Detail.IsVisible = false; return; }
        var switched = selected != id;
        if (switched && !showingSaveAlert) LibraryError.IsVisible = false;
        selected = id;
        Detail.IsVisible = true;
        EmptyText.IsVisible = false;
        if (!TitleBox.IsFocused) TitleBox.Text = DisplayTitle(s);
        if (!UserNotesBox.IsFocused) UserNotesBox.Text = s.UserNotes ?? "";
        var starred = s.Lines.Count(l => l.Starred == true);
        UserNotesStarBadge.IsVisible = starred > 0;
        if (starred > 0) UiText.Set(UserNotesStarText, TextBlock.TextProperty, () => L.F("★ {0} 句已标星", starred));
        UserNotesSavedHint.Foreground = Palette.Grey2;
        UiText.Set(UserNotesSavedHint, TextBlock.TextProperty, () => L.T("AI 整理纪要时会优先纳入"));
        UiText.Set(MetaText, TextBlock.TextProperty, () => L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}", s.StartedAt.ToLocalTime(), Minutes(s), s.Lines.Count,
            s.Id == model.LiveSessionId ? " · 正在记录" : "") + LibraryMeta(s.Id));
        ToolTip.SetTip(MetaText, MetaText.Text);
        if (switched) lines.Clear();
        var displayMode = model.SpeakerDisplayFor(s);
        if (model.Store.Snapshot(id) is { } snap)
        {
            RenderAudioSection(snap);
            LineVM.Sync(lines, snap, displayMode: displayMode, canReplay: currentAudioPath != null);
            if (snap.AudioStart > 0) foreach (var l in lines) if (l.T < snap.AudioStart) l.CanReplay = false;
            RenderSpeakers(snap);
            RenderSnapshots(snap);
        }
        RenderSpeakerDisplayBox(s);
        RenderTemplateBox(s);
        var generating = model.Notes.GeneratingId == id;
        var notesErr = !generating && model.Notes.LastFailedId == id ? model.Notes.LastError : null;
        UiText.Set(NotesBtn, ContentControl.ContentProperty, () => generating ? L.T("整理中…") : s.Notes is { IsEmpty: false } ? L.T("重新整理纪要") : L.T("生成纪要"));
        NotesBtn.IsEnabled = !generating && s.Id != model.LiveSessionId;
        ResumeBtn.IsVisible = s.Id != model.LiveSessionId && !model.IsListening;
        InsertLinesBtn.IsEnabled = s.Id != model.LiveSessionId;
        ToolTip.SetTip(NotesBtn, generating ? L.T("AI 正在通读整场会议…") : s.Notes?.UpdatedAt is { } at ? L.F("纪要更新于 {0:M月d日 HH:mm}", at.ToLocalTime()) : null);
        var names = SpeakerLabels.Names(s);
        var builtIn = model.TemplateFor(s).BuiltIn;
        var notesRevision = model.Store.GetNotesRevision(s.Id);
        var key = string.Join("|", s.Id, L.Language, model.Ai.HasKey, generating, notesErr ?? "", glossaryRevision, builtIn, displayMode, ReadingScale.BodyFontSize,
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            notesRevision, s.Notes?.IsEmpty ?? true, s.Notes?.UpdatedAt?.Ticks ?? 0L);
        if (key != notesKey || NotesHost.Content == null)
        {
            notesKey = key;
            NotesHost.Content = BuildNotesContent(s, generating, notesErr, names, builtIn, displayMode);
        }
        if (!keepTab && switched) ShowTab(s.Notes is { IsEmpty: false });
        RefreshDetailCloseoutCard(model.LatestPostMeetingBundle);
        QueueSearch();
    }

    private Control BuildNotesContent(Session s, bool generating, string? notesErr, Dictionary<int, string> names, bool builtIn, SpeakerDisplayMode displayMode)
    {
        if (s.Notes is { IsEmpty: false } n)
        {
            var rendered = TextHighlight.MakeSelectable(NotesRenderer.Build(n, s.StartedAt, ReadingScale.BodyFontSize, cards: true, names: names, localizeHeadings: builtIn,
                termExtra: LearnButton, displayMode: displayMode));
            if (!generating && string.IsNullOrEmpty(notesErr)) return rendered;
            return new StackPanel { Children = { NotesStatusBanner(generating, notesErr), rendered } };
        }
        if (generating)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = L.T("AI 正在通读整场会议，整理完整纪要…"), FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary });
            stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 10, 0, 8) });
            stack.Children.Add(new TextBlock { Classes = { "helper" }, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Text = L.T("较长的会议可能需要 10 ~ 40 秒，完成后会自动显示在这里。") });
            return new Border { Classes = { "panel" }, CornerRadius = new CornerRadius(12), Child = stack };
        }
        if (!string.IsNullOrEmpty(notesErr)) return NotesStatusBanner(false, notesErr);
        var empty = new StackPanel();
        empty.Children.Add(UiText.Bind(new TextBlock { Classes = { "helper" }, FontSize = 13, TextWrapping = TextWrapping.Wrap },
            (TextBlock.TextProperty, () => model.Ai.HasKey ? L.T("这场会议还没有纪要，点击下方或右上角「生成纪要」即可开始整理。")
                : L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。"))));
        if (s.Id != model.LiveSessionId)
        {
            var btn = new Button { Content = model.Ai.HasKey ? L.T("生成纪要") : L.T("去配置 AI 服务"), Classes = { "primary" }, Padding = new Thickness(16, 6), Margin = new Thickness(0, 12, 0, 0) };
            btn.Click += Generate_Click;
            empty.Children.Add(btn);
        }
        return new Border { Classes = { "panel" }, CornerRadius = new CornerRadius(12), Child = empty };
    }

    private Border NotesStatusBanner(bool generating, string? notesErr)
    {
        var stack = new StackPanel();
        if (generating)
        {
            stack.Children.Add(new TextBlock { Text = L.T("AI 正在重新整理整场会议纪要…"), FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary });
            stack.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new Thickness(0, 8, 0, 0) });
            return new Border
            {
                Background = Palette.PrimarySoft, BorderBrush = Palette.PrimarySoftBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10), Margin = new Thickness(0, 0, 0, 12), Child = stack,
            };
        }
        stack.Children.Add(new TextBlock { Text = L.T("纪要生成未完成"), FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Palette.WarnText });
        stack.Children.Add(new TextBlock { Text = notesErr ?? L.T("纪要这次没刷新"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var retry = new Button { Content = L.T("重试生成"), Classes = { "primary" }, Padding = new Thickness(14, 5) };
        retry.Click += Generate_Click;
        actions.Children.Add(retry);
        if (model.Notes.Status is NotesEngine.State.NoKey or NotesEngine.State.InvalidKey)
        {
            var cfg = new Button { Content = L.T("检查 AI 服务设置"), Padding = new Thickness(12, 5) };
            cfg.Click += (_, _) => App.Instance.OpenSettings(SettingsWindow.AiServices);
            actions.Children.Add(cfg);
        }
        stack.Children.Add(actions);
        return new Border
        {
            Background = Palette.DangerBg, BorderBrush = Palette.DangerBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10), Margin = new Thickness(0, 0, 0, 12), Child = stack,
        };
    }

    private void OnNotesChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (waitingNotesSessionId is { } waiting && model.Notes.GeneratingId != waiting)
        {
            waitingNotesSessionId = null;
            if (model.Notes.LastFailedId == waiting && !string.IsNullOrWhiteSpace(model.Notes.LastError)) model.Say(model.Notes.LastError);
        }
        RefreshSelectedDetails();
    });

    // MARK: Other windows

    private SpeakersWindow? speakersWindow;
    private AskMeetingWindow? askWindow;
    private TodoCenterWindow? todoWindow;

    private void Todos_Click(object? sender, RoutedEventArgs e) => OpenTodoCenter();

    internal void OpenTodoCenter()
    {
        if (todoWindow is { IsVisible: true })
        {
            todoWindow.Activate();
            return;
        }
        todoWindow = new TodoCenterWindow(model, id =>
        {
            ShowSession(id, notes: true);
            Activate();
        });
        todoWindow.Closed += (_, _) => todoWindow = null;
        todoWindow.Show(this);
    }

    private void RefreshTodoBadge()
    {
        var pending = TodoCenter.Collect(model.Store).Count(t => !t.Done);
        TodoBadge.IsVisible = pending > 0;
        if (pending > 0) TodoBadgeText.Text = pending > 99 ? "99+" : pending.ToString();
    }

    private void AskMeeting_Click(object? sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (askWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        askWindow?.Close();
        askWindow = new AskMeetingWindow(model, selected);
        askWindow.Closed += (_, _) => { askWindow = null; model.RefreshCaptureSetting(); };
        askWindow.Show(this);
        model.RefreshCaptureSetting();
    }

    private void RenderSpeakers(Session session)
    {
        var voices = SpeakerLabels.VoiceNumbers(session);
        SpeakersPanel.IsVisible = voices.Count > 0;
        UiText.Set(SpeakersCount, TextBlock.TextProperty, () => L.F("发言人 · {0} 人", voices.Count));
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);
        UiText.Set(SpeakersPreview, TextBlock.TextProperty, () => string.Join(" · ", voices.OrderBy(v => v.Value).Take(3)
            .Select(v => SpeakerLabels.Format(v.Value, names.GetValueOrDefault(v.Value), mode, num => L.F("发言人 {0}", num))))
            + (voices.Count > 3 ? $"  +{voices.Count - 3}" : ""));
    }

    private void Speakers_Click(object? sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        if (speakersWindow is { IsVisible: true } open && open.SessionId == selected)
        {
            open.Activate();
            return;
        }
        speakersWindow?.Close();
        speakersWindow = new SpeakersWindow(model, selected);
        speakersWindow.Closed += (_, _) => { speakersWindow = null; model.RefreshCaptureSetting(); };
        speakersWindow.Show(this);
        model.RefreshCaptureSetting();
    }

    // MARK: Tabs and search

    public void ShowTab(bool notes)
    {
        TabNotes.IsChecked = notes;
        TabLines.IsChecked = !notes;
        NotesScroll.IsVisible = notes;
        LinesScroll.IsVisible = !notes;
    }

    private void Tab_Checked(object? sender, RoutedEventArgs e)
    {
        if (NotesScroll == null || sender is not RadioButton { IsChecked: true }) return;
        // The tab just picked, not TabNotes' state: the other tab is unchecked only after this event.
        var notes = sender == TabNotes;
        NotesScroll.IsVisible = notes;
        LinesScroll.IsVisible = !notes;
    }

    private void Search_Changed(object? sender, TextChangedEventArgs e)
    {
        searchTimer.Stop();
        if ((SearchBox.Text ?? "").Trim().Length == 0) RefreshList();
        else searchTimer.Start();
    }

    private void QueueSearch()
    {
        var revision = ++searchRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != searchRevision) return;
            var query = (SearchBox.Text ?? "").Trim();
            var relocate = query != appliedQuery || selected != appliedSession;
            var previous = searchIndex;
            appliedQuery = query;
            appliedSession = selected;
            searchMatches.Clear();
            searchIndex = -1;
            if (query.Length == 0)
            {
                ClearHighlights();
                SearchNavigation.IsVisible = false;
                return;
            }
            foreach (var box in TextHighlight.Boxes(NotesHost))
                for (var n = TextHighlight.Apply(box, query); n > 0; n--) searchMatches.Add(new SearchMatch(box));
            // The transcript is searched in its lines' text, not in boxes: most of them aren't made.
            for (var i = 0; i < lines.Count; i++)
            {
                for (var n = TextHighlight.Count(lines[i].Src, query); n > 0; n--) searchMatches.Add(new SearchMatch(null, i, false));
                if (lines[i].HasDst) for (var n = TextHighlight.Count(lines[i].Dst, query); n > 0; n--) searchMatches.Add(new SearchMatch(null, i, true));
            }
            LinesList.Tag = query;
            SearchNavigation.IsVisible = true;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else
            {
                searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(previous, 0, searchMatches.Count - 1);
                SearchCount.Text = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
            }
        }, DispatcherPriority.Loaded);
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        ShowTab(match.Notes);
        if (match.Box is { } box) Dispatcher.UIThread.Post(() => box.BringIntoView(), DispatcherPriority.Loaded);
        else if (match.Line >= 0 && match.Line < lines.Count) Dispatcher.UIThread.Post(() => LinesList.ScrollIntoView(match.Line), DispatcherPriority.Loaded);
        SearchCount.Text = $"{searchIndex + 1} / {searchMatches.Count}";
    }

    private void ClearHighlights()
    {
        LinesList.Tag = "";
        foreach (var box in TextHighlight.Boxes(NotesHost)) TextHighlight.Apply(box, "");
    }

    private void PreviousMatch_Click(object? sender, RoutedEventArgs e) => MoveSearch(-1);
    private void NextMatch_Click(object? sender, RoutedEventArgs e) => MoveSearch(1);

    private void Search_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (searchTimer.IsEnabled)
        {
            searchTimer.Stop();
            RefreshList();
            return;
        }
        MoveSearch(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
    }

    // MARK: Meetings

    private async void Listen_Click(object? sender, RoutedEventArgs e)
    {
        if (model.IsListening)
        {
            var elapsed = model.Meeting?.IsListening == true ? model.Meeting.ElapsedSeconds : 0;
            if (elapsed > 30)
            {
                var confirmed = await Dialog.Confirm(this, L.T("结束会议") + "？",
                    $"{TranscriptExport.Clock(elapsed)} · {L.T("停止收听")}",
                    L.T("结束会议"), danger: true, defaultCancel: true);
                if (!confirmed) return;
            }
        }
        await App.Instance.ToggleListening();
        Refresh();
    }

    private async void ResumeMeeting_Click(object? sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        await ResumeSessionAsync(selected);
    }

    private async Task ResumeSessionAsync(string sessionId)
    {
        if (model.IsListening) return;
        await App.Instance.ResumeMeeting(sessionId);
        Refresh();
    }

    private async void InsertLines_Click(object? sender, RoutedEventArgs e)
    {
        if (selected is not { } id || id == model.LiveSessionId || model.Store.Snapshot(id) is not { } snap) return;
        var entries = await InsertLinesWindow.Ask(this, snap, model.Settings.SpeakerDisplay);
        if (entries is not { Count: > 0 }) return;
        var added = model.Store.InsertLines(id, entries);
        if (added == 0) return;
        ShowDetail(id, keepTab: true);
        ShowTab(false);
        model.Say(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added));
    }

    private bool fillingTemplates;
    private bool fillingSpeakerDisplay;

    private sealed record Choice(string Tag, string Label, string? Tip = null)
    {
        public override string ToString() => Label;
    }

    private static string SpeakerDisplayLabel(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };

    private void RenderSpeakerDisplayBox(Session s)
    {
        if (SpeakerDisplayBox.IsDropDownOpen) return;
        fillingSpeakerDisplay = true;
        var current = s.SpeakerDisplay?.ToString() ?? "";
        List<Choice> options =
        [
            new("", L.F("跟随默认（{0}）", SpeakerDisplayLabel(model.Settings.SpeakerDisplay))),
            new(nameof(SpeakerDisplayMode.Name), L.T("仅姓名")),
            new(nameof(SpeakerDisplayMode.NameWithNumber), L.T("姓名（编号）")),
            new(nameof(SpeakerDisplayMode.NumberOnly), L.T("仅编号（匿名）")),
        ];
        SpeakerDisplayBox.ItemsSource = options;
        SpeakerDisplayBox.SelectedItem = options.FirstOrDefault(o => o.Tag == current) ?? options[0];
        fillingSpeakerDisplay = false;
    }

    private void SpeakerDisplay_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (fillingSpeakerDisplay || selected == null || SpeakerDisplayBox.SelectedItem is not Choice { Tag: var tag }) return;
        SpeakerDisplayMode? picked = Enum.TryParse<SpeakerDisplayMode>(tag, out var parsed) ? parsed : null;
        var s = model.Store.Get(selected);
        if (s == null || s.SpeakerDisplay == picked) return;
        model.Store.SetSpeakerDisplay(selected, picked);
        ShowDetail(selected, keepTab: true);
    }

    /// The meeting's template: its own pick, else the default (marked so).
    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        fillingTemplates = true;
        var chosen = model.TemplateFor(s).Id;
        var items = model.Templates.Select(t =>
        {
            var name = t.BuiltIn ? L.T(t.Name) : t.Name;
            return new Choice(t.Id, t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", name) : name, t.BuiltIn ? L.T(t.Description) : t.Description);
        }).ToList();
        TemplateBox.ItemsSource = items;
        TemplateBox.SelectedItem = items.FirstOrDefault(i => i.Tag == chosen);
        ToolTip.SetTip(TemplateBox, (TemplateBox.SelectedItem as Choice)?.Tip ?? L.T("这场会议的纪要模板：换了就按新模板重新整理"));
        fillingTemplates = false;
    }

    /// A new template for this meeting: rewrite its notes in that shape (a live meeting picks it up
    /// at its next update).
    private void Template_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not Choice { Tag: var tid }) return;
        var s = model.Store.Get(selected);
        if (s == null || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        if (selected == model.LiveSessionId)
        {
            ToolTip.SetTip(NotesBtn, L.T("下一次更新起按新模板整理"));
            model.Notes.UpdateNow();
            return;
        }
        if (model.Ai.HasKey && s.Lines.Count > 0)
        {
            model.Notes.Generate(selected);
            ShowDetail(selected, keepTab: true);
            ShowTab(true);
        }
    }

    /// Under a name or term the AI found misheard: add it to the glossary, or say it is there.
    private Control? LearnButton(NoteTerm t)
    {
        if (t.Heard.Count == 0 || t.Name.Trim().Length == 0) return null;
        if (model.Glossary.Knows(t.Name, t.Heard))
            return new TextBlock { Text = L.T("✓ 已在词库"), FontSize = 11, Foreground = Palette.OnAir, Margin = new Thickness(0, 4, 0, 0) };
        var b = new Button
        {
            Content = L.T("＋ 加入词库"), Classes = { "ghost" }, FontSize = 11, Padding = new Thickness(2, 2), HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(-2, 2, 0, 0),
        };
        ToolTip.SetTip(b, L.F("以后识别成「{0}」时自动改成「{1}」", string.Join("、", t.Heard), t.Name));
        b.Click += (_, _) =>
        {
            model.Glossary.Learn(t.Name, t.Heard, t.Note);
            model.Say(L.F("「{0}」已加入词库", t.Name));
        };
        return b;
    }

    // MARK: Transcript lines

    /// Right-click on a transcript line: copy, correct the selected word into the glossary, or edit/delete the line.
    private void Src_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not SelectableText box) return;
        e.Handled = true;
        var picked = (box.SelectedText ?? "").Trim();
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = L.T("复制"), IsEnabled = picked.Length > 0 };
        copy.Click += (_, _) => box.Copy();
        menu.Items.Add(copy);
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem { Header = usable ? L.F("改正「{0}」并加入词库…", picked) : L.T("选中认错的字，可以改正并加入词库"), IsEnabled = usable };
        fix.Click += (_, _) => FixWord(picked);
        menu.Items.Add(fix);
        if (box.DataContext is LineVM vm && selected != null)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = L.T("编辑此句…") };
            edit.Click += (_, _) => EditLine(vm);
            menu.Items.Add(edit);
            var del = new MenuItem { Header = L.T("删除此句"), Foreground = Palette.Danger };
            del.Click += (_, _) => DeleteLineConfirm(vm);
            menu.Items.Add(del);
        }
        menu.Open(box);
    }

    private void EditLine_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || sender is not Control { DataContext: LineVM vm }) return;
        e.Handled = true;
        EditLine(vm);
    }

    private void EditLine(LineVM vm) => BeginInlineEdit(vm);

    private async void DeleteLineConfirm(LineVM vm) => await DeleteLineConfirmAsync(vm);

    private async void FixWord(string heard)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var count = s.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
        if (await TermFixWindow.Ask(this, heard, count) is not { } answer) return;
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

    private void StarLine_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || sender is not Control { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
    }

    private void LineSpeaker_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || sender is not Control { DataContext: LineVM vm } chip || selected is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, this, model, id, vm, () => ShowDetail(id, keepTab: true));
    }

    // MARK: Notes

    private void Generate_Click(object? sender, RoutedEventArgs e)
    {
        if (selected != null) StartGenerateNotes(selected);
    }

    private void StartGenerateNotes(string id)
    {
        var s = model.Store.Get(id);
        if (s == null) return;
        if (!model.Ai.HasKey)
        {
            model.Say(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            App.Instance.OpenSettings(SettingsWindow.AiServices);
            return;
        }
        if (s.Lines.Count == 0)
        {
            model.Say(L.T("这场会议还没有对话内容"));
            return;
        }
        waitingNotesSessionId = id;
        ShowTab(true);
        model.Notes.Generate(id);
        notesKey = null;
        ShowDetail(id, keepTab: true);
    }

    private void Export_Click(object? sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        var copyMd = new MenuItem { Header = MacL10n.T("一键复制 Markdown 纪要") };
        copyMd.Click += (_, _) => _ = CopyMarkdownSummaryAsync();
        menu.Items.Add(copyMd);
        menu.Items.Add(new Separator());
        (string Label, string Format)[] items =
        [
            ("Word 文档 (.docx)", "docx"), ("Markdown (.md)", "md"), ("文本 (.txt)", "txt"),
            ("双语字幕 (.srt)", "srt-bilingual"), ("原文字幕 (.srt)", "srt-source"), ("双语字幕 (.vtt)", "vtt-bilingual"),
        ];
        foreach (var (label, fmt) in items)
        {
            if (fmt == "srt-bilingual") menu.Items.Add(new Separator());
            var item = new MenuItem { Header = L.T(label) };
            item.Click += (_, _) => _ = ExportTo(fmt);
            menu.Items.Add(item);
        }
        menu.Open(button);
    }

    private async Task ExportTo(string format)
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        var name = string.Concat(s.DisplayTitle.Split(Path.GetInvalidFileNameChars().Append(':').ToArray()));
        var (extension, label) = format switch
        {
            "docx" => ("docx", L.T("Word 文档 (.docx)")),
            "md" => ("md", "Markdown (.md)"),
            "srt-bilingual" => ("srt", L.T("双语字幕 (.srt)")),
            "srt-source" => ("srt", L.T("原文字幕 (.srt)")),
            "vtt-bilingual" => ("vtt", L.T("双语字幕 (.vtt)")),
            _ => ("txt", L.T("文本 (.txt)")),
        };
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = name + "." + extension, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(label) { Patterns = ["*." + extension] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var display = model.Settings.SpeakerDisplay;
            switch (format)
            {
                case "docx":
                    var docxBytes = await Task.Run(() => WordExport.Create(s, display));
                    await File.WriteAllBytesAsync(temporary, docxBytes);
                    break;
                case "srt-bilingual": await File.WriteAllTextAsync(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, display), utf8); break;
                case "srt-source": await File.WriteAllTextAsync(temporary, TranscriptExport.Srt(s, TranscriptExport.SubtitleTrack.SourceOnly, includeSpeaker: false, display), utf8); break;
                case "vtt-bilingual": await File.WriteAllTextAsync(temporary, TranscriptExport.Vtt(s, TranscriptExport.SubtitleTrack.Bilingual, includeSpeaker: false, display), utf8); break;
                default: await File.WriteAllTextAsync(temporary, TranscriptExport.Markdown(s, display)); break;
            }
            File.Move(temporary, path, overwrite: true);
            MacWindows.Reveal(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Debug($"export: failed {error.GetType().Name}");
            await Dialog.Tell(this, L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。"));
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async void DeleteSession(string id)
    {
        if (id == model.Store.LiveId || model.Store.Get(id) is not { } session) return;
        if (!await Dialog.Confirm(this, L.F("删除「{0}」？", session.DisplayTitle), L.T("逐字稿和纪要会一起删掉，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        LibraryAction(() => model.Store.Delete(id));
        if (selected == id && model.Store.Get(id) == null) selected = null;
        RefreshList();
    }

    private void HeaderToolbar_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (NotesTools == null) return;
        var compact = e.NewSize.Width < 780;
        Grid.SetRow(NotesTools, compact ? 1 : 0);
        Grid.SetColumn(NotesTools, compact ? 0 : 1);
        Grid.SetColumnSpan(NotesTools, compact ? 2 : 1);
        NotesTools.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        NotesTools.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void UserNotes_GotFocus(object? sender, FocusChangedEventArgs e) => UserNotesCard.BorderBrush = Palette.Primary;

    private void UserNotes_LostFocus(object? sender, FocusChangedEventArgs e)
    {
        UserNotesCard.BorderBrush = Palette.Line;
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var next = string.IsNullOrWhiteSpace(UserNotesBox.Text) ? null : UserNotesBox.Text.Trim();
        if (string.Equals(s.UserNotes, next, StringComparison.Ordinal)) return;
        model.Store.SetUserNotes(id, next);
        UserNotesSavedHint.Foreground = Palette.OnAir;
        UiText.Set(UserNotesSavedHint, TextBlock.TextProperty, () => L.T("✓ 已保存"));
    }

    private async void ExpandNotes_Click(object? sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var scratchpad = new ScratchpadWindow(s, text =>
        {
            model.Store.SetUserNotes(id, string.IsNullOrWhiteSpace(text) ? null : text);
            UserNotesBox.Text = text;
            UserNotesSavedHint.Foreground = Palette.OnAir;
            UiText.Set(UserNotesSavedHint, TextBlock.TextProperty, () => L.T("✓ 已保存"));
        }, model);
        await scratchpad.ShowDialog(this);
    }

    private void RenderSnapshots(Session session)
    {
        var gen = ++snapshotsRenderGen;
        SnapshotsStrip.Children.Clear();
        var items = session.Snapshots;
        SnapshotsCard.IsVisible = items is { Count: > 0 };
        if (items is not { Count: > 0 }) return;
        SnapshotsCountText.Text = L.F("{0} 张截图", items.Count);
        var folder = Path.Combine(model.Store.SessionFolder(session.Id), "snapshots");
        var start = session.StartedAt.ToLocalTime();
        var ordered = items.OrderBy(x => x.T).ToList();
        var toDecode = new List<(string ImgPath, string CacheKey, Image Target)>();
        foreach (var snap in ordered)
        {
            var imgPath = Path.Combine(folder, snap.FileName);
            var clock = NotesPrompt.ClockAt(start, snap.T);
            var imgControl = new Image { Stretch = Stretch.UniformToFill };
            var cacheKey = GetThumbCacheKey(imgPath);
            if (cacheKey != null && TryGetCachedThumb(cacheKey, out var cached))
            {
                imgControl.Source = cached;
            }
            else if (cacheKey != null)
            {
                toDecode.Add((imgPath, cacheKey, imgControl));
            }
            var image = new Border
            {
                Height = 104, CornerRadius = new CornerRadius(8), ClipToBounds = true, Background = Palette.SurfaceAlt, Cursor = new Cursor(StandardCursorType.Hand),
                Child = imgControl,
            };
            ToolTip.SetTip(image, L.T("点击查看大图"));
            var caption = snap.Caption;
            image.PointerReleased += (_, _) => ShowImage(imgPath, clock, caption);
            var meta = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            var del = new Button { Content = "×", Classes = { "ghost", "muted" }, FontSize = 12, Padding = new Thickness(5, 0) };
            ToolTip.SetTip(del, L.T("删除截图"));
            var snapId = snap.Id;
            var sid = session.Id;
            del.Click += (_, _) =>
            {
                model.Store.RemoveSnapshot(sid, snapId);
                ShowDetail(sid, keepTab: true);
            };
            DockPanel.SetDock(del, Dock.Right);
            meta.Children.Add(del);
            if (string.IsNullOrWhiteSpace(snap.Caption) && model.Ai.HasKey)
            {
                var vision = new Button { Content = L.T("AI 识图"), Classes = { "ghost" }, FontSize = 11, Padding = new Thickness(6, 0), Margin = new Thickness(0, 0, 2, 0) };
                vision.Click += async (_, _) =>
                {
                    vision.IsEnabled = false;
                    vision.Content = L.T("识图中…");
                    if (!await model.DescribeSnapshotAsync(sid, snapId)) model.Say(L.T("当前模型暂不支持识图，请换用支持视觉的模型"));
                    ShowDetail(sid, keepTab: true);
                };
                DockPanel.SetDock(vision, Dock.Right);
                meta.Children.Add(vision);
            }
            meta.Children.Add(new TextBlock { Text = clock, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center });
            var stack = new StackPanel { Children = { image, meta } };
            if (!string.IsNullOrWhiteSpace(snap.Caption))
            {
                var cap = new TextBlock { Text = snap.Caption, FontSize = 11.5, Foreground = Palette.Grey, TextWrapping = TextWrapping.Wrap, MaxHeight = 46, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
                ToolTip.SetTip(cap, snap.Caption);
                stack.Children.Add(cap);
            }
            SnapshotsStrip.Children.Add(new Border
            {
                Width = 204, Background = Palette.FieldBg, BorderBrush = Palette.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Margin = new Thickness(0, 0, 10, 0), Child = stack,
            });
        }

        if (toDecode.Count == 0) return;
        var targetSessionId = session.Id;
        _ = Task.Run(() =>
        {
            foreach (var (imgPath, cacheKey, imgControl) in toDecode)
            {
                if (gen != Volatile.Read(ref snapshotsRenderGen) || isClosed) break;
                Bitmap? decoded = null;
                try
                {
                    using var stream = File.OpenRead(imgPath);
                    decoded = Bitmap.DecodeToWidth(stream, 360);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    Log.Debug($"snapshot: thumbnail failed {ex.GetType().Name}");
                    continue;
                }
                var bmp = decoded;
                Dispatcher.UIThread.Post(() =>
                {
                    if (isClosed || gen != snapshotsRenderGen || selected != targetSessionId)
                    {
                        bmp.Dispose();
                        return;
                    }
                    PutCachedThumb(cacheKey, bmp);
                    imgControl.Source = bmp;
                });
            }
        });
    }

    private static string? GetThumbCacheKey(string imgPath)
    {
        try { var info = new FileInfo(imgPath); return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private bool TryGetCachedThumb(string key, out Bitmap bitmap)
    {
        if (thumbCache.TryGetValue(key, out var entry))
        {
            thumbCacheOrder.Remove(entry.Node);
            thumbCacheOrder.AddLast(entry.Node);
            bitmap = entry.Bitmap;
            return true;
        }
        bitmap = null!;
        return false;
    }

    private void PutCachedThumb(string key, Bitmap bitmap)
    {
        if (thumbCache.TryGetValue(key, out var existing))
        {
            thumbCacheOrder.Remove(existing.Node); thumbCacheOrder.AddLast(existing.Node);
            if (!ReferenceEquals(existing.Bitmap, bitmap)) { var old = existing.Bitmap; thumbCache[key] = (bitmap, existing.Node); Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background); }
            return;
        }
        var node = thumbCacheOrder.AddLast(key);
        thumbCache[key] = (bitmap, node);
        while (thumbCache.Count > MaxThumbCacheEntries && thumbCacheOrder.First is { } oldest)
        {
            thumbCacheOrder.RemoveFirst();
            if (thumbCache.Remove(oldest.Value, out var evicted)) { var toDispose = evicted.Bitmap; Dispatcher.UIThread.Post(toDispose.Dispose, DispatcherPriority.Background); }
        }
    }

    private void ClearThumbCache() { foreach (var entry in thumbCache.Values) entry.Bitmap.Dispose(); thumbCache.Clear(); thumbCacheOrder.Clear(); }

    private void ShowImage(string path, string clock, string? caption)
    {
        if (!File.Exists(path)) return;
        Bitmap full;
        try { full = new Bitmap(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return; }
        var dock = new DockPanel();
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var bar = new Border { Background = Palette.SnapshotCaptionBg, Padding = new Thickness(18, 12), Child = new SelectableTextBlock { Text = caption, Foreground = Palette.OnPrimaryText, FontSize = 13, TextWrapping = TextWrapping.Wrap } };
            DockPanel.SetDock(bar, Dock.Bottom);
            dock.Children.Add(bar);
        }
        dock.Children.Add(new Image { Source = full, Stretch = Stretch.Uniform, Margin = new Thickness(14) });
        var screen = (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea.Size.ToSize(Scaling(this)) ?? new Size(1400, 900);
        var win = new Window
        {
            Title = $"{L.T("会议截图")} · {clock}", Width = Math.Min(1100, screen.Width * 0.85), Height = Math.Min(760, screen.Height * 0.85),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Palette.SnapshotBackdrop, Content = dock, Icon = Icons.Window(),
        };
        win.Closed += (_, _) => full.Dispose();
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
        win.ShowDialog(this);
    }

    private static double Scaling(Window w) => (w.Screens.ScreenFromWindow(w) ?? w.Screens.Primary)?.Scaling ?? 1;

    // MARK: Replay

    private void RenderAudioSection(Session session) { currentAudioStart = session.AudioStart; ApplyAudioFiles(AudioArchive.FindAudioFiles(model.Store.SessionFolder(session.Id))); }

    private void ApplyAudioPath(string? path) =>
        ApplyAudioFiles(path == null ? [] : (Path.GetDirectoryName(path) is { } dir ? AudioArchive.FindAudioFiles(dir) : [path]));

    private void UpdateAudioFileMissingUi(bool show)
    {
        AudioFileMissing.IsVisible = show;
        var keep = model.Settings.KeepAudio;
        EnableKeepAudioBtn.IsVisible = !keep;
        AudioFileMissingText.Text = keep ? L.T("本场会议未保留本地录音") : L.T("本场会议未保留本地录音，可在「设置 › 会议」开启录音回听");
    }

    private void EnableKeepAudio_Click(object? sender, RoutedEventArgs e)
    {
        model.Settings.KeepAudio = true; model.Settings.Save();
        UpdateAudioFileMissingUi(AudioFileMissing.IsVisible);
    }

    private void ApplyAudioFiles(IReadOnlyList<string> files)
    {
        var path = files.FirstOrDefault();
        if (!string.Equals(path, currentAudioPath, StringComparison.Ordinal)) { audioTimer.Stop(); audioPlayer.Unload(); }
        currentAudioPath = path;
        AudioReplayBar.IsVisible = AudioFileActions.IsVisible = path != null;
        foreach (var line in lines) line.CanReplay = path != null && line.T >= currentAudioStart;
        UpdateAudioFileMissingUi(path == null && selected != model.Store.LiveId);
        if (path == null) return;
        if (files.Count > 1) audioPlayer.LoadPlaylist(files); else audioPlayer.Load(path);
        RefreshAudioBar();
    }

    private static string FormatPlaybackRate(float rate) =>
        MathF.Abs(rate - MathF.Round(rate)) < 0.01f
            ? $"{MathF.Round(rate).ToString("0", System.Globalization.CultureInfo.InvariantCulture)}x"
            : $"{rate.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}x";

    private void UpdateAudioSpeedButton()
    {
        if (AudioSpeedBtn == null) return;
        var label = FormatPlaybackRate(audioPlayer.PlaybackRate);
        if (!string.Equals(AudioSpeedBtn.Content as string, label, StringComparison.Ordinal)) AudioSpeedBtn.Content = label;
    }

    private void AudioSpeed_Click(object? sender, RoutedEventArgs e)
    {
        var speeds = MacAudioPlayer.SupportedSpeeds;
        if (speeds.Length == 0) return;
        var current = audioPlayer.PlaybackRate;
        var idx = Array.FindIndex(speeds, s => Math.Abs(s - current) < 0.02f);
        var next = idx >= 0 ? speeds[(idx + 1) % speeds.Length] : 1.0f;
        audioPlayer.PlaybackRate = next;
        model.Settings.AudioPlaybackRate = AppSettings.ClampPlaybackRate(next);
        model.Settings.Save();
        UpdateAudioSpeedButton();
    }

    private void RefreshAudioBar()
    {
        UpdateAudioSpeedButton();
        if (currentAudioPath == null || !audioPlayer.IsLoaded) { audioTimer.Stop(); return; }
        var playing = audioPlayer.IsPlaying;
        AudioPlayBtn.Content = Glyphs.Icon(playing ? Glyphs.Pause : Glyphs.Play, 11, 1.5);
        var pos = audioPlayer.PositionSeconds;
        var dur = Math.Max(0.1, audioPlayer.DurationSeconds);
        if (!draggingAudioSlider)
        {
            AudioClockText.Text = $"{TranscriptExport.Clock(pos)} / {TranscriptExport.Clock(dur)}";
            AudioSlider.Maximum = dur;
            AudioSlider.Value = Math.Clamp(pos, 0, dur);
        }
        if (playing && !audioTimer.IsEnabled) audioTimer.Start();
        else if (!playing && audioTimer.IsEnabled) audioTimer.Stop();
    }

    private void HookAudioSlider()
    {
        AudioSlider.AddHandler(PointerPressedEvent, (_, _) => draggingAudioSlider = true, RoutingStrategies.Tunnel, handledEventsToo: true);
        AudioSlider.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            draggingAudioSlider = false;
            if (!audioPlayer.IsLoaded) return;
            audioPlayer.Seek(AudioSlider.Value);
            RefreshAudioBar();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        AudioSlider.ValueChanged += (_, _) =>
        {
            if (draggingAudioSlider && audioPlayer.IsLoaded)
                AudioClockText.Text = $"{TranscriptExport.Clock(AudioSlider.Value)} / {TranscriptExport.Clock(audioPlayer.DurationSeconds)}";
        };
    }

    private void PlayLine_Click(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || sender is not Control { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        var files = AudioArchive.FindAudioFiles(model.Store.SessionFolder(id));
        ApplyAudioFiles(files);
        if (files.Count == 0) { model.Say(L.T("本场会议未保留本地录音，可在「设置 › 会议」开启录音回听")); return; }
        var audioPos = vm.T - currentAudioStart;
        if (audioPos < 0) { model.Say(L.T("此处没有对应录音，已保留文字定位。")); return; }
        if (!model.IsListening && audioPlayer.DurationSeconds > 0 && audioPos >= audioPlayer.DurationSeconds) { model.Say(L.T("这句在录音结束之后，没有对应录音")); return; }
        audioPlayer.PlayFrom(files, Math.Max(0, audioPos - 0.3)); RefreshAudioBar();
    }

    private void AudioPlay_Click(object? sender, RoutedEventArgs e)
    {
        if (currentAudioPath == null) return;
        if (!audioPlayer.IsLoaded && selected is { } id)
        {
            var files = AudioArchive.FindAudioFiles(model.Store.SessionFolder(id));
            if (files.Count > 1) audioPlayer.LoadPlaylist(files); else if (files.Count == 1) audioPlayer.Load(files[0]);
        }
        audioPlayer.Toggle();
        RefreshAudioBar();
    }

    private async void AudioDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        if (!await Dialog.Confirm(this, L.T("删除本场本地录音？"), L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"), L.T("删除"), danger: true)) return;
        audioTimer.Stop();
        audioPlayer.Unload();
        currentAudioPath = null;
        var folder = model.Store.SessionFolder(id);
        AudioArchive.DeleteAudioFiles(folder);
        var path = AudioArchive.FindAudioFile(folder);
        model.Store.SetHasAudio(id, path != null);
        ApplyAudioPath(path);
    }

    private void OpenRecording_Click(object? sender, RoutedEventArgs e) => LaunchRecording(reveal: false);
    private void RevealRecording_Click(object? sender, RoutedEventArgs e) => LaunchRecording(reveal: true);

    private async void LaunchRecording(bool reveal)
    {
        if (selected is not { } id) return;
        // The file may have been moved or removed since this meeting was shown.
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path);
        if (path == null) return;
        if (!await MacWindows.TryOpen(path, reveal)) model.Say(L.T("无法打开本机录音，请检查文件和系统的默认播放器。"));
    }

    // MARK: Title

    private void Title_LostFocus(object? sender, RoutedEventArgs e) => SaveTitle();

    private void Title_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SaveTitle();
        Focus();
    }

    private void SaveTitle()
    {
        if (selected == null || model.Store.Get(selected) is not { } s) return;
        var t = (TitleBox.Text ?? "").Trim();
        if (t.Length > 0 && t != DisplayTitle(s)) model.Store.Rename(selected, t);
    }

    private static string DisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN") return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = System.Globalization.CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }
}
