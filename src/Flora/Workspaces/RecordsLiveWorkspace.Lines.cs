using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Flora.Localization;

namespace Flora.App.Workspaces;

public partial class RecordsLiveWorkspace
{
    private int searchRevision;
    private string highlighted = "";
    private int searchIndex = -1;
    private string appliedQuery = "";
    private string? appliedSession;
    private bool lineFilterStarredOnly;
    private string? lineFilterSpeaker;
    private string? lineSpeakerFilterKey;
    private bool fillingLineSpeakerFilter;
    private bool fillingTemplates;
    private bool fillingSpeakerDisplay;
    private LineVM? editingLine;
    private bool editingLineNeedsInitialFocus;

    private bool IsLineFilterActive => lineFilterStarredOnly || !string.IsNullOrEmpty(lineFilterSpeaker);
    internal bool HasOpenInlineEdit => editingLine != null;
    internal bool IsInMeetingSearchOpen => InMeetingSearchBar.Visibility == Visibility.Visible;
    internal bool IsTextSizePopupOpen => TextSizePopup.IsOpen;
    internal void CloseTextSizePopup() => TextSizePopup.IsOpen = false;
    internal bool IsEditingTitleOrNotes => TitleBox.IsKeyboardFocusWithin || UserNotesBox.IsKeyboardFocusWithin;
    internal void RestoreTitleOnEscape() { if (selected is { } sid && model.Store.Get(sid) is { } s) TitleBox.Text = MainWindow.DisplayTitle(s); Keyboard.ClearFocus(); }
    internal void FocusTitleForRename() { if (Detail.IsVisible && selected != null) { TitleBox.Focus(); TitleBox.SelectAll(); } }

    private static string SpeakerFilterKey(LineVM vm) => vm.IsMe ? "me" : vm.Voice is { } v ? $"v:{v}" : $"who:{vm.Who}";

    private bool FilterTranscriptLine(object item)
    {
        if (item is not LineVM vm) return false;
        if (lineFilterStarredOnly && !vm.Starred) return false;
        if (!string.IsNullOrEmpty(lineFilterSpeaker) && !string.Equals(SpeakerFilterKey(vm), lineFilterSpeaker, StringComparison.Ordinal)) return false;
        return true;
    }

    private void RenderLineSpeakerFilter()
    {
        if (LineSpeakerFilterBox == null || LineSpeakerFilterBox.IsDropDownOpen) return;
        var speakers = new List<(string Key, string Label)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vm in lines) { var k = SpeakerFilterKey(vm); if (seen.Add(k)) speakers.Add((k, vm.Who)); }
        var cleared = !string.IsNullOrEmpty(lineFilterSpeaker) && !seen.Contains(lineFilterSpeaker);
        if (cleared) lineFilterSpeaker = null;
        var key = $"{L.Language}|{lineFilterSpeaker}|{string.Join("|", speakers.Select(x => x.Key + ":" + x.Label))}";
        if (LineSpeakerFilterBox.Items.Count > 0 && string.Equals(lineSpeakerFilterKey, key, StringComparison.Ordinal)) return;

        fillingLineSpeakerFilter = true;
        LineSpeakerFilterBox.Items.Clear();
        var allItem = new ComboBoxItem { Content = L.T("全部发言人"), Tag = "" };
        LineSpeakerFilterBox.Items.Add(allItem);
        ComboBoxItem? matched = null;
        foreach (var (k, lbl) in speakers)
        {
            var item = new ComboBoxItem { Content = lbl, Tag = k, ToolTip = lbl };
            LineSpeakerFilterBox.Items.Add(item);
            if (string.Equals(k, lineFilterSpeaker, StringComparison.Ordinal)) matched = item;
        }
        LineSpeakerFilterBox.SelectedItem = matched ?? allItem;
        lineSpeakerFilterKey = key;
        fillingLineSpeakerFilter = false;
        if (cleared) linesView.Refresh();
    }

    private void UpdateLinesToolbarSummary()
    {
        if (LinesToolbarHint == null) return;
        LinesToolbarHint.Text = IsLineFilterActive ? L.F("逐字稿 ({0}/{1})", LinesList.Items.Count, lines.Count) : L.T("逐字稿");
    }

    private void UpdateStarBadgeCount(int starredCount)
    {
        UserNotesStarBadge.Visibility = starredCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (starredCount > 0) UserNotesStarText.Text = L.F("★ {0} 句已标星", starredCount);
    }

    private void ResetLineFilter(bool refreshView = true)
    {
        var wasActive = IsLineFilterActive;
        fillingLineSpeakerFilter = true;
        lineFilterStarredOnly = false;
        lineFilterSpeaker = null;
        lineSpeakerFilterKey = null;
        if (LineFilterAllBtn != null) LineFilterAllBtn.IsChecked = true;
        if (LineFilterStarredBtn != null) LineFilterStarredBtn.IsChecked = false;
        if (LineSpeakerFilterBox != null && LineSpeakerFilterBox.Items.Count > 0) LineSpeakerFilterBox.SelectedIndex = 0;
        fillingLineSpeakerFilter = false;
        if (refreshView && wasActive) { linesView.Refresh(); UpdateLinesToolbarSummary(); }
    }

    private bool FilteredLinesMembershipChanged()
    {
        var shown = LinesList.Items;
        var expected = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!FilterTranscriptLine(lines[i])) continue;
            if (expected >= shown.Count || !ReferenceEquals(shown[expected], lines[i])) return true;
            expected++;
        }
        return expected != shown.Count;
    }

    private void CancelEditingIfHiddenFromView() { if (editingLine != null && LinesList.Items.IndexOf(editingLine) < 0) CancelInlineEdit(); }

    private void ApplyLineFilter(bool starredOnly, string? speakerKey)
    {
        fillingLineSpeakerFilter = true;
        lineFilterStarredOnly = starredOnly;
        lineFilterSpeaker = string.IsNullOrEmpty(speakerKey) ? null : speakerKey;
        if (LineFilterAllBtn != null) LineFilterAllBtn.IsChecked = !starredOnly;
        if (LineFilterStarredBtn != null) LineFilterStarredBtn.IsChecked = starredOnly;
        lineSpeakerFilterKey = null;
        fillingLineSpeakerFilter = false;
        linesView.Refresh();
        CancelEditingIfHiddenFromView();
        UpdateLinesToolbarSummary();
    }

    private void LineFilterAll_Click(object sender, RoutedEventArgs e) => ApplyLineFilter(false, lineFilterSpeaker);
    private void LineFilterStarred_Click(object sender, RoutedEventArgs e) => ApplyLineFilter(true, lineFilterSpeaker);
    private void LineSpeakerFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!fillingLineSpeakerFilter && LineSpeakerFilterBox?.SelectedItem is ComboBoxItem { Tag: string tag })
            ApplyLineFilter(lineFilterStarredOnly, string.IsNullOrEmpty(tag) ? null : tag);
    }
    private void UserNotesStarBadge_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ApplyLineFilter(true, null);
        if (LinesList.Items.Count > 0 && LinesList.Items[0] is LineVM first) ScrollToLineInView(first, false);
    }

    private int ScrollToLineInView(LineVM vm, bool resetFilterIfHidden)
    {
        var viewIndex = LinesList.Items.IndexOf(vm);
        if (viewIndex < 0)
        {
            if (!resetFilterIfHidden) return -1;
            ResetLineFilter();
            viewIndex = LinesList.Items.IndexOf(vm);
            if (viewIndex < 0) return -1;
        }
        UpdateLayout();
        if (FindChild<VirtualizingStackPanel>(LinesList) is { } panel) panel.BringIndexIntoViewPublic(viewIndex);
        LinesList.UpdateLayout();
        if (LinesList.ItemContainerGenerator.ContainerFromIndex(viewIndex) is FrameworkElement row) row.BringIntoView();
        return viewIndex;
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    // ── Inline Line Editing (Src + Dst + Delete, retiring LineEditWindow) ──

    private void ReconcileEditingLineAfterSync()
    {
        if (editingLine == null) return;
        var matched = lines.FirstOrDefault(l => l.Id == editingLine.Id);
        if (matched == null) CancelInlineEdit();
        else { editingLine = matched; if (!editingLine.IsEditing) editingLine.IsEditing = true; }
    }

    private void EditLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LineVM vm }) { e.Handled = true; BeginInlineEdit(vm); }
    }

    private void LineRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement { DataContext: LineVM vm }) return;
        if (vm.IsEditing || IsInteractiveElement(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;
        e.Handled = true;
        BeginInlineEdit(vm);
    }

    private static bool IsInteractiveElement(DependencyObject? source, DependencyObject? stopAt)
    {
        var cur = source;
        while (cur != null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is SelectableText or TextBoxBase or ButtonBase) return true;
            if (cur is FrameworkElement fe && fe.Name is "whoChip" or "replayChip" or "starChip" or "editLineBtn" or "lineEditPanel") return true;
            cur = cur is Visual ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void BeginInlineEdit(LineVM vm)
    {
        if (selected == null) return;
        if (editingLine != null && !ReferenceEquals(editingLine, vm)) CancelInlineEdit();
        if (ReferenceEquals(editingLine, vm) && vm.IsEditing) return;
        vm.EditDraft = vm.Src;
        vm.EditDstDraft = vm.Dst ?? "";
        vm.ShowEditDst = !string.IsNullOrEmpty(vm.Dst) || model.Settings.TranslationOn;
        vm.IsEditing = true;
        editingLine = vm;
        editingLineNeedsInitialFocus = true;
    }

    internal bool CancelInlineEdit()
    {
        var cancelled = false;
        editingLineNeedsInitialFocus = false;
        if (editingLine != null)
        {
            editingLine.IsEditing = false;
            editingLine.EditDraft = editingLine.EditDstDraft = "";
            editingLine.ShowEditDst = false;
            editingLine = null;
            cancelled = true;
        }
        foreach (var line in lines)
        {
            if (!line.IsEditing) continue;
            line.IsEditing = false;
            line.EditDraft = line.EditDstDraft = "";
            line.ShowEditDst = false;
            cancelled = true;
        }
        return cancelled;
    }

    private void CommitInlineEdit(LineVM? vm = null)
    {
        vm ??= editingLine;
        if (vm == null || selected is not { } id) return;
        var cleanSrc = (vm.EditDraft ?? "").Trim();
        if (cleanSrc.Length == 0) { model.Say(L.T("原文不能为空")); return; }
        string? cleanDst = vm.ShowEditDst ? (vm.EditDstDraft ?? "").Trim() : null;
        var srcUnchanged = string.Equals(cleanSrc, vm.Src, StringComparison.Ordinal);
        var dstUnchanged = !vm.ShowEditDst || string.Equals(cleanDst, vm.Dst ?? "", StringComparison.Ordinal);

        editingLine = null;
        editingLineNeedsInitialFocus = false;
        vm.IsEditing = false;
        vm.EditDraft = vm.EditDstDraft = "";
        vm.ShowEditDst = false;
        if (srcUnchanged && dstUnchanged) return;

        if (model.UpdateLineText(id, vm.Id, cleanSrc, cleanDst))
        {
            vm.Src = cleanSrc;
            if (cleanDst != null) vm.Dst = cleanDst.Length == 0 ? null : cleanDst;
            vm.Fixes = null;
            if (model.Store.Get(id) is { EndedAt: not null } && model.Store.GroupOf(id) is { } gid && model.Store.GroupExportFolder(gid) != null)
                _ = model.TryAutoExportAsync(id, quiet: true);
            ShowDetail(id);
            model.Say(L.T("已保存修改"));
        }
    }

    private void SaveInlineEdit_Click(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: LineVM vm }) CommitInlineEdit(vm); }
    private void CancelInlineEdit_Click(object sender, RoutedEventArgs e) => CancelInlineEdit();

    private void DeleteInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("删除此句？"), L.T("这句逐字稿将从本场会议中删除，删除后无法恢复。"), L.T("删除"), danger: true)) return;
        CancelInlineEdit();
        if (model.DeleteLine(id, vm.Id)) { ShowDetail(id); model.Say(L.T("已删除该句")); }
    }

    private void InlineEditor_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox tb || !tb.IsVisible || !editingLineNeedsInitialFocus) return;
        if (!ReferenceEquals(tb.DataContext, editingLine) || !editingLine.IsEditing) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (!editingLineNeedsInitialFocus || !tb.IsVisible || !ReferenceEquals(tb.DataContext, editingLine) || !editingLine.IsEditing) return;
            editingLineNeedsInitialFocus = false;
            if (!tb.IsKeyboardFocusWithin) { tb.Focus(); tb.CaretIndex = tb.Text.Length; }
        });
    }

    private void InlineEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        if (e.Key == Key.Escape) { e.Handled = true; CancelInlineEdit(); return; }
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { e.Handled = true; CommitInlineEdit(tb.DataContext as LineVM); }
    }

    private void InsertLines_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected == model.LiveSessionId || model.Store.Snapshot(selected) is not { } snap) return;
        var entries = InsertLinesWindow.Ask(Window.GetWindow(this), snap, model.Settings.SpeakerDisplay);
        if (entries == null || entries.Count == 0) return;
        var added = model.Store.InsertLines(selected, entries);
        if (added > 0) { ShowDetail(selected); model.Say(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added)); }
    }

    private void Src_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not SelectableText box) return;
        var picked = box.Selection.Text.Trim();
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L.T("复制"), Command = ApplicationCommands.Copy, CommandTarget = box });
        var usable = picked.Length is > 0 and <= 30 && !picked.Contains('\n');
        var fix = new MenuItem { Header = usable ? L.F("改正「{0}」并加入词库…", picked) : L.T("选中认错的字，可以改正并加入词库"), IsEnabled = usable };
        fix.Click += (_, _) => FixWord(picked);
        menu.Items.Add(fix);
        if (box.DataContext is LineVM vm && selected != null)
        {
            menu.Items.Add(new Separator());
            var edit = new MenuItem { Header = L.T("编辑原文与译文") };
            edit.Click += (_, _) => BeginInlineEdit(vm);
            menu.Items.Add(edit);
            var del = new MenuItem { Header = L.T("删除此句"), Foreground = Theme.Danger };
            del.Click += (_, _) =>
            {
                if (Dialog.Confirm(Window.GetWindow(this), L.T("删除此句？"), L.T("这句逐字稿将从本场会议中删除，删除后无法恢复。"), L.T("删除"), danger: true) && model.DeleteLine(selected, vm.Id))
                { ShowDetail(selected); model.Say(L.T("已删除该句")); }
            };
            menu.Items.Add(del);
        }
        box.ContextMenu = menu;
    }

    private void FixWord(string heard)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var count = s.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
        if (TermFixWindow.Ask(Window.GetWindow(this), heard, count) is not { } answer) return;
        if (answer.Text == heard) { model.Glossary.Learn(heard, []); model.Say(L.F("「{0}」已加入词库", heard)); return; }
        model.Glossary.Learn(answer.Text, [heard]);
        var changed = answer.Everywhere ? model.CorrectMeeting(id, heard, answer.Text) : 0;
        model.Say(changed > 0 ? L.F("已加入词库，这场会议改正了 {0} 处", changed) : L.F("「{0}」已加入词库", answer.Text));
    }

    private void StarLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        vm.Starred = model.Store.ToggleLineStar(id, vm.Id);
        UpdateStarBadgeCount(lines.Count(l => l.Starred));
        if (lineFilterStarredOnly) { linesView.Refresh(); CancelEditingIfHiddenFromView(); UpdateLinesToolbarSummary(); }
    }

    private void LineSpeaker_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } chip || selected is not { } id) return;
        e.Handled = true;
        LineSpeakerMenu.Open(chip, Window.GetWindow(this), model, id, vm, () => ShowDetail(id));
    }

    private void PlayLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LineVM vm } || selected is not { } id) return;
        e.Handled = true;
        pendingPlayLineId = vm.Id;
        pendingPlayLineTargetT = vm.T;
        if (TryReplay(id, vm.T) is { } warning) { pendingPlayLineId = null; model.Say(L.T(warning)); return; }
        SetPlayingLine(vm, scrollIfFollowing: false);
    }

    internal bool OpenAt(string id, double seconds, string? exactText = null, string? lineId = null)
    {
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (!double.IsFinite(seconds) || seconds < 0 || !host.OpenSearchMeeting(id, "") || lines.Count == 0) return false;
        var at = exactText == null ? Enumerable.Range(0, lines.Count).MinBy(i => Math.Abs(lines[i].T - seconds))
            : Enumerable.Range(0, lines.Count).Where(i => lines[i].T == seconds && lines[i].Src == exactText && (string.IsNullOrEmpty(lineId) || lines[i].Id == lineId)).DefaultIfEmpty(-1).First();
        if (at < 0) return false;
        LineVM.Locate(lines, lines[at].Id);
        ScrollToLineInView(lines[at], resetFilterIfHidden: true);
        if (currentAudioPath != null) { pendingPlayLineId = lines[at].Id; pendingPlayLineTargetT = lines[at].T; if (TryReplay(id, lines[at].T) is { } w) model.Say(L.T(w)); }
        return true;
    }

    internal bool HasAudio => currentAudioPath != null;

    internal void ReplayAt(string id, double seconds)
    {
        if (TryReplay(id, seconds) is { } warning) model.Say(L.T(warning));
    }

    internal bool LocateTurn(string id, string lineId, double seconds)
    {
        if (selected != id || !lines.Any(l => l.Id == lineId && l.T == seconds)) return false;
        ScrollToLineInView(lines[LineVM.Locate(lines, lineId)], true);
        return true;
    }

    private string? OpenHighlight(string id, CoachEntry entry, bool replay)
    {
        if (replay && audioPlayer.IsPlaying) audioPlayer.Pause();
        LineVM.Locate(lines, null);
        if (selected != id || model.Store.Snapshot(id, freezeLines: true) is not { } session || entry.Resolve(session) is not { } target)
            return "原话已删除或无法唯一定位。";
        if (!LocateTurn(id, target.Id, target.T)) return "原话已删除或无法唯一定位。";
        if (replay)
        {
            pendingPlayLineId = target.Id; pendingPlayLineTargetT = target.T;
            if (TryReplay(id, target.T) is { } warning) { pendingPlayLineId = null; return warning; }
        }
        return entry.MatchesQuote(target.Src) ? null : "逐字稿已修改，重点保留当时的原话。";
    }

    internal string? ReplayStoppedHighlight(string id, CoachEntry entry)
    {
        if (model.IsListening || !host.OpenSearchMeeting(id, "")) return "原话已删除或无法唯一定位。";
        NotesScroll.ScrollToTop();
        FocusHistory.SelectEntry(entry.Id);
        var warning = OpenHighlight(id, entry, true);
        if (warning != null) model.Say(L.T(warning));
        return warning;
    }

    private string? TryReplay(string id, double seconds)
    {
        if (selected != id || model.Store.Get(id) == null) return "原话已删除或无法唯一定位。";
        if (model.IsListening) return "收听中仅定位文字，结束后可回听。";
        if (audioPlayer.IsPlaying) audioPlayer.Pause();
        var path = AudioArchive.FindAudioFile(model.Store.SessionFolder(id));
        ApplyAudioPath(path, loadSync: true);
        if (path == null) return "本场会议未保留本地录音，可在「设置 › 会议与纪要」开启录音回听";
        if (!audioPlayer.IsLoaded) return "录音暂时无法播放，请检查文件和输出设备。";
        var audioPos = seconds - currentAudioStart;
        if (!double.IsFinite(audioPos) || audioPos < 0 || audioPos >= audioPlayer.DurationSeconds) return "此处没有对应录音，已保留文字定位。";
        try { audioPlayer.PlayFrom(path, Math.Max(0, audioPos - 0.3)); RefreshAudioBar(); return null; }
        catch { audioPlayer.Unload(); return "录音暂时无法播放，请检查文件和输出设备。"; }
    }

    // ── Search, SpeakerDisplay & Template Combos ──

    internal void OpenInMeetingSearch()
    {
        if (!Detail.IsVisible) return;
        InMeetingSearchBar.Visibility = Visibility.Visible;
        SearchNavigation.Visibility = Visibility.Collapsed;
        InMeetingSearchBox.Focus();
        InMeetingSearchBox.SelectAll();
        QueueSearch();
    }

    internal void CloseInMeetingSearch(bool refresh = true)
    {
        inMeetingSearchTimer.Stop();
        var wasOpen = InMeetingSearchBar.Visibility == Visibility.Visible || InMeetingSearchBox.Text.Length > 0;
        InMeetingSearchBar.Visibility = Visibility.Collapsed;
        if (InMeetingSearchBox.Text.Length > 0) InMeetingSearchBox.Clear();
        InMeetingSearchCount.Text = "";
        InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = false;
        if (refresh && wasOpen) QueueSearch();
    }

    private void CloseInMeetingSearch_Click(object sender, RoutedEventArgs e) => CloseInMeetingSearch();
    private void InMeetingSearch_Changed(object sender, TextChangedEventArgs e) { inMeetingSearchTimer.Stop(); if (InMeetingSearchBox.Text.Trim().Length == 0) QueueSearch(); else inMeetingSearchTimer.Start(); }
    private void InMeetingSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; CloseInMeetingSearch(); }
        else if (e.Key == Key.Enter) { e.Handled = true; if (inMeetingSearchTimer.IsEnabled) { inMeetingSearchTimer.Stop(); QueueSearch(); } else MoveSearch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); }
    }
    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => MoveSearch(-1);
    private void NextMatch_Click(object sender, RoutedEventArgs e) => MoveSearch(1);

    internal void QueueSearch()
    {
        var rev = ++searchRevision;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (rev != searchRevision) return;
            var inMeetingOpen = InMeetingSearchBar.Visibility == Visibility.Visible;
            var query = MainWindow.ResolveMeetingSearchQuery(host.SidebarQuery, inMeetingOpen, InMeetingSearchBox.Text);
            var relocate = query != appliedQuery || selected != appliedSession;
            var prevIdx = searchIndex;
            if (query.Length == 0)
            {
                highlighted = "";
                foreach (var b in SelectableText.Descendants(NotesHost).Concat(SelectableText.Descendants(LinesList))) b.Highlight("");
                searchMatches.Clear(); searchIndex = -1; appliedQuery = ""; appliedSession = selected;
                SearchNavigation.Visibility = Visibility.Collapsed;
                SearchCount.Text = InMeetingSearchCount.Text = "";
                InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = false;
                return;
            }
            searchMatches.Clear(); searchIndex = -1;
            foreach (var box in SelectableText.Descendants(NotesHost))
                foreach (var r in box.Highlight(query)) searchMatches.Add(new SearchMatch(box, r));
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
            appliedQuery = query; appliedSession = selected;
            SearchNavigation.Visibility = inMeetingOpen ? Visibility.Collapsed : Visibility.Visible;
            if (searchMatches.Count > 0 && relocate) MoveSearch(1);
            else { searchIndex = searchMatches.Count == 0 ? -1 : Math.Clamp(prevIdx, 0, searchMatches.Count - 1); UpdateMatchCountText(); }
        });
    }

    internal void MoveSearch(int dir)
    {
        if (searchMatches.Count == 0) return;
        searchIndex = (searchIndex + dir + searchMatches.Count) % searchMatches.Count;
        var match = searchMatches[searchIndex];
        UpdateLayout();
        var (box, range) = match.Notes ? (match.Box, match.Range) : LineHit(match);
        if (box != null) { var rect = range?.Start.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward) ?? Rect.Empty; if (rect.IsEmpty) box.BringIntoView(); else box.BringIntoView(rect); }
        UpdateMatchCountText();
    }

    private void UpdateMatchCountText()
    {
        var txt = searchMatches.Count == 0 ? "0 / 0" : $"{searchIndex + 1} / {searchMatches.Count}";
        SearchCount.Text = txt;
        var local = InMeetingSearchBar.Visibility == Visibility.Visible && InMeetingSearchBox.Text.Trim().Length > 0;
        InMeetingSearchCount.Text = local ? txt : "";
        InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = local && searchMatches.Count > 0;
    }

    private (SelectableText? Box, System.Windows.Documents.TextRange? Range) LineHit(SearchMatch match)
    {
        if (match.Line < 0 || match.Line >= lines.Count) return (null, null);
        var viewIdx = ScrollToLineInView(lines[match.Line], true);
        if (viewIdx < 0 || LinesList.ItemContainerGenerator.ContainerFromIndex(viewIdx) is not DependencyObject item) return (null, null);
        var boxes = SelectableText.Descendants(item).ToList();
        var box = match.InDst ? boxes.ElementAtOrDefault(1) : boxes.FirstOrDefault();
        return (box, box?.Highlight(highlighted).ElementAtOrDefault(match.Nth));
    }

    private void LineBox_Loaded(object sender, RoutedEventArgs e) { if (sender is SelectableText b && b.DataContext is LineVM && (highlighted.Length > 0 || b.HasHighlight)) b.Highlight(highlighted); }
    private void LineBox_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) { if (sender is SelectableText b && b.DataContext is LineVM && (highlighted.Length > 0 || b.HasHighlight)) b.Highlight(highlighted); }

    private void RenderSpeakers(Session session)
    {
        var voices = SpeakerLabels.VoiceNumbers(session);
        SpeakersPanel.Visibility = voices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SpeakersCount.Text = L.F("发言人 · {0} 人", voices.Count);
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);
        SpeakersPreview.Text = string.Join(" · ", voices.OrderBy(v => v.Value).Take(3).Select(v => LineVM.VoiceLabel(session, v.Key, v.Value, names.GetValueOrDefault(v.Value), mode)))
            + (voices.Count > 3 ? $"  +{voices.Count - 3}" : "");
    }

    private void RenderSpeakerDisplayBox(Session s)
    {
        if (SpeakerDisplayBox.IsDropDownOpen) return;
        var current = s.SpeakerDisplay?.ToString() ?? "";
        var fullKey = (current, model.Settings.SpeakerDisplay, L.Language);
        if (SpeakerDisplayBox.Items.Count > 0 && speakerDisplayBoxKey == fullKey) return;
        var itemsKey = (model.Settings.SpeakerDisplay, L.Language);
        fillingSpeakerDisplay = true;
        if (SpeakerDisplayBox.Items.Count == 0 || speakerDisplayItemsKey != itemsKey)
        {
            SpeakerDisplayBox.Items.Clear();
            var defLbl = model.Settings.SpeakerDisplay switch { SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"), SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"), _ => L.T("仅姓名") };
            foreach (var (tag, txt) in new[] { ("", L.F("跟随默认（{0}）", defLbl)), (nameof(SpeakerDisplayMode.Name), L.T("仅姓名")), (nameof(SpeakerDisplayMode.NameWithNumber), L.T("姓名（编号）")), (nameof(SpeakerDisplayMode.NumberOnly), L.T("仅编号（匿名）")) })
                SpeakerDisplayBox.Items.Add(new ComboBoxItem { Content = txt, Tag = tag });
            speakerDisplayItemsKey = itemsKey;
        }
        SpeakerDisplayBox.SelectedItem = SpeakerDisplayBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, current))
            ?? (SpeakerDisplayBox.Items.Count > 0 ? SpeakerDisplayBox.Items[0] : null);
        speakerDisplayBoxKey = fullKey;
        fillingSpeakerDisplay = false;
    }

    private void SpeakerDisplay_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingSpeakerDisplay || selected == null || SpeakerDisplayBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        SpeakerDisplayMode? picked = Enum.TryParse<SpeakerDisplayMode>(tag, out var parsed) ? parsed : null;
        if (model.Store.Get(selected) is { } s && s.SpeakerDisplay != picked) { model.Store.SetSpeakerDisplay(selected, picked); ShowDetail(selected); }
    }

    private void RenderTemplateBox(Session s)
    {
        if (TemplateBox.IsDropDownOpen) return;
        var chosen = model.TemplateFor(s).Id;
        var itemsKey = $"{L.Language}|{model.Settings.DefaultTemplateId}|{model.Templates.Count}";
        if (TemplateBox.Items.Count > 0 && templateBoxItemsKey == itemsKey && templateBoxSelectedId == chosen) return;
        fillingTemplates = true;
        TemplateBox.Items.Clear();
        foreach (var t in model.Templates)
        {
            var lbl = t.Id == model.Settings.DefaultTemplateId ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name) : (t.BuiltIn ? L.T(t.Name) : t.Name);
            var item = new ComboBoxItem { Content = lbl, Tag = t.Id };
            TemplateBox.Items.Add(item);
            if (t.Id == chosen) TemplateBox.SelectedItem = item;
        }
        templateBoxItemsKey = itemsKey;
        templateBoxSelectedId = chosen;
        fillingTemplates = false;
    }

    private void Template_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (fillingTemplates || selected == null || TemplateBox.SelectedItem is not ComboBoxItem { Tag: string tid }) return;
        if (model.Store.Get(selected) is not { } s || model.TemplateFor(s).Id == tid) return;
        model.Store.SetTemplate(selected, tid == model.Settings.DefaultTemplateId ? null : tid);
        if (selected == model.LiveSessionId) { model.Notes.UpdateNow(); return; }
        if (model.Ai.HasKey && s.Lines.Count > 0) { model.Notes.Generate(selected); ShowDetail(selected); NotesScroll.ScrollToTop(); }
    }
}
