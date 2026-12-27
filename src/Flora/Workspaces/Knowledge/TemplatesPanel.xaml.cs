using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Flora.Localization;

namespace Flora.App.Workspaces.Knowledge;

/// Notes Template Center panel inside KnowledgeReviewWorkspace (replaces TemplateWindow).
public partial class TemplatesPanel : UserControl
{
    private static readonly (string Style, string Name)[] Styles =
        [("dot", "普通列表"), ("check", "已确定（对勾）"), ("todo", "待办（方框）"), ("warn", "风险 / 问题（提醒）")];

    private AppModel? model;
    private NoteTemplate current = new();
    private NoteTemplate? draft;

    public TemplatesPanel() => InitializeComponent();

    public void Bind(AppModel appModel, string? selectId = null)
    {
        model = appModel;
        current = NoteTemplates.Find(selectId ?? model.Settings.DefaultTemplateId, model.MyTemplates);
        Show(current);
    }

    private void RenderList()
    {
        if (model == null) return;
        ListHost.Children.Clear();
        foreach (var group in model.Templates.GroupBy(t => t.Category))
        {
            ListHost.Children.Add(new TextBlock
            {
                Text = group.All(t => t.BuiltIn) || group.Key == "我的模板" ? L.T(group.Key) : group.Key,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Grey2,
                Margin = new Thickness(6, 10, 0, 4),
            });
            foreach (var t in group) ListHost.Children.Add(Row(t));
        }
    }

    private UIElement Row(NoteTemplate t)
    {
        var selected = t.Id == current.Id;
        var name = new DockPanel();
        if (model != null && t.Id == model.Settings.DefaultTemplateId)
        {
            var badge = new Border
            {
                Background = Theme.PrimarySoft,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 0, 6, 1),
                Child = new TextBlock { Text = L.T("默认"), FontSize = 10, Foreground = Theme.Primary, FontWeight = FontWeights.SemiBold },
            };
            DockPanel.SetDock(badge, Dock.Right);
            name.Children.Add(badge);
        }
        name.Children.Add(new TextBlock { Text = t.BuiltIn ? L.T(t.Name) : t.Name, FontSize = 13, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });

        var body = new StackPanel();
        body.Children.Add(name);
        body.Children.Add(new TextBlock
        {
            Text = t.Description.Length > 0 ? (t.BuiltIn ? L.T(t.Description) : t.Description) : L.F("{0} 个部分", t.Sections.Count),
            FontSize = 11,
            Foreground = Theme.Grey2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0),
        });
        var row = new Border { Background = selected ? Theme.PrimarySoft : Brushes.Transparent, CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 1, 4, 1), Cursor = System.Windows.Input.Cursors.Hand, Child = body };
        row.MouseLeftButtonUp += (_, _) => Show(t);
        return row;
    }

    private void Show(NoteTemplate t)
    {
        if (model == null) return;
        current = t;
        draft = t.BuiltIn ? null : Clone(t);
        var mine = draft != null;
        NameText.Text = t.BuiltIn ? L.T(t.Name) : t.Name;
        NameText.Visibility = mine ? Visibility.Collapsed : Visibility.Visible;
        NameBox.Text = t.Name;
        NameBox.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        CategoryText.Text = t.BuiltIn ? L.F("内置 · {0}", L.T(t.Category)) : L.T("我的模板");
        SavedText.Text = "";
        var isDefault = t.Id == model.Settings.DefaultTemplateId;
        DefaultBtn.Content = isDefault ? L.T("✓ 当前默认") : L.T("设为默认");
        DefaultBtn.IsEnabled = !isDefault;
        SaveBtn.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.Visibility = mine ? Visibility.Visible : Visibility.Collapsed;
        CopyBtn.Content = mine ? L.T("复制一份") : L.T("复制为我的模板");
        RenderList();
        RenderDetail();
    }

    private static NoteTemplate Clone(NoteTemplate t) => new()
    {
        Id = t.Id,
        Name = t.Name,
        Category = t.Category,
        Description = t.Description,
        Focus = t.Focus,
        Topics = t.Topics,
        Fishbone = t.Fishbone,
        Terms = t.Terms,
        Sections = t.Sections.Select(s => s.Clone()).ToList(),
    };

    private void RenderDetail()
    {
        DetailHost.Children.Clear();
        var t = draft ?? current;
        var mine = draft != null;
        if (t.BuiltIn)
        {
            var display = Clone(t);
            display.Name = L.T(t.Name);
            display.Description = L.T(t.Description);
            display.Focus = L.T(t.Focus);
            foreach (var section in display.Sections)
            {
                section.Title = L.T(section.Title);
                section.Instruction = L.T(section.Instruction);
            }
            t = display;
        }

        var about = Card(L.T("说明"));
        about.Children.Add(mine ? Field(t.Description, v => t.Description = v, L.T("一句话说明这个模板适合什么会议")) : new TextBlock { Text = t.Description, TextWrapping = TextWrapping.Wrap, FontSize = 13.5 });
        about.Children.Add(new TextBlock { Text = L.T("关注重点"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
        about.Children.Add(mine ? Field(t.Focus, v => t.Focus = v, L.T("例如：每条风险都要写清影响和负责人"), multi: true) : new TextBlock { Text = t.Focus.Length > 0 ? t.Focus : "—", TextWrapping = TextWrapping.Wrap, Foreground = Theme.Grey });

        var opts = Card(L.T("固定部分"));
        opts.Children.Add(Toggle(L.T("议题时间线"), t.Topics, v => t.Topics = v, mine));
        opts.Children.Add(Toggle(L.T("原因分析"), t.Fishbone, v => t.Fishbone = v, mine));
        opts.Children.Add(Toggle(L.T("人名与术语"), t.Terms, v => t.Terms = v, mine));

        var parts = Card(L.F("纪要包含 · {0} 个部分", t.Sections.Count));
        for (var i = 0; i < t.Sections.Count; i++) parts.Children.Add(SectionRow(t, i, mine));
        if (mine)
        {
            var add = new Button { Content = L.T("＋ 添加一个部分"), Style = (Style)FindResource("Btn"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
            add.Click += (_, _) =>
            {
                var n = 1;
                while (t.Sections.Any(s => s.Key == $"part{n}")) n++;
                t.Sections.Add(new TemplateSection { Key = $"part{n}", Title = L.T("新的部分"), Instruction = L.T("要写什么，一句话说清") });
                RenderDetail();
            };
            parts.Children.Add(add);
        }
    }

    private UIElement SectionRow(NoteTemplate t, int index, bool mine)
    {
        var s = t.Sections[index];
        var box = new StackPanel();
        if (!mine)
        {
            box.Children.Add(new TextBlock { Text = s.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            box.Children.Add(new TextBlock { Text = s.Instruction, FontSize = 12, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        }
        else
        {
            var head = new DockPanel();
            var del = new Button { Content = L.T("删除"), Style = (Style)FindResource("DeleteBtn"), Padding = new Thickness(8, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
            del.Click += (_, _) => { t.Sections.RemoveAt(index); RenderDetail(); };
            DockPanel.SetDock(del, Dock.Right);
            head.Children.Add(del);
            head.Children.Add(Field(s.Title, v => s.Title = v, L.T("这一部分的标题")));
            box.Children.Add(head);
            box.Children.Add(Field(s.Instruction, v => s.Instruction = v, L.T("AI 在这里写什么（一句话）"), top: 6));
            var opts = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var style = new ComboBox { MinWidth = 150, Margin = new Thickness(0, 0, 12, 0) };
            foreach (var (key, name) in Styles)
            {
                var item = new ComboBoxItem { Content = L.T(name), Tag = key };
                style.Items.Add(item);
                if (key == s.Style) style.SelectedItem = item;
            }
            style.SelectionChanged += (_, _) => s.Style = (style.SelectedItem as ComboBoxItem)?.Tag as string ?? "dot";
            opts.Children.Add(style);
            opts.Children.Add(Switch(L.T("带负责人"), s.Owner, v => s.Owner = v));
            opts.Children.Add(Switch(L.T("带截止日期"), s.Due, v => s.Due = v));
            box.Children.Add(opts);
        }
        return new Border { Background = Theme.FieldBg, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 6, 0, 0), Child = box };
    }

    private StackPanel Card(string title)
    {
        var inner = new StackPanel();
        inner.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Overline") });
        DetailHost.Children.Add(new Border { Style = (Style)FindResource("Panel"), Child = inner });
        return inner;
    }

    private TextBox Field(string value, Action<string> set, string hint, bool multi = false, double top = 0)
    {
        var box = new TextBox { Style = (Style)FindResource("Field"), Tag = hint, Text = value, Margin = new Thickness(0, top, 0, 0), TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap, AcceptsReturn = multi, MinHeight = multi ? 58 : 0 };
        box.TextChanged += (_, _) => set(box.Text);
        return box;
    }

    private CheckBox Switch(string label, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = label, IsChecked = value, Style = (Style)FindResource("Switch"), Margin = new Thickness(0, 4, 14, 0), FontSize = 12.5 };
        c.Click += (_, _) => set(c.IsChecked == true);
        return c;
    }

    private UIElement Toggle(string title, bool value, Action<bool> set, bool editable)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var sw = new CheckBox { IsChecked = value, Style = (Style)FindResource("Switch"), IsEnabled = editable };
        sw.Click += (_, _) => set(sw.IsChecked == true);
        DockPanel.SetDock(sw, Dock.Right);
        row.Children.Add(sw);
        row.Children.Add(new TextBlock { Text = title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private void Default_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        model.Settings.DefaultTemplateId = current.Id;
        model.SaveSettings();
        Show(current);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var source = draft ?? current;
        var copy = source.CopyAsMine(source.BuiltIn ? source.Name + L.T("（我的）") : source.Name + L.T(" 副本"));
        model.MyTemplates.Add(copy);
        model.SaveTemplates();
        Show(copy);
        SavedText.Text = L.T("已复制，可以修改了");
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var blank = new NoteTemplate
        {
            Id = "my-" + Guid.NewGuid().ToString("N")[..8],
            Name = L.T("新模板"),
            Sections = [new() { Key = "conclusions", Title = L.T("决策与结论"), Style = "check", Instruction = L.T("会上明确定下来的事项，每条一句") }],
        };
        model.MyTemplates.Add(blank);
        model.SaveTemplates();
        Show(blank);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || draft == null) return;
        draft.Name = NameBox.Text.Trim() is { Length: > 0 } n ? n : L.T("未命名模板");
        draft.Sections = draft.Sections.Where(s => s.Title.Trim().Length > 0).ToList();
        var i = model.MyTemplates.FindIndex(t => t.Id == draft.Id);
        if (i >= 0) model.MyTemplates[i] = draft;
        model.SaveTemplates();
        Show(draft);
        SavedText.Text = L.T("✓ 已保存，之后整理纪要就按它来");
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || draft == null) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.F("删除模板「{0}」？", current.Name), L.T("正在用这个模板的会议会改用默认模板，已经写好的纪要不受影响。"), L.T("删除"), danger: true)) return;
        model.MyTemplates.RemoveAll(t => t.Id == current.Id);
        model.SaveTemplates();
        Show(NoteTemplates.Find(model.Settings.DefaultTemplateId, model.MyTemplates));
    }
}
