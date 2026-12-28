using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Flora.App.ViewModels;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces;

public partial class RecordsLiveWorkspace
{
    private int audioLoadVersion;
    private string? audioSectionSessionId;
    private string? currentAudioPath;
    private double currentAudioStart;
    private bool draggingAudioSlider;
    private string? playingLineId;
    private string? pendingPlayLineId;
    private double pendingPlayLineTargetT;
    private SnapshotLightboxWindow? lightboxWindow;
    private readonly List<Evidence> chatMessageSources = [];
    private readonly List<int> chatMatches = [];
    private int chatMatchIndex = -1;

    private void UpdateAudioBarCompactLayout()
    {
        if (AudioDeleteBtn == null || AudioReplayBar == null || AudioReplayBar.ActualWidth <= 0) return;
        AudioDeleteBtn.Visibility = AudioReplayBar.ActualWidth < 540 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateDetailHeaderCompactLayout(double width)
    {
        if (width <= 0) return;
        var compact = width < 520;
        if (SpeakerDisplayBox != null) SpeakerDisplayBox.Width = compact ? 124 : 148;
        if (TemplateBox != null) TemplateBox.Width = compact ? 132 : 168;
    }

    private void UpdateAudioFileMissingUi(bool show)
    {
        AudioFileMissing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var keep = model.Settings.KeepAudio;
        EnableKeepAudioBtn.Visibility = keep ? Visibility.Collapsed : Visibility.Visible;
        AudioFileMissingText.Text = keep
            ? L.T("本场会议未保留本地录音")
            : L.T("本场会议未保留本地录音，可在「设置 › 会议与纪要」开启录音回听");
    }

    private void RenderAudioSection(Session session)
    {
        var sessionId = session.Id;
        var folder = model.Store.SessionFolder(sessionId);
        currentAudioStart = session.AudioStart;
        var switchedSession = !string.Equals(audioSectionSessionId, sessionId, StringComparison.Ordinal);
        audioSectionSessionId = sessionId;
        if (switchedSession)
        {
            audioTimer.Stop();
            pendingPlayLineId = null;
            ClearPlayingLine();
            currentAudioPath = null;
            AudioReplayBar.Visibility = Visibility.Collapsed;
            AudioFileActions.Visibility = Visibility.Collapsed;
            UpdateAudioFileMissingUi(show: false);
        }
        var ver = Interlocked.Increment(ref audioLoadVersion);
        _ = WorkspaceViewModelBase.SafeRunAsync(() => LoadAudioSectionAsync(ver, sessionId, folder));
    }

    private async Task LoadAudioSectionAsync(int version, string sessionId, string folder)
    {
        string? path = null;
        var loaded = false;
        await Task.Run(() =>
        {
            audioLoadGate.Wait();
            try
            {
                if (host.IsLibraryClosed || version != Volatile.Read(ref audioLoadVersion)) return;
                var files = AudioArchive.FindAudioFiles(folder);
                path = files.FirstOrDefault();
                if (files.Count > 0 && version == Volatile.Read(ref audioLoadVersion))
                    loaded = files.Count > 1 ? audioPlayer.LoadPlaylist(files) : audioPlayer.Load(files[0]);
                else audioPlayer.Unload();
            }
            catch (ObjectDisposedException) { loaded = false; }
            finally { audioLoadGate.Release(); }
        });
        if (host.IsLibraryClosed || version != Volatile.Read(ref audioLoadVersion) || selected != sessionId) return;
        ApplyAudioPath(path, loadSync: false, alreadyLoaded: loaded);
    }

    private void ApplyAudioPath(string? path, bool loadSync = false, bool alreadyLoaded = false)
    {
        if (!string.Equals(path, currentAudioPath, StringComparison.OrdinalIgnoreCase))
        {
            audioTimer.Stop();
            if (path == null || !alreadyLoaded) audioPlayer.Unload();
            pendingPlayLineId = null;
            ClearPlayingLine();
        }
        currentAudioPath = path;
        FocusHistory.AllowReplay(path != null && !model.IsListening);
        AudioReplayBar.IsEnabled = !model.IsListening;
        AudioReplayBar.Visibility = path != null ? Visibility.Visible : Visibility.Collapsed;
        AudioFileActions.Visibility = AudioReplayBar.Visibility;
        foreach (var line in lines) line.CanReplay = path != null && line.T >= currentAudioStart;
        UpdateAudioFileMissingUi(show: path == null && selected != null && selected != model.Store.LiveId);
        if (path != null)
        {
            if (alreadyLoaded) RefreshAudioBar();
            else if (loadSync)
            {
                var files = Path.GetDirectoryName(path) is { } dir ? AudioArchive.FindAudioFiles(dir) : [path];
                if (files.Count > 1) audioPlayer.LoadPlaylist(files);
                else audioPlayer.Load(path);
                RefreshAudioBar();
            }
            else if (selected is { } sid)
            {
                var ver = Interlocked.Increment(ref audioLoadVersion);
                _ = WorkspaceViewModelBase.SafeRunAsync(() => LoadAudioSectionAsync(ver, sid, model.Store.SessionFolder(sid)));
            }
        }
    }

    private void UpdateAudioSpeedButton()
    {
        if (AudioSpeedBtn == null) return;
        var r = audioPlayer.PlaybackRate;
        AudioSpeedBtn.Content = Math.Abs(r - MathF.Round(r)) < 0.01f
            ? $"{MathF.Round(r).ToString("0", CultureInfo.InvariantCulture)}x"
            : $"{r.ToString("0.##", CultureInfo.InvariantCulture)}x";
    }

    private void ClearPlayingLine()
    {
        if (playingLineId == null) return;
        playingLineId = null;
        LineVM.MarkPlaying(lines, null);
    }

    private void SetPlayingLine(LineVM? target, bool scrollIfFollowing)
    {
        var nextId = target?.Id;
        if (string.Equals(playingLineId, nextId, StringComparison.Ordinal)) return;
        playingLineId = nextId;
        LineVM.MarkPlaying(lines, nextId);
        if (scrollIfFollowing && target != null && AudioFollowToggle?.IsChecked == true)
            ScrollToLineInView(target, resetFilterIfHidden: false);
    }

    private void RefreshAudioBar()
    {
        UpdateAudioSpeedButton();
        if (currentAudioPath == null || !audioPlayer.IsLoaded)
        {
            audioTimer.Stop(); pendingPlayLineId = null; ClearPlayingLine();
            SpeechTimeline.SetPlayhead(-1, 1);
            return;
        }
        AudioPlayBtn.Content = FloraIcons.Icon(audioPlayer.IsPlaying ? FloraIcons.Pause : FloraIcons.Play, 11, Theme.OnPrimaryText);
        var pos = audioPlayer.PositionSeconds;
        var dur = Math.Max(0.1, audioPlayer.DurationSeconds);
        SpeechTimeline.SetPlayhead(pos, dur);
        AudioClockText.Text = $"{TranscriptExport.Clock(pos)} / {TranscriptExport.Clock(dur)}";
        if (!draggingAudioSlider) { AudioSlider.Maximum = dur; AudioSlider.Value = Math.Clamp(pos, 0, dur); }
        if (audioPlayer.IsPlaying && lines.Count > 0)
        {
            LineVM? active = null;
            if (pendingPlayLineId != null)
            {
                if (pos >= pendingPlayLineTargetT - 0.05 || pos < pendingPlayLineTargetT - 1.0) pendingPlayLineId = null;
                else active = lines.FirstOrDefault(l => l.Id == pendingPlayLineId);
            }
            if (active == null)
            {
                var timelinePos = pos + currentAudioStart;
                var idx = LocalAudioPlayer.FindLineIndexAtTime(lineTimes, timelinePos);
                if (idx >= 0 && idx < lines.Count && (currentAudioStart <= 0 || lines[idx].T >= currentAudioStart - 0.05))
                    active = lines[idx];
            }
            SetPlayingLine(active, scrollIfFollowing: true);
            if (!audioTimer.IsEnabled) audioTimer.Start();
        }
        else
        {
            if (audioTimer.IsEnabled) audioTimer.Stop();
            pendingPlayLineId = null;
            ClearPlayingLine();
        }
    }

    internal bool CanToggleReplayAudio =>
        Detail.IsVisible && AudioReplayBar.IsVisible && AudioReplayBar.IsEnabled && currentAudioPath != null && !model.IsListening;
    internal Slider AudioSliderControl => AudioSlider;

    private bool EnsureAudioLoaded()
    {
        if (audioPlayer.IsLoaded) return true;
        if (selected is { } id)
        {
            var files = AudioArchive.FindAudioFiles(model.Store.SessionFolder(id));
            if (files.Count > 1) return audioPlayer.LoadPlaylist(files);
            if (files.Count == 1) return audioPlayer.Load(files[0]);
        }
        return currentAudioPath != null && audioPlayer.Load(currentAudioPath);
    }

    internal void ToggleAudioPlayback()
    {
        if (model.IsListening || currentAudioPath == null) return;
        if (!EnsureAudioLoaded()) return;
        pendingPlayLineId = null;
        audioPlayer.Toggle();
        RefreshAudioBar();
    }

    internal void SkipAudio(double deltaSeconds)
    {
        if (model.IsListening || currentAudioPath == null) return;
        if (!EnsureAudioLoaded()) return;
        pendingPlayLineId = null;
        audioPlayer.Skip(deltaSeconds);
        RefreshAudioBar();
    }

    private void AudioPlay_Click(object sender, RoutedEventArgs e) => ToggleAudioPlayback();
    private void AudioBack_Click(object sender, RoutedEventArgs e) => SkipAudio(-5);
    private void AudioFwd_Click(object sender, RoutedEventArgs e) => SkipAudio(5);
    private void AudioFollow_Checked(object sender, RoutedEventArgs e) { if (playingLineId != null && lines.FirstOrDefault(l => l.Id == playingLineId) is { } cur) ScrollToLineInView(cur, false); }
    private void AudioSpeed_Click(object sender, RoutedEventArgs e)
    {
        var speeds = LocalAudioPlayer.SupportedSpeeds;
        if (speeds.Length == 0) return;
        var idx = Array.FindIndex(speeds, s => Math.Abs(s - audioPlayer.PlaybackRate) < 0.02f);
        var next = idx >= 0 ? speeds[(idx + 1) % speeds.Length] : 1.0f;
        audioPlayer.PlaybackRate = next;
        model.Settings.AudioPlaybackRate = AppSettings.ClampPlaybackRate(next);
        model.SaveSettings();
        UpdateAudioSpeedButton();
    }
    private void AudioSlider_Down(object sender, MouseButtonEventArgs e) => draggingAudioSlider = true;
    private void AudioSlider_Up(object sender, MouseButtonEventArgs e) => FinishSliderDrag();
    private void AudioSlider_LostMouseCapture(object sender, MouseEventArgs e) => FinishSliderDrag();
    private void FinishSliderDrag()
    {
        if (!draggingAudioSlider) return;
        draggingAudioSlider = false;
        pendingPlayLineId = null;
        if (audioPlayer.IsLoaded) { audioPlayer.Seek(AudioSlider.Value); RefreshAudioBar(); }
    }
    private void AudioSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (draggingAudioSlider && audioPlayer.IsLoaded)
            AudioClockText.Text = $"{TranscriptExport.Clock(AudioSlider.Value)} / {TranscriptExport.Clock(audioPlayer.DurationSeconds)}";
    }
    private void AudioDelete_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || !Dialog.Confirm(Window.GetWindow(this), L.T("删除本场本地录音？"), L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"), L.T("删除"), danger: true)) return;
        audioTimer.Stop(); audioPlayer.Unload(); pendingPlayLineId = null; ClearPlayingLine(); currentAudioPath = null;
        var folder = model.Store.SessionFolder(id);
        AudioArchive.DeleteAudioFiles(folder);
        var path = AudioArchive.FindAudioFile(folder);
        model.Store.SetHasAudio(id, path != null);
        ApplyAudioPath(path);
    }

    private void OpenRecording_Click(object sender, RoutedEventArgs e) { if (currentAudioPath != null) Native.Open(currentAudioPath); }
    private void RevealRecording_Click(object sender, RoutedEventArgs e)
    {
        if (currentAudioPath == null) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"/select,\"{currentAudioPath}\""));
    }

    internal void MediaReceived(string id) => Dispatcher.BeginInvoke(() =>
    {
        if (selected == id) RenderMedia(id);
    });

    internal void SyncReadingScaleUi() => SyncQuickTextSizeSlider();

    private void RenderMedia(string id)
    {
        mediaId = id;
        RecordPreview.Clear();
        MediaRows.Children.Clear();
        try
        {
            var folder = Path.Combine(model.Store.SessionFolder(id), "pocket-media");
            foreach (var media in PocketMedia.List(folder))
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var time = new Button { Content = media.Time, Style = (Style)FindResource("Btn"), Margin = new Thickness(0, 0, 8, 0) };
                UiText.Set(time, "ToolTip", () => L.T("回听"));
                time.Click += (_, _) =>
                {
                    RecordPreview.Clear();
                    if (selected != id) return;
                    if (lines.Count > 0) OpenAt(id, lines[Enumerable.Range(0, lines.Count).MinBy(i => Math.Abs(lines[i].T - media.Second))].T);
                    if (currentAudioPath != null || lines.Count == 0) ReplayAt(id, media.Second);
                };
                row.Children.Add(time);
                if (media.Kind == "txt")
                {
                    var txt = MainWindow.ReadSmallTextFile(media.Path, 8192);
                    if (txt == null) continue;
                    row.Children.Add(new TextBlock { Text = txt, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                }
                else
                {
                    var open = new Button { Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Left };
                    UiText.Set(open, "Content", () => L.T(media.Kind == "jpg" ? "查看图片" : "播放视频"));
                    open.Click += (_, _) => { audioPlayer.Pause(); RecordPreview.ShowMedia(() => media.Path); };
                    row.Children.Add(open);
                }
                MediaRows.Children.Add(row);
            }
        }
        catch { MediaRows.Children.Add(new TextBlock { Text = L.T("附件不存在或格式不支持") }); }
        MediaCard.Visibility = MediaRows.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void StartGenerateNotes(string id)
    {
        if (model.Inbox?.Automation.Active(id) == true) return;
        var s = model.Store.Get(id);
        if (s == null) return;
        if (!model.Ai.HasKey) { model.Say(L.T("在「设置 › 集成与云同步」里接入一个大模型后可以生成纪要。")); ((App)Application.Current).OpenSettingsTab(4); return; }
        if (s.Lines.Count == 0) { model.Say(L.T("这场会议还没有对话内容")); return; }
        waitingNotesSessionId = id;
        NotesScroll.ScrollToTop();
        model.Notes.Generate(id);
        notesKey = null;
        ShowDetail(id);
    }

    internal void CopyMarkdownToClipboard()
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        var md = TranscriptExport.Markdown(s, model.Settings.SpeakerDisplay);
        try
        {
            Clipboard.SetDataObject(md, true);
            ShowExportToast(L.T("✓ 已复制 Markdown 纪要到剪贴板"));
        }
        catch { model.Say(L.T("剪贴板暂时被占用，请再点一次复制")); }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var copyItem = new MenuItem { Header = L.T("一键复制 Markdown 纪要 (Ctrl+Shift+C)"), FontWeight = FontWeights.SemiBold };
        copyItem.Click += (_, _) => CopyMarkdownToClipboard();
        menu.Items.Add(copyItem);
        menu.Items.Add(new Separator());
        var items = new (string Label, string Format)[]
        {
            ("Word 文档 (.docx)", "docx"), ("Markdown (.md)", "md"), ("Markdown 与附件 (.zip)", "md-bundle"),
            ("文本 (.txt)", "txt"), ("双语字幕 (.srt)", "srt-bilingual"), ("原文字幕 (.srt)", "srt-source"), ("双语字幕 (.vtt)", "vtt-bilingual"),
        };
        foreach (var (label, fmt) in items)
        {
            if (fmt == "srt-bilingual") menu.Items.Add(new Separator());
            var item = new MenuItem { Header = L.T(label) };
            item.Click += (_, _) => _ = WorkspaceViewModelBase.SafeRunAsync(() => ExportToAsync(fmt));
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task ExportToAsync(string format)
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        var name = string.Concat(s.DisplayTitle.Split(Path.GetInvalidFileNameChars()));
        var (ext, filter) = format switch
        {
            "docx" => (".docx", L.T("Word 文档 (.docx)")),
            "md" => (".md", "Markdown (.md)"),
            "md-bundle" => (".zip", L.T("Markdown 与附件 (.zip)")),
            "srt-bilingual" => (".srt", L.T("双语字幕 (.srt)")),
            "srt-source" => (".srt", L.T("原文字幕 (.srt)")),
            "vtt-bilingual" => (".vtt", L.T("双语字幕 (.vtt)")),
            _ => (".txt", L.T("文本 (.txt)")),
        };
        var dlg = new SaveFileDialog { FileName = name + ext, Filter = filter + "|*" + ext, DefaultExt = ext, AddExtension = true };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            await MainWindow.ExportSessionFileAsync(format, dlg.FileName, s, model.Store.SessionFolder(s.Id), model.Settings.SpeakerDisplay, model.Store.Videos(s.Id));
            if (!host.IsLibraryClosed) ShowExportToast(L.F("已导出 {0}", Path.GetFileName(dlg.FileName)), dlg.FileName);
        }
        catch { Dialog.Warn(Window.GetWindow(this), L.T("导出失败"), L.T("请检查文件是否正被占用，以及保存位置是否可写。")); }
    }

    private void CaptureSnapshot_Click(object sender, RoutedEventArgs e) =>
        _ = WorkspaceViewModelBase.SafeRunAsync(CaptureSnapshotAsync);

    private async Task CaptureSnapshotAsync()
    {
        if (selected is not { } id || model.Store.Snapshot(id) is not { } s) return;
        var prevState = host.WindowState;
        byte[]? png;
        try { host.WindowState = WindowState.Minimized; await Task.Delay(180); png = ScreenSnipWindow.Capture(); }
        finally { if (!host.IsLibraryClosed) { host.WindowState = prevState == WindowState.Minimized ? WindowState.Normal : prevState; host.Activate(); } }
        if (png == null) return;
        var t = s.Id == model.LiveSessionId ? Math.Max(0, (DateTime.UtcNow - s.StartedAt.ToUniversalTime()).TotalSeconds) : s.Lines.LastOrDefault()?.T ?? 0;
        model.AttachSnapshot(id, t, png);
        ShowDetail(id);
    }

    private void RenderSnapshots(Session session)
    {
        var items = session.Snapshots;
        if (items == null || items.Count == 0) { snapshotsLoadVersion++; snapshotsKey = null; snapshotsSessionId = null; SnapshotsStrip.Children.Clear(); SnapshotsCard.Visibility = Visibility.Collapsed; return; }
        var ordered = items.OrderBy(x => x.T).ToList();
        var nextKey = $"{session.Id}|{model.Ai.HasKey}|{L.Language}|{ordered.Count}|{string.Join(",", ordered.Select(x => x.Id + ":" + (x.Caption?.Length ?? 0)))}";
        if (nextKey == snapshotsKey) return;
        snapshotsKey = nextKey;
        if (!string.Equals(snapshotsSessionId, session.Id, StringComparison.Ordinal)) { snapshotsSessionId = session.Id; SnapshotsStrip.Children.Clear(); SnapshotsCard.Visibility = Visibility.Collapsed; }
        var ver = ++snapshotsLoadVersion;
        var folder = Path.Combine(model.Store.SessionFolder(session.Id), "snapshots");
        _ = WorkspaceViewModelBase.SafeRunAsync(() => LoadSnapshotsAsync(ver, session.Id, session.StartedAt.ToLocalTime(), model.Ai.HasKey, folder, ordered));
    }

    private async Task LoadSnapshotsAsync(int ver, string sessionId, DateTime localStart, bool hasAiKey, string folder, List<MeetingSnapshot> ordered)
    {
        var loaded = await Task.Run(() => ordered.Select(snap =>
        {
            var imgPath = Path.Combine(folder, snap.FileName);
            var bmp = MainWindow.TryDecodeImage(imgPath, 360);
            return (snap, imgPath, bmp);
        }).ToList());
        if (host.IsLibraryClosed || ver != snapshotsLoadVersion || selected != sessionId) return;
        SnapshotsStrip.Children.Clear();
        SnapshotsCard.Visibility = Visibility.Visible;
        SnapshotsCountText.Text = L.F("{0} 张截图", ordered.Count);
        var lightboxItems = new List<SnapshotLightboxItem>();
        foreach (var (snap, imgPath, bmp) in loaded)
        {
            if (bmp == null) continue;
            var idx = lightboxItems.Count;
            var time = NotesPrompt.ClockAt(localStart, snap.T);
            lightboxItems.Add(new SnapshotLightboxItem(imgPath, time, snap.Caption));
            var thumb = new Border { Height = 104, CornerRadius = new CornerRadius(8), ClipToBounds = true, Cursor = Cursors.Hand, Child = new Image { Source = bmp, Stretch = System.Windows.Media.Stretch.UniformToFill } };
            thumb.MouseLeftButtonUp += (_, _) => ShowImageLightbox(lightboxItems, idx);
            var del = new Button { Content = "×", Style = (Style)FindResource("GhostBtn"), Padding = new Thickness(5, 0, 5, 0) };
            del.Click += (_, _) => { model.Store.RemoveSnapshot(sessionId, snap.Id); ShowDetail(sessionId); };
            var meta = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            DockPanel.SetDock(del, Dock.Right);
            meta.Children.Add(del);
            meta.Children.Add(new TextBlock { Text = time, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = Theme.Primary });
            var stack = new StackPanel();
            stack.Children.Add(thumb);
            stack.Children.Add(meta);
            if (!string.IsNullOrWhiteSpace(snap.Caption)) stack.Children.Add(new TextBlock { Text = snap.Caption, FontSize = 11, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, MaxHeight = 44 });
            SnapshotsStrip.Children.Add(new Border { Width = 196, Background = Theme.FieldBg, BorderBrush = Theme.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(8), Margin = new Thickness(0, 0, 10, 0), Child = stack });
        }
    }

    private void ShowImageLightbox(IReadOnlyList<SnapshotLightboxItem> items, int startIndex)
    {
        if (items.Count == 0) return;
        if (lightboxWindow != null) { lightboxWindow.ShowItems(items, startIndex); if (!lightboxWindow.IsVisible) lightboxWindow.Show(); lightboxWindow.Activate(); return; }
        var win = new SnapshotLightboxWindow(items, startIndex, path => MainWindow.TryDecodeImage(path), model.Say, model) { Owner = Window.GetWindow(this) };
        lightboxWindow = win;
        win.Closed += (_, _) => { if (ReferenceEquals(lightboxWindow, win)) lightboxWindow = null; };
        win.Show();
    }

    internal void ShowChatThread(ChatThread chat, string searchQuery)
    {
        LeaveMeeting();
        chatId = chat.Id;
        ViewModel.ActiveChatId = chatId;
        host.RenderActions();
        EmptyText.Visibility = Visibility.Collapsed;
        ChatDetail.Visibility = Visibility.Visible;
        ChatTitle.Text = chat.Title;
        ChatMeta.Text = L.F("{0} 条消息", chat.Messages.Length);
        chatMessageSources.Clear();
        var rows = chat.Messages.Select(m =>
        {
            chatMessageSources.Add(Evidence.From(m));
            return new { m.Sender, Time = m.Time ?? "", m.Text };
        }).ToList();
        ChatRows.ItemsSource = rows;
        chatMatches.Clear();
        if (!string.IsNullOrWhiteSpace(searchQuery))
            for (var i = 0; i < chat.Messages.Length; i++) if (chat.Messages[i].Matches(searchQuery)) chatMatches.Add(i);
        chatMatchIndex = chatMatches.Count > 0 ? 0 : -1;
        UpdateChatSearchUi();
        host.RefreshCapture();
    }

    internal void LeaveChat()
    {
        chatId = null;
        ViewModel.ActiveChatId = null;
        ChatDetail.Visibility = Visibility.Collapsed;
        ChatRows.ItemsSource = null;
        chatMessageSources.Clear();
        host.RefreshCapture();
    }

    internal bool OpenChatEvidence(Evidence entry)
    {
        if (entry.ConversationId == null || !host.TrySelectThread(entry.ConversationId)) return false;
        var idx = chatMessageSources.FindIndex(e => e.Key == entry.Key);
        if (idx >= 0) { ChatRows.SelectedIndex = idx; ChatRows.ScrollIntoView(ChatRows.SelectedItem); }
        return true;
    }

    private void UpdateChatSearchUi()
    {
        ChatPosition.Text = chatMatches.Count == 0 ? "" : $"{chatMatchIndex + 1} / {chatMatches.Count}";
        PrevChat.IsEnabled = NextChat.IsEnabled = chatMatches.Count > 1;
        if (chatMatchIndex >= 0 && chatMatchIndex < chatMatches.Count)
        {
            ChatRows.SelectedIndex = chatMatches[chatMatchIndex];
            ChatRows.ScrollIntoView(ChatRows.SelectedItem);
        }
    }

    internal void MoveChatHit(int step) { if (chatMatches.Count > 0) { chatMatchIndex = (chatMatchIndex + step + chatMatches.Count) % chatMatches.Count; UpdateChatSearchUi(); } }
    private void PrevChat_Click(object sender, RoutedEventArgs e) => MoveChatHit(-1);
    private void NextChat_Click(object sender, RoutedEventArgs e) => MoveChatHit(1);
    private void ChatSelection_Changed(object sender, SelectionChangedEventArgs e) => ChatRemember.IsEnabled = ChatTask.IsEnabled = ChatRows.SelectedIndex >= 0;
    private void ChatRemember_Click(object sender, RoutedEventArgs e) { if (ChatRows.SelectedIndex >= 0 && ChatRows.SelectedIndex < chatMessageSources.Count) host.OpenProjectMemory(chatId == null ? null : host.GroupFor(chatId), chatMessageSources[ChatRows.SelectedIndex]); }
    private void ChatTask_Click(object sender, RoutedEventArgs e) { if (ChatRows.SelectedIndex >= 0 && ChatRows.SelectedIndex < chatMessageSources.Count) host.OpenConfirmedActionsFor(chatMessageSources[ChatRows.SelectedIndex]); }
}
