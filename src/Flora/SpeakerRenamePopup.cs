using Flora.Localization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Flora.App;

/// Lightweight Popup-based speaker rename card (replacing the legacy SpeakerNameWindow)
/// with optional one-step voiceprint enrollment checkbox.
public static class SpeakerRenamePopup
{
    public static void Open(
        FrameworkElement anchor,
        int number,
        string current,
        bool canEnrollVoice,
        Action<string, bool> save,
        bool isNew = false)
    {
        var popup = BuildPopup(anchor, number, current, canEnrollVoice, save, isNew);
        popup.IsOpen = true;
    }

    internal static Popup BuildPopup(
        FrameworkElement? anchor,
        int number,
        string current,
        bool canEnrollVoice,
        Action<string, bool> save,
        bool isNew = false)
    {
        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = anchor != null ? PlacementMode.Bottom : PlacementMode.Center,
            StaysOpen = false,
            AllowsTransparency = true,
            VerticalOffset = 4,
        };

        var box = UiText.Bind(new TextBox
        {
            Style = (Style)Application.Current.FindResource("NightField"),
            Tag = L.T("例如：张三、Daniel"),
            Text = current,
            FontSize = 14,
            Margin = new Thickness(0, 10, 0, 0),
        }, ("Tag", () => L.T("例如：张三、Daniel")));

        CheckBox? enrollCheck = null;
        if (!isNew && canEnrollVoice)
        {
            enrollCheck = UiText.Bind(new CheckBox
            {
                Content = L.T("同时记住 TA 的声纹（跨会议自动识别）"),
                Foreground = Theme.NightText,
                FontSize = 12,
                Margin = new Thickness(0, 10, 0, 0),
                IsChecked = false,
            }, ("Content", () => L.T("同时记住 TA 的声纹（跨会议自动识别）")));
        }

        var committed = false;
        void Commit(string name)
        {
            if (committed) return;
            committed = true;
            var enroll = enrollCheck?.IsChecked == true && !string.IsNullOrWhiteSpace(name);
            popup.IsOpen = false;
            save(name, enroll);
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; Commit(box.Text.Trim()); }
            else if (e.Key == Key.Escape) { e.Handled = true; popup.IsOpen = false; }
        };

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        var ok = UiText.Bind(new Button
        {
            Content = L.T("保存"),
            Style = (Style)Application.Current.FindResource("PrimaryBtn"),
            Padding = new Thickness(16, 4, 16, 4),
        }, ("Content", () => L.T("保存")));
        ok.Click += (_, _) => Commit(box.Text.Trim());

        var cancel = UiText.Bind(new Button
        {
            Content = L.T("取消"),
            Style = (Style)Application.Current.FindResource("NightBtn"),
            Margin = new Thickness(0, 0, 8, 0),
        }, ("Content", () => L.T("取消")));
        cancel.Click += (_, _) => popup.IsOpen = false;

        DockPanel.SetDock(ok, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        if (!isNew && current.Length > 0)
        {
            var reset = UiText.Bind(new Button
            {
                Content = L.F("恢复为发言人 {0}", number),
                Style = (Style)Application.Current.FindResource("GhostBtn"),
                Foreground = Theme.NightMuted,
                Margin = new Thickness(-6, 0, 0, 0),
            }, ("Content", () => L.F("恢复为发言人 {0}", number)));
            reset.Click += (_, _) => Commit("");
            DockPanel.SetDock(reset, Dock.Left);
            buttons.Children.Add(reset);
        }

        var body = new StackPanel { Width = 300 };
        body.Children.Add(UiText.Bind(new TextBlock
        {
            Text = isNew ? L.T("新建发言人") : L.F("给「发言人 {0}」起个名字", number),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.NightText,
        }, ("Text", () => isNew ? L.T("新建发言人") : L.F("给「发言人 {0}」起个名字", number))));
        body.Children.Add(box);
        body.Children.Add(UiText.Bind(new TextBlock
        {
            Text = isNew ? L.T("输入新发言人的名字，这句会归到 TA 名下。") : L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。"),
            FontSize = 11,
            Foreground = Theme.NightMuted,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        }, ("Text", () => isNew ? L.T("输入新发言人的名字，这句会归到 TA 名下。") : L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。"))));
        if (enrollCheck != null) body.Children.Add(enrollCheck);
        body.Children.Add(buttons);

        var card = new Border
        {
            Background = Theme.NightPopupBg,
            BorderBrush = Theme.SubtitleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(8),
            Child = body,
            Effect = Theme.CreateCardShadow(16, 2, 0.35),
        };
        popup.Child = card;
        popup.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        return popup;
    }
}

/// Shared popup menu for reassigning a single transcript line's speaker (or renaming + 1-step enrolling).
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
            Placement = PlacementMode.Bottom,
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
            SpeakerRenamePopup.Open(anchor, 0, "", canEnrollVoice: false, (name, _) =>
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                if (model.ReassignLineSpeaker(sessionId, vm.Id, "them", null, name))
                {
                    onChanged();
                    model.Say(L.T("已修正这句的发言人"));
                }
            }, isNew: true);
        };
        menu.Items.Add(newSpeakerItem);

        if (vm.Renamable && vm.Voice is { } v && vm.Number is { } num)
        {
            var canEnroll = model.CanEnrollVoice(sessionId, v);
            var renameItem = new MenuItem { Header = L.F("重命名「{0}」…", vm.Who) };
            renameItem.Click += (_, _) =>
            {
                SpeakerRenamePopup.Open(anchor, num, vm.RawName ?? "", canEnrollVoice: canEnroll, (name, enroll) =>
                {
                    model.RenameVoice(sessionId, v, name);
                    if (enroll && !string.IsNullOrWhiteSpace(name))
                    {
                        var enrolled = model.EnrollVoice(sessionId, v, name);
                        model.Say(enrolled ? L.F("已改名为「{0}」并记住 TA 的声纹", name) : L.F("已改名为「{0}」", name));
                    }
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
            var item = new MenuItem
            {
                Header = guess?.FromLibrary == true || candidate != null
                    ? L.F("声纹相似，确认是「{0}」", name)
                    : L.F("AI 推测，确认是「{0}」", name)
            };
            item.Click += (_, _) => Review(true);
            menu.Items.Add(item);
        }
        else if (model.CanEnrollVoice(id, voice) && !model.Voices.HasName(name))
        {
            var remember = new MenuItem { Header = L.F("记住「{0}」的声纹", name) };
            remember.Items.Add(new MenuItem
            {
                IsEnabled = false,
                Header = new TextBlock
                {
                    MaxWidth = 280,
                    TextWrapping = TextWrapping.Wrap,
                    Text = L.T("保存声纹特征供以后识别。已开启云同步时也会同步。")
                }
            });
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
}
