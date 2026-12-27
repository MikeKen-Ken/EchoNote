using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

public sealed record SpeakerNameResult(string Name, bool EnrollVoice);

/// Names a speaker (or a new one, for a line moved to someone not yet in the meeting): a small card
/// under the name that was clicked. Enter saves, Esc cancels; "" puts 发言人 N back.
public sealed class SpeakerNameWindow : CardWindow<SpeakerNameResult>
{
    /// Under a name near the screen's edge: moved back inside its work area.
    private void KeepOnScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return;
        var area = screen.WorkingArea;
        var size = PixelSize.FromSize(Bounds.Size, screen.Scaling);
        var x = Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - size.Width));
        var y = Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height));
        if (x != Position.X || y != Position.Y) Position = new PixelPoint(x, y);
    }

    /// `at`: where to open, in screen pixels (null: centred on `owner`).
    public static async Task<string?> Ask(Window owner, PixelPoint? at, int number, string current) =>
        (await new SpeakerNameWindow(at, number, current, isNew: false, canEnroll: false, alreadyEnrolled: false).Ask(owner))?.Name;

    public static Task<SpeakerNameResult?> AskWithEnroll(Window owner, PixelPoint? at, int number, string current, bool canEnroll, bool alreadyEnrolled) =>
        new SpeakerNameWindow(at, number, current, isNew: false, canEnroll: canEnroll, alreadyEnrolled: alreadyEnrolled).Ask(owner);

    public static async Task<string?> AskNew(Window owner, PixelPoint? at) =>
        (await new SpeakerNameWindow(at, 0, "", isNew: true, canEnroll: false, alreadyEnrolled: false).Ask(owner))?.Name;

    public static Window ForSnapshot(int number, string current) =>
        new SpeakerNameWindow(null, number, current, isNew: false, canEnroll: true, alreadyEnrolled: false);

    private SpeakerNameWindow(PixelPoint? at, int number, string current, bool isNew, bool canEnroll, bool alreadyEnrolled)
    {
        if (at is { } p)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(p.X - 26, p.Y - 16);
        }
        var body = new StackPanel { Width = 290 };
        body.Children.Add(UiText.Bind(new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold },
            (TextBlock.TextProperty, () => isNew ? L.T("新建发言人") : L.F("给「发言人 {0}」起个名字", number))));
        var box = UiText.Bind(new TextBox { Text = current, FontSize = 14, Margin = new Thickness(0, 10, 0, 0) },
            (TextBox.PlaceholderTextProperty, () => L.T("例如：张三、Daniel")));
        body.Children.Add(box);
        body.Children.Add(Note(() => isNew ? L.T("输入新发言人的名字，这句会归到 TA 名下。") : L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。"), 6));

        CheckBox? enrollCheck = null;
        if (!isNew && canEnroll)
        {
            enrollCheck = new CheckBox
            {
                Content = MacL10n.T("记住声纹（跨会议自动识别）"),
                IsChecked = alreadyEnrolled,
                FontSize = 12,
                Margin = new Thickness(0, 10, 0, 0),
            };
            body.Children.Add(enrollCheck);
        }

        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        var ok = Btn(() => L.T("保存"), "primary", () =>
            Finish(new SpeakerNameResult((box.Text ?? "").Trim(), enrollCheck?.IsChecked == true)));
        ok.Padding = new Thickness(16, 4);
        ok.IsDefault = true;
        var cancel = CancelButton();
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.Padding = new Thickness(14, 4);
        DockPanel.SetDock(ok, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        if (current.Length > 0)
        {
            var reset = Btn(() => L.F("恢复为发言人 {0}", number), "ghost", () => Finish(new SpeakerNameResult("", false)));
            reset.Classes.Add("muted");
            reset.Margin = new Thickness(-6, 0, 0, 0);
            DockPanel.SetDock(reset, Dock.Left);
            buttons.Children.Add(reset);
        }
        body.Children.Add(buttons);
        SetBody(body, 16);
        Opened += (_, _) =>
        {
            if (TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" })
            {
                KeepOnScreen();
                MacWindows.ActivateApp();
                Activate();
                Deactivated += (_, _) => { if (IsVisible) Finish(default); };
            }
            box.Focus();
            box.SelectAll();
        };
    }
}

/// The menu on a transcript line's speaker: move the line to another speaker, to 我, to a new
/// speaker, or rename the voice (records window and live panel).
public static class LineSpeakerMenu
{
    public static void Open(Control anchor, Window owner, MacAppModel model, string sessionId, LineVM vm, Action onChanged)
    {
        if (model.Store.Snapshot(sessionId) is not { } session) return;
        var voices = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var mode = model.SpeakerDisplayFor(session);
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = L.T("改这句的发言人为"), IsEnabled = false });
        void Moved(bool ok)
        {
            if (!ok) return;
            onChanged();
            model.Say(L.T("已修正这句的发言人"));
        }
        foreach (var (voiceId, number) in voices.OrderBy(kv => kv.Value))
        {
            var label = SpeakerLabels.Format(number, names.GetValueOrDefault(number), mode, num => L.F("发言人 {0}", num));
            var current = !vm.IsMe && vm.Voice == voiceId;
            var item = new MenuItem { Header = current ? $"✓  {label}" : label, FontWeight = current ? FontWeight.SemiBold : FontWeight.Normal };
            var v = voiceId;
            item.Click += (_, _) => Moved(model.ReassignLineSpeaker(sessionId, vm.Id, "them", v));
            menu.Items.Add(item);
        }
        var me = new MenuItem { Header = vm.IsMe ? $"✓  {L.T("我")}" : L.T("我"), FontWeight = vm.IsMe ? FontWeight.SemiBold : FontWeight.Normal };
        me.Click += (_, _) => Moved(model.ReassignLineSpeaker(sessionId, vm.Id, "me", null));
        menu.Items.Add(me);
        menu.Items.Add(new Separator());
        var fresh = new MenuItem { Header = L.T("＋ 设为新发言人…") };
        fresh.Click += (_, _) => _ = AddNewSpeakerAsync();
        async Task AddNewSpeakerAsync()
        {
            var name = await SpeakerNameWindow.AskNew(owner, Under(anchor));
            if (!string.IsNullOrWhiteSpace(name)) Moved(model.ReassignLineSpeaker(sessionId, vm.Id, "them", null, name));
        }
        menu.Items.Add(fresh);
        if (vm.Renamable && vm.Voice is { } voice && vm.Number is { } num)
        {
            var rename = new MenuItem { Header = L.F("重命名「{0}」…", vm.Who) };
            rename.Click += (_, _) => _ = RenameAndMaybeEnrollAsync();
            async Task RenameAndMaybeEnrollAsync()
            {
                var canEnroll = model.CanEnrollVoice(sessionId, voice);
                var enrolled = !string.IsNullOrWhiteSpace(vm.RawName) && model.Voices.HasName(vm.RawName);
                if (await SpeakerNameWindow.AskWithEnroll(owner, Under(anchor), num, vm.RawName ?? "", canEnroll, enrolled) is not { } res)
                    return;
                model.RenameVoice(sessionId, voice, res.Name);
                if (res.EnrollVoice && res.Name.Length > 0 && model.EnrollVoice(sessionId, voice, res.Name))
                    model.Say(L.F("已记住「{0}」的声纹", res.Name));
                onChanged();
            }
            menu.Items.Add(rename);
        }
        menu.Open(anchor);
    }

    private static PixelPoint? Under(Control anchor) => anchor.PointToScreen(new Point(0, anchor.Bounds.Height + 2));
}
