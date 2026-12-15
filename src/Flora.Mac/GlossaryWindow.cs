using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

/// The glossary (the Windows app's GlossaryWindow): names, products and terms the user wants heard,
/// written and translated their way. Left the list (searchable), right one term with a box to try
/// the corrections on.
public sealed class GlossaryWindow : Window
{
    private readonly MacAppModel model;
    private GlossaryTerm current = new();
    private bool loading;
    private bool dirty;

    private readonly TextBox searchBox = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly StackPanel listHost = new();
    private readonly TextBlock countText = new() { Classes = { "helper" }, Margin = new Thickness(2, 8, 0, 0) };
    private readonly TextBlock titleText = new() { FontSize = 22, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock savedText = new() { FontSize = 12, Foreground = Palette.OnAir, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button deleteBtn = new() { Classes = { "deleteText" } };
    private readonly Button saveBtn = new() { Classes = { "primary" }, MinWidth = 72 };
    private readonly TextBox textBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox misheardBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox translationBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox noteBox = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly AutoCompleteBox groupBox = new() { Margin = new Thickness(0, 6, 0, 0), MinimumPrefixLength = 0, FilterMode = AutoCompleteFilterMode.Contains };
    private readonly CheckBox enabledBox = new() { Classes = { "switch" }, Margin = new Thickness(0, 18, 0, 0) };
    private readonly CheckBox exactBox = new() { Classes = { "switch" }, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBox tryBox = new();
    private readonly TextBlock tryResult = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 10, 0, 0) };
    private readonly TextBlock tryFixes = new() { Classes = { "helper" } };

    public GlossaryWindow(MacAppModel model, string? addText = null)
    {
        this.model = model;
        UiText.Set(this, TitleProperty, () => L.F("{0} · 词库", Brand.Name));
        Icon = Icons.Window();
        Width = 960;
        Height = 680;
        MinWidth = 780;
        MinHeight = 520;
        Background = Palette.Ground;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Content = Build();

        model.Glossary.Changed += OnGlossaryChanged;
        L.Changed += Refresh;
        Closed += (_, _) =>
        {
            model.Glossary.Changed -= OnGlossaryChanged;
            L.Changed -= Refresh;
        };
        var first = model.Glossary.Terms.FirstOrDefault();
        if (addText != null) Pick(new GlossaryTerm { Text = addText });
        else if (first != null) Pick(first);
        else Pick(new GlossaryTerm());
    }

    private Control Build()
    {
        static TextBlock Text(Func<string> text, string? cls = null, double top = 0, bool strong = false)
        {
            var t = UiText.Bind(new TextBlock { Margin = new Thickness(0, top, 0, 0), FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap },
                (TextBlock.TextProperty, text));
            if (cls != null) t.Classes.Add(cls);
            return t;
        }
        static T Hint<T>(T box, Func<string> hint) where T : TextBox => UiText.Bind(box, (TextBox.PlaceholderTextProperty, hint));

        // The terms
        Hint(searchBox, () => L.T("搜索词条"));
        searchBox.TextChanged += (_, _) => RenderList();
        var head = new StackPanel { Margin = new Thickness(2, 0, 8, 10) };
        head.Children.Add(UiText.Bind(new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold }, (TextBlock.TextProperty, () => L.T("词库"))));
        head.Children.Add(Text(() => L.T("人名、产品名、行业术语：识别、翻译和纪要都按这里的写法来。"), "helper"));
        head.Children.Add(searchBox);
        DockPanel.SetDock(head, Dock.Top);

        Button Wide(Func<string> text, string? cls, Action click)
        {
            var b = UiText.Bind(new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center }, (ContentControl.ContentProperty, text));
            if (cls != null) b.Classes.Add(cls);
            b.Click += (_, _) => click();
            return b;
        }
        var importBtn = Wide(() => L.T("导入"), null, () => _ = Import());
        var exportBtn = Wide(() => L.T("导出"), null, () => _ = Export());
        Grid.SetColumn(exportBtn, 2);
        var bottom = new StackPanel
        {
            Margin = new Thickness(2, 10, 8, 0), Spacing = 8,
            Children =
            {
                Wide(() => L.T("＋ 添加词条"), "primary", () => { if (ConfirmLeave()) Pick(new GlossaryTerm()); }),
                Wide(() => L.T("从会议里找词"), null, () => new GlossaryCandidatesWindow(model).ShowDialog(this)),
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*"), Children = { importBtn, exportBtn } },
                countText,
            },
        };
        DockPanel.SetDock(bottom, Dock.Bottom);
        var side = new Border
        {
            Background = Palette.Surface, BorderBrush = Palette.Line, BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new DockPanel { Margin = new Thickness(16, 18, 8, 14), Children = { head, bottom, new ScrollViewer { Content = listHost } } },
        };

        // One term
        UiText.Set(deleteBtn, ContentControl.ContentProperty, () => L.T("删除"));
        UiText.Set(saveBtn, ContentControl.ContentProperty, () => L.T("保存"));
        deleteBtn.Click += async (_, _) => await Delete();
        saveBtn.Click += (_, _) => Save();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0), Children = { deleteBtn, saveBtn } };
        DockPanel.SetDock(actions, Dock.Right);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 14), Children = { actions, new StackPanel { Children = { titleText, savedText } } } };
        DockPanel.SetDock(top, Dock.Top);

        Hint(textBox, () => L.T("比如：伊丽静、Kubernetes、网关"));
        Hint(misheardBox, () => L.T("比如：毕丽静、伊利静"));
        Hint(translationBox, () => L.T("比如：gateway; ja=ゲートウェイ"));
        Hint(noteBox, () => L.T("比如：支付请求的入口服务（写纪要时 AI 会参考）"));
        UiText.Set(enabledBox, ContentControl.ContentProperty, () => L.T("启用这个词条"));
        UiText.Set(exactBox, ContentControl.ContentProperty, () => L.T("只替换列出的写法，不按读音猜"));
        foreach (var box in new[] { textBox, misheardBox, translationBox, noteBox }) box.TextChanged += (_, _) => FieldChanged();
        groupBox.TextChanged += (_, _) => FieldChanged();
        enabledBox.IsCheckedChanged += (_, _) => FieldChanged();
        exactBox.IsCheckedChanged += (_, _) => FieldChanged();
        var fields = new StackPanel
        {
            Children =
            {
                Text(() => L.T("正确写法"), strong: true), textBox,
                Text(() => L.T("常被听成"), top: 16, strong: true), misheardBox,
                Text(() => L.T("识别成这些写法时，一律改成正确写法。多个用逗号分隔。"), "helper"),
                Text(() => L.T("译法"), top: 16, strong: true), translationBox,
                Text(() => L.T("翻译时固定这样译。直接写的是英文译法，其他语言写成「ja=…」，用分号隔开。"), "helper"),
                Text(() => L.T("说明"), top: 16, strong: true), noteBox,
                Text(() => L.T("分组"), top: 16, strong: true), groupBox,
                Text(() => L.T("留空就是通用词条，所有会议都用。填一个分组名（如「支付项目」），可以在左侧分组标题上设置只在哪些模板的会议里用。"), "helper"),
                enabledBox, exactBox,
                Text(() => L.T("默认还会按读音纠正：两个字的词要读音完全相同，三个字以上可以有 zh/z、n/l、前后鼻音这类口音差别。"), "helper"),
            },
        };
        Hint(tryBox, () => L.T("输入一句识别出来的话，看看会被改成什么"));
        tryBox.TextChanged += (_, _) => RenderTry();
        var tryCard = new StackPanel { Children = { Text(() => L.T("试一试"), "overline"), tryBox, tryResult, tryFixes } };
        var cards = new StackPanel
        {
            Margin = new Thickness(0, 0, 8, 0), Spacing = 12,
            Children = { new Border { Classes = { "panel" }, Child = fields }, new Border { Classes = { "panel" }, Child = tryCard } },
        };
        var main = new DockPanel { Margin = new Thickness(28, 20, 24, 16), Children = { top, new ScrollViewer { Content = cards } } };
        Grid.SetColumn(main, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("300,*"), Children = { side, main } };
    }

    private void OnGlossaryChanged() => Dispatcher.UIThread.Post(() => { RenderList(); RenderTry(); });

    private void Refresh()
    {
        RenderList();
        RenderTitle();
        RenderTry();
    }

    private bool IsNew => model.Glossary.Terms.All(t => t.Id != current.Id);

    private void Pick(GlossaryTerm t)
    {
        current = t.Clone();
        loading = true;
        textBox.Text = current.Text;
        misheardBox.Text = string.Join("，", current.Misheard);
        translationBox.Text = GlossaryTerm.FormatTranslations(current.Translations);
        noteBox.Text = current.Note;
        enabledBox.IsChecked = current.Enabled;
        exactBox.IsChecked = current.ExactOnly;
        groupBox.ItemsSource = model.Glossary.Groups.ToList();
        groupBox.Text = current.Group;
        loading = false;
        dirty = false;
        savedText.Text = "";
        RenderTitle();
        RenderList();
        RenderTry();
        if (current.Text.Length == 0) Dispatcher.UIThread.Post(() => textBox.Focus(), DispatcherPriority.Loaded);
    }

    private void RenderTitle()
    {
        titleText.Text = current.Text.Length > 0 ? current.Text : L.T("新词条");
        deleteBtn.IsVisible = !IsNew;
        saveBtn.IsEnabled = (textBox.Text ?? "").Trim().Length > 0;
    }

    private void RenderList()
    {
        var all = model.Glossary.Terms;
        var q = (searchBox.Text ?? "").Trim();
        var shown = all.Where(t => q.Length == 0 || t.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
                                   || t.Misheard.Any(m => m.Contains(q, StringComparison.OrdinalIgnoreCase))
                                   || t.Note.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Text, StringComparer.CurrentCulture).ToList();
        listHost.Children.Clear();
        if (all.Count == 0)
            listHost.Children.Add(new TextBlock
            {
                Text = L.T("还没有词条。把常被认错的人名、产品名、术语加进来，以后的会议都会自动纠正。"),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Palette.Grey2, Margin = new Thickness(6, 12, 8, 0),
            });
        var groups = shown.GroupBy(t => t.Group).OrderBy(g => g.Key.Length == 0 ? 0 : 1).ThenBy(g => g.Key, StringComparer.CurrentCulture).ToList();
        foreach (var group in groups)
        {
            // Only 通用 terms: no headers needed.
            if (groups.Count > 1 || group.Key.Length > 0) listHost.Children.Add(Header(group.Key));
            foreach (var t in group) listHost.Children.Add(Row(t));
        }
        countText.Text = L.F("共 {0} 个词条", all.Count);
    }

    /// A group's header: its name and where it counts; a click on a named group sets that.
    private Control Header(string group)
    {
        var where = group.Length == 0 ? L.T("所有会议") : ScopeText(group);
        var panel = new DockPanel { Margin = new Thickness(6, 12, 6, 4) };
        if (group.Length > 0)
        {
            var set = new TextBlock { Text = L.T("设置"), FontSize = 11, Foreground = Palette.Primary, Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center };
            set.PointerReleased += async (_, _) => await EditScope(group);
            DockPanel.SetDock(set, Dock.Right);
            panel.Children.Add(set);
        }
        var name = new TextBlock
        {
            Text = (group.Length == 0 ? L.T("通用") : group) + " · " + where, FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Grey2, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(name, where);
        panel.Children.Add(name);
        return panel;
    }

    private string ScopeText(string group)
    {
        var ids = model.Glossary.TemplatesOf(group);
        if (ids.Count == 0) return L.T("所有会议");
        var names = ids.Select(id => model.Templates.FirstOrDefault(t => t.Id == id) is { } t ? (t.BuiltIn ? L.T(t.Name) : t.Name) : null)
            .Where(n => n != null).ToList();
        return names.Count == 0 ? L.T("所有会议") : L.F("只在：{0}", string.Join("、", names));
    }

    private async Task EditScope(string group)
    {
        if (await GroupScopeWindow.Ask(this, group, model.Templates, model.Glossary.TemplatesOf(group)) is { } chosen)
            model.Glossary.SetTemplates(group, chosen);
    }

    private Control Row(GlossaryTerm t)
    {
        var selected = t.Id == current.Id;
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = t.Text, FontSize = 13, FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, Foreground = t.Enabled ? Palette.Ink : Palette.Grey2,
        });
        var detail = new List<string>();
        if (!t.Enabled) detail.Add(L.T("已停用"));
        if (t.Misheard.Count > 0) detail.Add(L.F("常被听成 {0}", string.Join("、", t.Misheard)));
        if (t.TranslationFor("en") is { } en) detail.Add(en);
        if (detail.Count > 0)
            body.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", detail), FontSize = 11, Foreground = Palette.Grey2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
            });
        var row = new Border
        {
            Background = selected ? Palette.PrimarySoft : Brushes.Transparent, CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 7), Margin = new Thickness(0, 1, 6, 1), Cursor = new Cursor(StandardCursorType.Hand), Child = body,
        };
        row.PointerEntered += (_, _) => { if (t.Id != current.Id) row.Background = Palette.Ground; };
        row.PointerExited += (_, _) => { if (t.Id != current.Id) row.Background = Brushes.Transparent; };
        row.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left && ConfirmLeave()) Pick(t); };
        return row;
    }

    /// Unsaved edits: save them rather than lose them.
    private bool ConfirmLeave()
    {
        if (!dirty || (textBox.Text ?? "").Trim().Length == 0) return true;
        Save();
        return true;
    }

    private GlossaryTerm FromFields() => new()
    {
        Id = current.Id,
        Text = (textBox.Text ?? "").Trim(),
        Misheard = GlossaryTerm.ParseList(misheardBox.Text ?? ""),
        Translations = GlossaryTerm.ParseTranslations(translationBox.Text ?? ""),
        Note = (noteBox.Text ?? "").Trim(),
        Enabled = enabledBox.IsChecked == true,
        ExactOnly = exactBox.IsChecked == true,
        Group = (groupBox.Text ?? "").Trim(),
    };

    private void FieldChanged()
    {
        if (loading) return;
        dirty = true;
        savedText.Text = "";
        saveBtn.IsEnabled = (textBox.Text ?? "").Trim().Length > 0;
        RenderTry();
    }

    private void Save()
    {
        var t = FromFields();
        if (t.Text.Length == 0) return;
        model.Glossary.Save(t);
        current = model.Glossary.Terms.FirstOrDefault(x => x.Id == t.Id) ?? model.Glossary.Terms.First(x => x.Text == t.Text);
        dirty = false;
        savedText.Text = L.T("已保存，之后识别、翻译和纪要都会用上");
        groupBox.ItemsSource = model.Glossary.Groups.ToList();
        RenderTitle();
        RenderList();
    }

    private async Task Delete()
    {
        if (IsNew) return;
        if (!await Dialog.Confirm(this, L.F("删除词条「{0}」？", current.Text), L.T("之后的会议不再按它纠正和翻译，已经记下的内容不受影响。"), L.T("删除"), danger: true)) return;
        model.Glossary.Remove(current.Id);
        dirty = false;
        Pick(model.Glossary.Terms.FirstOrDefault() ?? new GlossaryTerm());
    }

    // MARK: Try it: the glossary as it would be after saving this term

    private void RenderTry()
    {
        var text = tryBox.Text ?? "";
        if (text.Trim().Length == 0)
        {
            tryResult.Text = "";
            tryFixes.Text = L.T("比如输入「我和毕丽静都没想到」，看它会不会被改对。");
            return;
        }
        var terms = model.Glossary.Terms.Where(t => t.Id != current.Id).ToList();
        var edited = FromFields();
        if (edited.Text.Length > 0) terms.Add(edited);
        var (fixedText, fixes) = new TermFixer(terms).Fix(text);
        tryResult.Text = fixedText;
        tryFixes.Text = fixes.Count == 0 ? L.T("没有需要改的。") : string.Join("；", fixes.Select(f => L.F("{0} → {1}", f.From, f.To)));
    }

    // MARK: Import / export

    private async Task Import()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("导入词库"), AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(L.T("文本文件")) { Patterns = ["*.txt", "*.tsv", "*.csv"] }, FilePickerFileTypes.All],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try
        {
            var (added, updated) = model.Glossary.Import(await File.ReadAllTextAsync(path));
            if (IsNew && model.Glossary.Terms.FirstOrDefault() is { } first && (textBox.Text ?? "").Trim().Length == 0) Pick(first);
            savedText.Text = L.F("导入完成：新增 {0} 个，更新 {1} 个", added, updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            await Dialog.Tell(this, L.T("导入失败"), ex.Message);
        }
    }

    private async Task Export()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("导出词库"), SuggestedFileName = L.T("拾声词库") + ".txt", DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType(L.T("文本文件")) { Patterns = ["*.txt"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await File.WriteAllTextAsync(path, model.Glossary.Export(), new System.Text.UTF8Encoding(true));
            savedText.Text = L.F("已导出到 {0}", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialog.Tell(this, L.T("导出失败"), ex.Message);
        }
    }
}
