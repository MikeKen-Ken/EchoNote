using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// Adds missing transcript content by hand, or pasted as 「发言人: 内容」 one per line.
public sealed class InsertLinesWindow : CardWindow<List<TranscriptInsertEntry>>
{
    private sealed record SpeakerChoice(string Speaker, int? Voice, string Label);

    public static Task<List<TranscriptInsertEntry>?> Ask(Window owner, Session session, SpeakerDisplayMode defaultDisplay) =>
        new InsertLinesWindow(session, defaultDisplay).Ask(owner);

    public static Window ForSnapshot(Session session) => new InsertLinesWindow(session, SpeakerDisplayMode.Name);

    private InsertLinesWindow(Session session, SpeakerDisplayMode defaultDisplay)
    {
        UiText.Set(this, TitleProperty, () => L.T("补录逐字稿内容"));
        var fallback = session.Lines.Count > 0 ? Math.Round((session.Lines[^1].End ?? session.Lines[^1].T) + 1.0, 0) : 0;
        var body = new StackPanel { Width = 504 };
        body.Children.Add(Heading(() => L.T("补录逐字稿内容")));
        body.Children.Add(Note(() => L.T("可手工补录中断期间遗漏的发言，支持按「发言人: 内容」每行一句批量插入，随后可重新生成 AI 纪要。"), 4, 14));

        var meta = new Grid { ColumnDefinitions = new ColumnDefinitions("145,12,*"), Margin = new Thickness(0, 0, 0, 10) };
        var timeCol = new StackPanel();
        timeCol.Children.Add(Label(() => L.T("插入时间点")));
        var timeBox = new TextBox { Text = TranscriptExport.Clock(fallback) };
        ToolTip.SetTip(timeBox, L.T("格式如 05:20 或 1:02:15（相对会议开始时间）"));
        timeCol.Children.Add(timeBox);
        meta.Children.Add(timeCol);
        var speakerCol = new StackPanel();
        Grid.SetColumn(speakerCol, 2);
        speakerCol.Children.Add(Label(() => L.T("默认发言人")));
        var choices = Choices(session, defaultDisplay);
        var speakerBox = new ComboBox
        {
            ItemsSource = choices, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<SpeakerChoice>((c, _) => new TextBlock { Text = c?.Label }),
        };
        speakerCol.Children.Add(speakerBox);
        meta.Children.Add(speakerCol);
        body.Children.Add(meta);

        var template = UiText.Bind(new CheckBox { IsChecked = true, FontSize = 12, Margin = new Thickness(0, 0, 0, 10) },
            (ContentControl.ContentProperty, () => L.T("自动识别每行「发言人: 内容」及行首时间（如 [05:20] 张三: ...）")));
        body.Children.Add(template);
        body.Children.Add(Label(() => L.T("补录文本")));
        var content = UiText.Bind(new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 136, MaxHeight = 260, VerticalContentAlignment = VerticalAlignment.Top,
        }, (TextBox.PlaceholderTextProperty, () => L.T("例如：\n张三: 刚才断电期间确定下周三发布\n李四: 我这边负责联调测试")));
        ScrollViewer.SetVerticalScrollBarVisibility(content, ScrollBarVisibility.Auto);
        body.Children.Add(content);

        void Insert()
        {
            var choice = speakerBox.SelectedItem as SpeakerChoice ?? new SpeakerChoice("them", null, "");
            var entries = TranscriptInsert.Parse(content.Text ?? "", TranscriptInsert.ParseTimestamp(timeBox.Text ?? "", fallback),
                defaultSpeaker: choice.Speaker, defaultVoice: choice.Voice, parseSpeakerPrefix: template.IsChecked == true);
            if (entries.Count > 0) Finish(entries);
        }
        var ok = Btn(() => L.T("插入逐字稿"), "primary", Insert);
        ok.IsEnabled = false;
        content.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(content.Text);
        DefaultAction = () => { if (ok.IsEnabled) Insert(); };
        body.Children.Add(Buttons(CancelButton(), ok));
        SetBody(body);
        Opened += (_, _) => content.Focus();
    }

    private static List<SpeakerChoice> Choices(Session session, SpeakerDisplayMode defaultDisplay)
    {
        var list = new List<SpeakerChoice> { new("them", null, L.T("发言人（默认）")), new("me", null, L.T("我")) };
        var mode = SpeakerLabels.DisplayModeOf(session, defaultDisplay);
        var names = SpeakerLabels.Names(session);
        foreach (var (voice, num) in SpeakerLabels.VoiceNumbers(session).OrderBy(kv => kv.Value))
            list.Add(new SpeakerChoice("them", voice, SpeakerLabels.Format(num, names.GetValueOrDefault(num), mode, n => L.F("发言人 {0}", n))));
        return list;
    }
}
