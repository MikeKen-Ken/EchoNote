using Flora.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Flora.App;

/// The little box for naming a speaker from the live panel. The panel never takes focus (it would
/// steal it from the meeting app), so typing needs a window of its own: it opens under the name,
/// takes the keyboard, and closes on Enter, Esc or a click elsewhere.
public sealed class SpeakerNameWindow : Window
{
    private readonly TextBox box;
    private readonly Action<string> save;
    private bool done;

    /// `at`: where to open, in screen DIPs. `save` gets the new name ("" puts 发言人 N back).
    public static void Ask(Point at, int number, string current, Action<string> save) =>
        new SpeakerNameWindow(at, number, current, save, isNew: false).Show();

    /// Prompts for a new speaker name when moving a single transcript line to a brand-new speaker.
    public static void AskNew(Point at, Action<string> save) =>
        new SpeakerNameWindow(at, 0, "", save, isNew: true).Show();

    /// Developer snapshot: the box as it opens, not shown.
    public static Window ForSnapshot(int number, string current) => new SpeakerNameWindow(new Point(0, 0), number, current, _ => { }, isNew: false);

    private SpeakerNameWindow(Point at, int number, string current, Action<string> save, bool isNew)
    {
        this.save = save;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        WindowStartupLocation = WindowStartupLocation.Manual;

        var night = Theme.NightPopupBg;
        var line = Theme.SubtitleBorder;
        var muted = Theme.NightMuted;

        box = UiText.Bind(new TextBox
        {
            Style = (Style)Application.Current.FindResource("NightField"), Tag = L.T("例如：张三、Daniel"),
            Text = current, FontSize = 14, Margin = new Thickness(0, 10, 0, 0),
        }, ("Tag", () => L.T("例如：张三、Daniel")));
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit(box.Text.Trim());
            else if (e.Key == Key.Escape) Close();
        };

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        var ok = UiText.Bind(new Button { Content = L.T("保存"), Style = (Style)Application.Current.FindResource("PrimaryBtn"), Padding = new Thickness(16, 4, 16, 4) }, ("Content", () => L.T("保存")));
        ok.Click += (_, _) => Commit(box.Text.Trim());
        var cancel = UiText.Bind(new Button { Content = L.T("取消"), Style = (Style)Application.Current.FindResource("NightBtn"), Margin = new Thickness(0, 0, 8, 0) }, ("Content", () => L.T("取消")));
        cancel.Click += (_, _) => Close();
        DockPanel.SetDock(ok, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        if (current.Length > 0)
        {
            var reset = UiText.Bind(new Button
            {
                Content = L.F("恢复为发言人 {0}", number), Style = (Style)Application.Current.FindResource("GhostBtn"),
                Foreground = muted, Margin = new Thickness(-6, 0, 0, 0),
            }, ("Content", () => L.F("恢复为发言人 {0}", number)));
            reset.Click += (_, _) => Commit("");
            DockPanel.SetDock(reset, Dock.Left);
            buttons.Children.Add(reset);
        }

        var body = new StackPanel { Width = 280 };
        body.Children.Add(UiText.Bind(new TextBlock
        {
            Text = isNew ? L.T("新建发言人") : L.F("给「发言人 {0}」起个名字", number), FontSize = 13, FontWeight = FontWeights.SemiBold,
            Foreground = Theme.NightText,
        }, ("Text", () => isNew ? L.T("新建发言人") : L.F("给「发言人 {0}」起个名字", number))));
        body.Children.Add(box);
        body.Children.Add(UiText.Bind(new TextBlock
        {
            Text = isNew ? L.T("输入新发言人的名字，这句会归到 TA 名下。") : L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。"), FontSize = 11, Foreground = muted,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
        }, ("Text", () => isNew ? L.T("输入新发言人的名字，这句会归到 TA 名下。") : L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。"))));
        body.Children.Add(buttons);
        Content = new Border
        {
            Background = night, BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(8), Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.35 },
        };

        // Under the name, kept on screen.
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, Math.Min(at.X - 8, area.Right - 320));
        Top = Math.Max(area.Top, Math.Min(at.Y - 4, area.Bottom - 200));

        Loaded += (_, _) =>
        {
            Activate();
            box.Focus();
            box.SelectAll();
        };
        // Closing deactivates the window, and a second Close() during closing throws: close once.
        Closing += (_, _) => closing = true;
        Deactivated += (_, _) => { if (!done && !closing) Close(); };
    }

    private bool closing;

    private void Commit(string name)
    {
        if (closing) return;
        done = true;
        save(name);
        Close();
    }
}

/// Shared popup menu for reassigning a single transcript line's speaker (or renaming the whole voice)
/// from either the meeting records window or the live panel (Issue #20).
public static class LineSpeakerMenu
{
    public static void Open(FrameworkElement anchor, Window owner, AppModel model, string sessionId, LineVM vm, Action onChanged)
    {
        if (model.Store.Snapshot(sessionId) is not { } session) return;
        var voices = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        AddRecognition(menu, model, session, vm, onChanged);
        menu.Items.Add(new MenuItem { Header = L.T("改这句的发言人为"), IsEnabled = false });

        foreach (var (voiceId, number) in voices.OrderBy(kv => kv.Value))
        {
            var label = LineVM.VoiceLabel(session, voiceId, number, names.GetValueOrDefault(number), mode);
            var isCurrent = !vm.IsMe && vm.Voice == voiceId;
            var item = new MenuItem
            {
                Header = isCurrent ? $"✓  {label}" : label,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            };
            var capturedVoice = voiceId;
            item.Click += (_, _) =>
            {
                if (model.ReassignLineSpeaker(sessionId, vm.Id, "them", capturedVoice))
                {
                    onChanged();
                    model.Say(L.T("已修正这句的发言人"));
                }
            };
            menu.Items.Add(item);
        }

        var meItem = new MenuItem
        {
            Header = vm.IsMe ? $"✓  {L.T("我")}" : L.T("我"),
            FontWeight = vm.IsMe ? FontWeights.SemiBold : FontWeights.Normal,
        };
        meItem.Click += (_, _) =>
        {
            if (model.ReassignLineSpeaker(sessionId, vm.Id, "me", null))
            {
                onChanged();
                model.Say(L.T("已修正这句的发言人"));
            }
        };
        menu.Items.Add(meItem);

        menu.Items.Add(new Separator());

        var newSpeakerItem = new MenuItem { Header = L.T("＋ 设为新发言人…") };
        newSpeakerItem.Click += (_, _) =>
        {
            var at = ScreenPointUnder(anchor, owner);
            SpeakerNameWindow.AskNew(at, name =>
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                if (model.ReassignLineSpeaker(sessionId, vm.Id, "them", null, name))
                {
                    onChanged();
                    model.Say(L.T("已修正这句的发言人"));
                }
            });
        };
        menu.Items.Add(newSpeakerItem);

        if (vm.Renamable && vm.Voice is { } v && vm.Number is { } num)
        {
            var renameItem = new MenuItem { Header = L.F("重命名「{0}」…", vm.Who) };
            renameItem.Click += (_, _) =>
            {
                var at = ScreenPointUnder(anchor, owner);
                SpeakerNameWindow.Ask(at, num, vm.RawName ?? "", name =>
                {
                    model.RenameVoice(sessionId, v, name);
                    onChanged();
                });
            };
            menu.Items.Add(renameItem);
        }

        menu.IsOpen = true;
    }

    internal static void AddRecognition(ContextMenu menu, AppModel model, Session session, LineVM vm, Action changed)
    {
        if (!vm.Renamable || vm.Voice is not { } voice || model.SpeakerDisplayFor(session) == SpeakerDisplayMode.NumberOnly)
            return;
        var key = voice.ToString();
        var confirmed = session.VoiceNames?.ContainsKey(key) == true;
        var guess = session.VoiceGuesses?.GetValueOrDefault(key);
        var candidate = !confirmed && guess == null ? VoiceSuggestions.For(session, model.Voices).GetValueOrDefault(voice) : null;
        var name = candidate ?? vm.RawName;
        if (string.IsNullOrWhiteSpace(name)) return;
        var id = session.Id;
        bool StillSame() => model.Store.Snapshot(id)?.Lines.Any(l =>
            l.Id == vm.Id && l.Speaker == "them" && l.Voice == voice) == true;
        void Review(bool accept)
        {
            bool ok = StillSame() && (candidate == null
                ? model.Store.TryReviewVoice(id, voice, name, accept)
                : accept ? model.Store.TryConfirmVoice(id, model.Voices, voice, candidate)
                    : model.Store.TryDismissVoiceCandidate(id, model.Voices, voice, candidate));
            changed();
            model.Say(!ok ? L.T("未保存，请重新核对发言人。") :
                accept ? L.F("已确认「{0}」", name) : L.T("已恢复编号"));
        }

        if (!confirmed)
        {
            var item = new MenuItem { Header = guess?.FromLibrary == true || candidate != null
                ? L.F("声纹相似，确认是「{0}」", name) : L.F("AI 推测，确认是「{0}」", name) };
            item.Click += (_, _) => Review(true);
            menu.Items.Add(item);
        }
        else if (model.CanEnrollVoice(id, voice) && !model.Voices.HasName(name))
        {
            // Naming someone in one meeting never implies permission to save their voiceprint.
            var remember = new MenuItem { Header = L.F("记住「{0}」的声纹", name) };
            remember.Items.Add(new MenuItem { IsEnabled = false, Header = new TextBlock { MaxWidth = 280,
                TextWrapping = TextWrapping.Wrap, Text = L.T("保存声纹特征供以后识别。已开启云同步时也会同步。") } });
            var allow = new MenuItem { Header = L.T("确认记住") };
            allow.Click += (_, _) =>
            {
                var saved = StillSame() && model.EnrollVoice(id, voice, name);
                model.Say(saved ? L.F("已记住「{0}」的声纹", name) : L.T("未保存，请重新核对发言人。"));
                changed();
            };
            remember.Items.Add(allow);
            menu.Items.Add(remember);
        }
        var reject = new MenuItem { Header = confirmed ? L.T("撤销姓名，恢复编号") : L.T("认错了，保留编号") };
        reject.Click += (_, _) => Review(false);
        menu.Items.Add(reject);
        menu.Items.Add(new Separator());
    }

    private static Point ScreenPointUnder(FrameworkElement anchor, Window owner)
    {
        var at = anchor.PointToScreen(new Point(0, anchor.ActualHeight + 2));
        if (PresentationSource.FromVisual(owner)?.CompositionTarget is { } target)
            at = target.TransformFromDevice.Transform(at);
        return at;
    }
}
