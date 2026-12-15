using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// 从会议里找词: the terms the AI's notes marked in past meetings that the glossary lacks, listed to
/// tick and add in one go (or to dismiss for good).
public sealed class GlossaryCandidatesWindow : Window
{
    private readonly MacAppModel model;
    private readonly GlossaryDismissed dismissed = new();
    private readonly StackPanel list = new();
    private readonly TextBlock empty;
    private readonly Button add = new() { Classes = { "primary" }, Padding = new Thickness(18, 6) };
    private readonly Button ignore = new() { Padding = new Thickness(16, 6) };
    private readonly List<(CheckBox Box, GlossaryCandidate Candidate)> rows = [];

    public GlossaryCandidatesWindow(MacAppModel model)
    {
        this.model = model;
        UiText.Set(this, TitleProperty, () => L.T("从会议里找词"));
        Icon = Icons.Window();
        Width = 560;
        Height = 640;
        MinWidth = 420;
        MinHeight = 360;
        Background = Palette.Ground;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var head = new StackPanel();
        head.Children.Add(UiText.Bind(new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold }, (TextBlock.TextProperty, () => L.T("从会议里找词"))));
        head.Children.Add(UiText.Bind(new TextBlock { Classes = { "helper" }, Margin = new Thickness(0, 4, 0, 12) },
            (TextBlock.TextProperty, () => L.T("AI 纪要在过往会议里标出、词库还没有的词。勾选要加入的，识别、翻译和纪要以后都按这个写法。"))));
        DockPanel.SetDock(head, Dock.Top);

        UiText.Set(ignore, ContentControl.ContentProperty, () => L.T("忽略所选"));
        ignore.Click += (_, _) => Ignore();
        add.Click += (_, _) => AddPicked();
        add.IsDefault = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 14, 0, 0), Children = { ignore, add } };
        DockPanel.SetDock(buttons, Dock.Bottom);

        empty = UiText.Bind(new TextBlock { Foreground = Palette.Grey, FontSize = 13, Margin = new Thickness(2, 24, 0, 0), IsVisible = false },
            (TextBlock.TextProperty, () => L.T("没有新的候选词")));
        Content = new DockPanel
        {
            Margin = new Thickness(20, 18, 20, 16),
            Children = { head, buttons, new ScrollViewer { Content = new StackPanel { Children = { list, empty } } } },
        };
        Render();
    }

    private void Render()
    {
        list.Children.Clear();
        rows.Clear();
        foreach (var c in GlossaryCandidates.Collect(model.Store.All, model.Glossary, dismissed.Names))
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = c.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            var detail = new List<string>();
            if (c.Heard.Count > 0) detail.Add(L.F("听成：{0}", string.Join("、", c.Heard)));
            if (c.Note.Length > 0) detail.Add(c.Note);
            detail.Add(L.F("{0} 场会议", c.Meetings));
            text.Children.Add(new TextBlock { Text = string.Join(" · ", detail), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Palette.Grey, Margin = new Thickness(0, 2, 0, 0) });
            // A spelling the transcript got wrong is the clearest win, so it starts ticked.
            var box = new CheckBox { IsChecked = c.Heard.Count > 0, Content = text, Margin = new Thickness(0, 0, 0, 12), VerticalContentAlignment = VerticalAlignment.Top };
            box.IsCheckedChanged += (_, _) => UpdateButtons();
            list.Children.Add(box);
            rows.Add((box, c));
        }
        empty.IsVisible = rows.Count == 0;
        UpdateButtons();
    }

    private List<GlossaryCandidate> Picked() => rows.Where(r => r.Box.IsChecked == true).Select(r => r.Candidate).ToList();

    private void UpdateButtons()
    {
        var n = Picked().Count;
        UiText.Set(add, ContentControl.ContentProperty, () => L.F("加入所选（{0}）", n));
        add.IsEnabled = ignore.IsEnabled = n > 0;
    }

    private void AddPicked()
    {
        var picked = Picked();
        foreach (var c in picked) model.Glossary.Learn(c.Name, c.Heard, c.Note);
        model.Say(L.F("已加入 {0} 个词", picked.Count));
        Render();
    }

    private void Ignore()
    {
        var picked = Picked();
        dismissed.Add(picked.Select(c => c.Name));
        model.Say(L.F("已忽略 {0} 个词，以后不再提示", picked.Count));
        Render();
    }
}
