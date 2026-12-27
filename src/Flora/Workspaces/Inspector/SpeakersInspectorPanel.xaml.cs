using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Flora.Localization;

namespace Flora.App.Workspaces.Inspector;

/// Inspector drawer panel for speaker management, 6s audio preview, 1-click voice enrollment,
/// and global VoiceLibraryWindow launch (replaces SpeakersWindow).
public partial class SpeakersInspectorPanel : UserControl
{
    private const double PreviewMaxSeconds = 6.0;
    private sealed class SpeakerRow(int voice, Grid view, TextBox name, TextBlock label, TextBlock badge, Button preview, Button remember, Button review, Button reject)
    {
        public int Voice = voice;
        public int Number;
        public Grid View = view;
        public TextBox Name = name;
        public TextBlock Label = label;
        public TextBlock Badge = badge;
        public Button Preview = preview;
        public Button Remember = remember;
        public Button Review = review;
        public Button Reject = reject;
        public VoiceGuess? Guess;
        public TranscriptLine? PreviewLine;
        public string? Pending;
        public string Saved = name.Text;
    }

    private readonly Dictionary<int, SpeakerRow> rows = [];
    private readonly LocalAudioPlayer previewPlayer = new();
    private readonly DispatcherTimer previewStopTimer;
    private AppModel? model;
    private string? sessionId;
    private Action? onPreviewStarting;
    private int? previewingVoice;
    private bool hooked;

    public SpeakersInspectorPanel()
    {
        InitializeComponent();
        previewStopTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(PreviewMaxSeconds) };
        previewStopTimer.Tick += (_, _) => StopPreview();
        previewPlayer.StateChanged += OnPreviewStateChanged;
        Unloaded += (_, _) => Cleanup();
    }

    public void Bind(AppModel appModel, string? sid, Action? previewStartingCallback = null)
    {
        if (!string.Equals(sessionId, sid, StringComparison.Ordinal))
        {
            StopPreview();
            foreach (var r in rows.Values) ListPanel.Children.Remove(r.View);
            rows.Clear();
        }
        model = appModel;
        sessionId = sid;
        onPreviewStarting = previewStartingCallback;
        if (!hooked)
        {
            hooked = true;
            model.Store.Changed += StoreChanged;
            model.Voices.Changed += StoreChanged;
            model.StateChanged += ModelStateChanged;
        }
        RefreshSpeakers();
    }

    public void Cleanup()
    {
        StopPreview();
        if (hooked && model != null)
        {
            hooked = false;
            model.Store.Changed -= StoreChanged;
            model.Voices.Changed -= StoreChanged;
            model.StateChanged -= ModelStateChanged;
        }
        foreach (var row in rows.Values.ToList()) Save(row);
    }

    internal void DisposeResources()
    {
        Cleanup();
        previewPlayer.StateChanged -= OnPreviewStateChanged;
        previewPlayer.Dispose();
    }

    private void StoreChanged() => Dispatcher.BeginInvoke(() => { if (model != null) RefreshSpeakers(); });
    private void ModelStateChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (model == null) return;
        if (model.IsListening) StopPreview();
        RefreshSpeakers();
    });

    private void OnPreviewStateChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (!previewPlayer.IsPlaying)
        {
            previewStopTimer.Stop();
            previewingVoice = null;
            if (previewPlayer.IsLoaded) previewPlayer.Unload();
        }
        UpdateAllPreviewButtons();
    });

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        Filter();
    }

    private void VoiceLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        new VoiceLibraryWindow(model) { Owner = Window.GetWindow(this) }.ShowDialog();
        RefreshSpeakers();
    }

    private void ClearPrints_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || sessionId == null) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("清除本场声纹"),
            L.T("清除本场会议保存的声纹特征？姓名、录音和声纹库中的记录保留。"), L.T("移除"), danger: true)) return;
        SaveFailure.Visibility = model.Store.TryClearVoiceVectors(sessionId) ? Visibility.Collapsed : Visibility.Visible;
        RefreshSpeakers();
    }

    private void RefreshSpeakers()
    {
        if (model == null || sessionId == null)
        {
            CountText.Text = L.T("管理发言人");
            EmptyText.Visibility = Visibility.Visible;
            ClearPrintsBtn.Visibility = Visibility.Collapsed;
            return;
        }
        var session = model.Store.Snapshot(sessionId) ?? new Session();
        var voices = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var suggestions = VoiceSuggestions.For(session, model.Voices);
        var hasAudio = AudioArchive.FindAudioFile(model.Store.SessionFolder(sessionId)) != null;
        if (!hasAudio || model.IsListening) StopPreview();

        ClearPrintsBtn.Visibility = session.EndedAt != null && session.VoiceVectors is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        foreach (var voice in rows.Keys.Where(v => !voices.ContainsKey(v)).ToList())
        {
            if (previewingVoice == voice) StopPreview();
            ListPanel.Children.Remove(rows[voice].View);
            rows.Remove(voice);
        }

        var index = 1;
        foreach (var (voice, number) in voices.OrderBy(v => v.Value))
        {
            if (!rows.TryGetValue(voice, out var row))
            {
                row = CreateRow(voice, names.GetValueOrDefault(number, ""));
                rows.Add(voice, row);
            }
            var currentName = names.GetValueOrDefault(number, "");
            if (!row.Name.IsKeyboardFocusWithin && row.Name.Text.Trim() == row.Saved)
                row.Name.Text = row.Saved = currentName;
            row.Number = number;
            row.Badge.Text = number.ToString();
            ((Border)row.View.Children[0]).Background = Theme.Speaker(number);
            row.Label.Text = L.F("发言人 {0}", number);
            row.Guess = session.VoiceNames?.ContainsKey(voice.ToString()) == true ? null : session.VoiceGuesses?.GetValueOrDefault(voice.ToString());
            row.Name.ToolTip = row.Guess?.Evidence;
            row.PreviewLine = SelectPreviewLine(session.Lines, voice);
            UpdatePreviewButton(row, hasAudio);
            UpdateRememberButton(row);
            row.Pending = row.Guess?.Name ?? suggestions.GetValueOrDefault(voice);
            row.Reject.Visibility = row.Pending != null ? Visibility.Visible : Visibility.Collapsed;
            row.Review.Visibility = row.Pending != null || currentName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            row.Review.Content = row.Pending is { } cand
                ? row.Guess is { FromLibrary: false } ? L.F("AI 推测，确认是「{0}」", cand) : L.F("声纹相似，确认是「{0}」", cand)
                : L.T("撤销姓名，恢复编号");
            if (ListPanel.Children.IndexOf(row.View) != index)
            {
                ListPanel.Children.Remove(row.View);
                ListPanel.Children.Insert(index, row.View);
            }
            index++;
        }
        CountText.Text = L.F("发言人 · {0} 人", voices.Count);
        LibraryBtn.Content = L.F("声纹库（{0}）", model.Voices.Count);
        Filter();
    }

    private SpeakerRow CreateRow(int voice, string current)
    {
        var view = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        view.ColumnDefinitions.Add(new ColumnDefinition());
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = new TextBlock { Foreground = Theme.SpeakerBadgeForeground, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        view.Children.Add(new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(999), HorizontalAlignment = HorizontalAlignment.Left, Child = badge });
        var label = new TextBlock { FontSize = 12, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        view.Children.Add(label);

        var name = new TextBox { Style = (Style)FindResource("Field"), Text = current, FontSize = 12.5, Tag = L.T("起个名字") };
        Grid.SetColumn(name, 2);
        view.Children.Add(name);

        var preview = new Button { Style = (Style)FindResource("Btn"), FontSize = 11.5, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4), Visibility = Visibility.Collapsed };
        Grid.SetColumn(preview, 3);
        view.Children.Add(preview);

        var remember = new Button { Style = (Style)FindResource("Btn"), FontSize = 11.5, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4) };
        Grid.SetColumn(remember, 4);
        view.Children.Add(remember);

        var review = new Button { Style = (Style)FindResource("GhostBtn"), Padding = new Thickness(6, 3, 6, 3), FontSize = 11.5, Foreground = Theme.Primary };
        var reject = new Button { Style = review.Style, Padding = review.Padding, FontSize = 11.5, Foreground = Theme.Grey, Content = L.T("认错了，保留编号") };
        var choices = new WrapPanel();
        choices.Children.Add(review);
        choices.Children.Add(reject);
        Grid.SetRow(choices, 1);
        Grid.SetColumn(choices, 1);
        Grid.SetColumnSpan(choices, 4);
        view.Children.Add(choices);

        var row = new SpeakerRow(voice, view, name, label, badge, preview, remember, review, reject);
        preview.Click += (_, _) => TogglePreview(row);
        void Review(bool accept)
        {
            if (model == null || sessionId == null) return;
            var ok = row.Pending is not { } cand
                ? model.Store.TryReviewVoice(sessionId, voice, row.Saved, false)
                : row.Guess != null ? model.Store.TryReviewVoice(sessionId, voice, cand, accept)
                : accept ? model.Store.TryConfirmVoice(sessionId, model.Voices, voice, cand)
                : model.Store.TryDismissVoiceCandidate(sessionId, model.Voices, voice, cand);
            SaveFailure.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
            RefreshSpeakers();
        }
        review.Click += (_, _) => Review(true);
        reject.Click += (_, _) => Review(false);
        name.TextChanged += (_, _) => UpdateRememberButton(row);
        name.LostKeyboardFocus += (_, _) => { Save(row); Filter(); };
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Save(row); e.Handled = true; } };
        remember.Click += (_, _) => EnrollRow(row);
        return row;
    }

    private void EnrollRow(SpeakerRow row)
    {
        if (model == null || sessionId == null) return;
        Save(row);
        var trimmed = row.Name.Text.Trim();
        if (trimmed.Length == 0) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.T("记住声纹"), L.F("将声纹保存为「{0}」并确认本场姓名？已开启云同步时也会同步。", trimmed), L.T("记住声纹"))) return;
        var s = model.Store.Snapshot(sessionId);
        if (s?.VoiceNames?.GetValueOrDefault(row.Voice.ToString()) != trimmed && !model.Store.TryReviewVoice(sessionId, row.Voice, trimmed, true))
        {
            SaveFailure.Visibility = Visibility.Visible;
            return;
        }
        if (model.EnrollVoice(sessionId, row.Voice, trimmed))
        {
            model.Say(L.F("已记住「{0}」的声纹", trimmed));
            RefreshSpeakers();
        }
        else model.Say(L.T("本场姓名已确认，声纹未保存。"));
    }

    private void UpdatePreviewButton(SpeakerRow row, bool hasAudio)
    {
        var canPreview = hasAudio && !model!.IsListening && row.PreviewLine != null;
        row.Preview.Visibility = canPreview ? Visibility.Visible : Visibility.Collapsed;
        if (!canPreview) return;
        var playing = previewingVoice == row.Voice && previewPlayer.IsPlaying;
        row.Preview.Content = FloraIcons.IconLabel(playing ? FloraIcons.Stop : FloraIcons.Play, playing ? L.T("停止") : L.T("试听"), 11, playing ? Theme.Primary : Theme.Ink, 4);
    }

    private void UpdateAllPreviewButtons()
    {
        if (model == null || sessionId == null) return;
        var hasAudio = AudioArchive.FindAudioFile(model.Store.SessionFolder(sessionId)) != null;
        foreach (var row in rows.Values) UpdatePreviewButton(row, hasAudio);
    }

    private void TogglePreview(SpeakerRow row)
    {
        if (model == null || sessionId == null) return;
        if (previewingVoice == row.Voice && previewPlayer.IsPlaying) { StopPreview(); return; }
        var audioPath = AudioArchive.FindAudioFile(model.Store.SessionFolder(sessionId));
        var session = model.Store.Snapshot(sessionId);
        var line = session == null ? null : SelectPreviewLine(session.Lines, row.Voice);
        if (audioPath == null || line == null || model.IsListening) { StopPreview(); return; }
        try
        {
            onPreviewStarting?.Invoke();
            if (!previewPlayer.Load(audioPath)) { model.Say(L.T("录音暂时无法播放，请检查文件和输出设备。")); return; }
            previewingVoice = row.Voice;
            previewPlayer.PlayFrom(audioPath, Math.Max(0, line.T));
            previewStopTimer.Start();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug($"speakers: preview failed ({ex.GetType().Name})");
            previewPlayer.Unload();
            StopPreview();
            model.Say(L.T("录音暂时无法播放，请检查文件和输出设备。"));
        }
        UpdateAllPreviewButtons();
    }

    private void StopPreview()
    {
        previewStopTimer.Stop();
        previewingVoice = null;
        if (previewPlayer.IsLoaded) previewPlayer.Unload();
        UpdateAllPreviewButtons();
    }

    internal static bool HasSpeakerOverlap(IReadOnlyList<TranscriptLine> lines, int index)
    {
        var cur = lines[index];
        var start = cur.T;
        var end = cur.End > start ? cur.End : start + 2.0;
        if (index > 0)
        {
            var prev = lines[index - 1];
            var prevEnd = prev.End > prev.T ? prev.End : prev.T + 2.0;
            if (prev.Voice != cur.Voice && prevEnd > start + 0.15) return true;
        }
        if (index + 1 < lines.Count)
        {
            var next = lines[index + 1];
            if (next.Voice != cur.Voice && next.T < end - 0.15) return true;
        }
        return false;
    }

    internal static TranscriptLine? SelectPreviewLine(IReadOnlyList<TranscriptLine> lines, int voice)
    {
        TranscriptLine? fallback = null;
        TranscriptLine? nonOverlappingFallback = null;
        TranscriptLine? best = null;
        var bestDist = int.MaxValue;
        var bestClean = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Speaker != "them" || line.Voice != voice) continue;
            fallback ??= line;
            var clean = !HasSpeakerOverlap(lines, i);
            if (clean) nonOverlappingFallback ??= line;
            var len = line.Src.Trim().Length;
            if (len is >= 8 and <= 40)
            {
                var dist = Math.Abs(len - 20);
                if (best == null || (clean && !bestClean) || (clean == bestClean && dist < bestDist))
                {
                    bestDist = dist;
                    bestClean = clean;
                    best = line;
                }
            }
        }
        return best ?? nonOverlappingFallback ?? fallback;
    }

    private void UpdateRememberButton(SpeakerRow row)
    {
        if (model == null || sessionId == null) return;
        var canEnroll = model.CanEnrollVoice(sessionId, row.Voice);
        var trimmed = row.Name.Text.Trim();
        var enrolled = trimmed.Length > 0 && model.Voices.HasName(trimmed);
        row.Remember.Content = enrolled ? L.T("✓ 已记声纹") : L.T("记住声纹");
        row.Remember.IsEnabled = canEnroll && trimmed.Length > 0 && !enrolled;
    }

    private void Save(SpeakerRow row)
    {
        if (model == null || sessionId == null) return;
        var session = model.Store.Snapshot(sessionId);
        if (session == null || !SpeakerLabels.VoiceNumbers(session).ContainsKey(row.Voice)) return;
        var value = row.Name.Text.Trim();
        if (value == row.Saved) return;
        if (value.Length == 0 && session.EndedAt != null)
        {
            var saved = model.Store.TryResetVoiceName(sessionId, row.Voice, row.Saved);
            row.Name.Text = row.Saved = saved ? "" : row.Saved;
            SaveFailure.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        row.Saved = value;
        model.RenameVoice(sessionId, row.Voice, value);
    }

    private void Filter()
    {
        var query = SearchBox.Text.Trim();
        foreach (var row in rows.Values)
        {
            row.View.Visibility = row.Name.IsKeyboardFocusWithin || query.Length == 0
                || row.Name.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                || L.F("发言人 {0}", row.Number).Contains(query, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        EmptyText.Visibility = rows.Values.All(r => r.View.Visibility == Visibility.Collapsed) ? Visibility.Visible : Visibility.Collapsed;
    }
}
