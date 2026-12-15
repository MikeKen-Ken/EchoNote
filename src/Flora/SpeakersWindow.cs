using Flora.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Flora.App;

/// A bounded, searchable editor keeps large meetings out of the records window's header.
public sealed class SpeakersWindow : Window
{
    public string SessionId { get; }
    private readonly TextBox search;
    private readonly StackPanel list = new();
    private sealed class SpeakerRow(int voice, Grid view, TextBox name, TextBlock label, TextBlock badge, Button remember, Button review, Button reject)
    {
        public int Voice = voice;
        public int Number;
        public Grid View = view;
        public TextBox Name = name;
        public TextBlock Label = label;
        public TextBlock Badge = badge;
        public Button Remember = remember;
        public Button Review = review;
        public Button Reject = reject;
        public VoiceGuess? Guess;
        public string? Pending;
        public string Saved = name.Text;
    }
    private readonly Dictionary<int, SpeakerRow> rows = [];
    private readonly AppModel model;
    private readonly TextBlock count;
    private readonly Button libraryBtn;
    private readonly Button clearPrints;
    private readonly TextBlock saveFailure = new()
    {
        Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, Foreground = Theme.Danger,
        Margin = new Thickness(0, 0, 0, 8)
    };
    private bool closed;
    private readonly TextBlock empty;

    public SpeakersWindow(AppModel model, string sessionId)
    {
        SessionId = sessionId;
        this.model = model;
        // As tall as its people (two voices shouldn't sit over an empty page), scrolling past 70 % of the screen.
        Width = 600;
        SizeToContent = SizeToContent.Height;
        MinWidth = 460;
        MinHeight = 240;
        MaxHeight = SystemParameters.WorkArea.Height * .7;
        Background = Theme.Surface;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        UiText.Set(this, "Title", () => L.T("管理发言人"));
        var root = new DockPanel { Margin = new Thickness(22, 20, 22, 16) };
        var heading = new StackPanel();
        DockPanel.SetDock(heading, Dock.Top);
        count = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Theme.Ink };
        heading.Children.Add(count);
        heading.Children.Add(UiText.Bind(new TextBlock
        {
            FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 16)
        }, ("Text", () => L.T("回车或离开输入框保存，留空恢复默认名称。"))));
        search = UiText.Bind(new TextBox { Style = (Style)FindResource("Field"), Margin = new Thickness(0, 0, 0, 14) },
            ("Tag", () => L.T("搜索发言人或姓名")));
        search.TextChanged += (_, _) => Filter();
        heading.Children.Add(search);
        UiText.Set(saveFailure, "Text", () => L.T("保存失败，请检查数据目录的写入权限后重试。"));
        heading.Children.Add(saveFailure);
        root.Children.Add(heading);
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        libraryBtn = new Button
        {
            Style = (Style)FindResource("Btn"),
            Padding = new Thickness(14, 6, 14, 6),
        };
        libraryBtn.Click += (_, _) => ShowVoiceLibraryDialog();
        footer.Children.Add(libraryBtn);
        clearPrints = UiText.Bind(new Button
        {
            Style = (Style)FindResource("GhostBtn"), HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(6, 6, 6, 6)
        }, ("Content", () => L.T("清除本场声纹")));
        clearPrints.Click += (_, _) =>
        {
            if (!Dialog.Confirm(this, L.T("清除本场声纹"),
                L.T("清除本场会议保存的声纹特征？姓名、录音和声纹库中的记录保留。"), L.T("移除"), danger: true)) return;
            ShowEditResult(model.Store.TryClearVoiceVectors(SessionId));
        };
        Grid.SetColumn(clearPrints, 1);
        footer.Children.Add(clearPrints);
        var close = UiText.Bind(new Button
        {
            Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(22, 6, 22, 6)
        }, ("Content", () => L.T("关闭")));
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        empty = UiText.Bind(new TextBlock { Foreground = Theme.Grey, Margin = new Thickness(0, 20, 0, 0), Visibility = Visibility.Collapsed },
            ("Text", () => L.T("没有匹配的发言人")));
        list.Children.Add(empty);
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        RefreshSpeakers();
        model.Store.Changed += StoreChanged;
        model.Voices.Changed += StoreChanged;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        Closing += (_, _) => { foreach (var row in rows.Values.ToList()) Save(row); };
        Closed += (_, _) => { closed = true; model.Store.Changed -= StoreChanged; model.Voices.Changed -= StoreChanged; };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void StoreChanged() => Dispatcher.BeginInvoke(new Action(() => { if (!closed) RefreshSpeakers(); }));

    private void LanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshSpeakers();

    private void ShowEditResult(bool success)
    {
        saveFailure.Visibility = success ? Visibility.Collapsed : Visibility.Visible;
        RefreshSpeakers();
    }

    private void RefreshSpeakers()
    {
        if (closed) return;
        var session = model.Store.Snapshot(SessionId) ?? new Session();
        var voices = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var suggestions = VoiceSuggestions.For(session, model.Voices);
        clearPrints.Visibility = session.EndedAt != null && session.VoiceVectors is { Count: > 0 }
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var voice in rows.Keys.Where(v => !voices.ContainsKey(v)).ToList())
        {
            list.Children.Remove(rows[voice].View);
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
            UiText.Set(row.Label, "Text", () => L.F("发言人 {0}", number));
            row.Guess = session.VoiceNames?.ContainsKey(voice.ToString()) == true ? null :
                session.VoiceGuesses?.GetValueOrDefault(voice.ToString());
            row.Name.ToolTip = row.Guess?.Evidence;
            UpdateRememberButton(row);
            row.Pending = row.Guess?.Name ?? suggestions.GetValueOrDefault(voice);
            row.Reject.Visibility = row.Pending != null ? Visibility.Visible : Visibility.Collapsed;
            row.Review.Visibility = row.Pending != null || currentName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            UiText.Set(row.Review, "Content", () => row.Pending is { } candidate
                ? row.Guess is { FromLibrary: false } ? L.F("AI 推测，确认是「{0}」", candidate) : L.F("声纹相似，确认是「{0}」", candidate)
                : L.T("撤销姓名，恢复编号"));
            if (list.Children.IndexOf(row.View) != index)
            {
                list.Children.Remove(row.View);
                list.Children.Insert(index, row.View);
            }
            index++;
        }
        UiText.Set(count, "Text", () => L.F("发言人 · {0} 人", voices.Count));
        var libCount = model.Voices.Count;
        UiText.Set(libraryBtn, "Content", () => L.F("声纹库（{0}）", libCount));
        Filter();
    }

    private SpeakerRow CreateRow(int voice, string current)
    {
        var view = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        view.ColumnDefinitions.Add(new ColumnDefinition());
        view.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var badge = new TextBlock { Foreground = System.Windows.Media.Brushes.White,
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        view.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            HorizontalAlignment = HorizontalAlignment.Left, Child = badge });
        var label = new TextBlock { FontSize = 12, Foreground = Theme.Grey, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        view.Children.Add(label);
        var name = UiText.Bind(new TextBox
        {
            Style = (Style)FindResource("Field"), Text = current, FontSize = 13, VerticalAlignment = VerticalAlignment.Center
        }, ("Tag", () => L.T("起个名字")));
        Grid.SetColumn(name, 2);
        view.Children.Add(name);
        var remember = new Button
        {
            Style = (Style)FindResource("Btn"),
            FontSize = 12,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(10, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = L.T("仅存声纹特征向量，不保留录音；跨会议自动认出老面孔"),
        };
        Grid.SetColumn(remember, 3);
        view.Children.Add(remember);
        var review = new Button
        {
            Style = (Style)FindResource("GhostBtn"), HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 4, 8, 4), FontSize = 12, Foreground = Theme.Primary
        };
        var reject = new Button
        {
            Style = review.Style, Padding = review.Padding, FontSize = 12, Foreground = Theme.Grey
        };
        UiText.Set(reject, "Content", () => L.T("认错了，保留编号"));
        var choices = new WrapPanel();
        choices.Children.Add(review);
        choices.Children.Add(reject);
        Grid.SetRow(choices, 1);
        Grid.SetColumn(choices, 1);
        Grid.SetColumnSpan(choices, 3);
        view.Children.Add(choices);
        var row = new SpeakerRow(voice, view, name, label, badge, remember, review, reject);
        void Review(bool accept)
        {
            if (row.Name.Text.Trim() != row.Saved || row.Guess is { } old && row.Saved != old.Name)
            {
                ShowEditResult(false);
                return;
            }
            ShowEditResult(row.Pending is not { } candidate
                ? model.Store.TryReviewVoice(SessionId, voice, row.Saved, false)
                : row.Guess != null ? model.Store.TryReviewVoice(SessionId, voice, candidate, accept)
                : accept ? model.Store.TryConfirmVoice(SessionId, model.Voices, voice, candidate)
                : model.Store.TryDismissVoiceCandidate(SessionId, model.Voices, voice, candidate));
        }
        review.Click += (_, _) => Review(true);
        reject.Click += (_, _) => Review(false);
        name.TextChanged += (_, _) => UpdateRememberButton(row);
        name.LostKeyboardFocus += (_, _) => { Save(row); Filter(); };
        name.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Save(row);
            e.Handled = true;
        };
        remember.Click += (_, _) =>
        {
            Save(row);
            var trimmed = row.Name.Text.Trim();
            if (trimmed.Length == 0) return;
            if (!Dialog.Confirm(this, L.T("记住声纹"), L.F("将声纹保存为「{0}」并确认本场姓名？已开启云同步时也会同步。", trimmed), L.T("记住声纹"))) return;
            var s = model.Store.Snapshot(SessionId);
            if (s?.VoiceNames?.GetValueOrDefault(voice.ToString()) != trimmed &&
                !model.Store.TryReviewVoice(SessionId, voice, trimmed, true))
            {
                ShowEditResult(false);
                return;
            }
            if (model.EnrollVoice(SessionId, row.Voice, trimmed))
            {
                model.Say(L.F("已记住「{0}」的声纹", trimmed));
                RefreshSpeakers();
            }
            else model.Say(L.T("本场姓名已确认，声纹未保存。"));
        };
        return row;
    }

    private void UpdateRememberButton(SpeakerRow row)
    {
        var canEnroll = model.CanEnrollVoice(SessionId, row.Voice);
        row.Remember.Visibility = Visibility.Visible;
        var trimmed = row.Name.Text.Trim();
        var enrolled = trimmed.Length > 0 && model.Voices.HasName(trimmed);
        row.Remember.Content = enrolled ? L.T("✓ 已记声纹") : L.T("记住声纹");
        row.Remember.IsEnabled = canEnroll && trimmed.Length > 0 && !enrolled;
        row.Remember.Foreground = !canEnroll ? Theme.Grey2 : enrolled ? Theme.OnAir : Theme.Primary;
        row.Remember.ToolTip = canEnroll
            ? L.T("仅存声纹特征向量，不保留录音；跨会议自动认出老面孔")
            : L.T("历史会议未保存声纹特征，新版录制的会议可一键记住声纹");
    }

    private void ShowVoiceLibraryDialog()
    {
        new VoiceLibraryWindow(model) { Owner = this }.ShowDialog();
        RefreshSpeakers();
    }

    private void Save(SpeakerRow row)
    {
        var session = model.Store.Snapshot(SessionId);
        if (session == null || !SpeakerLabels.VoiceNumbers(session).ContainsKey(row.Voice)) return;
        var value = row.Name.Text.Trim();
        if (value == row.Saved) return;
        if (value.Length == 0 && session.EndedAt != null)
        {
            var saved = model.Store.TryResetVoiceName(SessionId, row.Voice, row.Saved);
            row.Name.Text = row.Saved = saved ? "" : row.Saved;
            ShowEditResult(saved);
            return;
        }
        row.Saved = value;
        model.RenameVoice(SessionId, row.Voice, value);
    }

    private void Filter()
    {
        var query = search.Text.Trim();
        foreach (var row in rows.Values)
            row.View.Visibility = row.Name.IsKeyboardFocusWithin || query.Length == 0 || row.Name.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Pending?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || L.F("发言人 {0}", row.Number).Contains(query, StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = rows.Values.All(r => r.View.Visibility == Visibility.Collapsed) ? Visibility.Visible : Visibility.Collapsed;
    }
}
