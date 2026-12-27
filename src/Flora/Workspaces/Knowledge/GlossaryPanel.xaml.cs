using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Flora.Localization;
using Microsoft.Win32;

namespace Flora.App.Workspaces.Knowledge;

/// Glossary editor + inline GroupScope & Candidates popups (replaces GlossaryWindow, GroupScopeWindow, GlossaryCandidatesWindow).
public partial class GlossaryPanel : UserControl
{
    private readonly GlossaryDismissed dismissed = new();
    private readonly List<(CheckBox Box, string Id)> scopeBoxes = [];
    private readonly List<(CheckBox Box, GlossaryCandidate Candidate)> candRows = [];
    private AppModel? model;
    private GlossaryTerm current = new();
    private string? scopeEditingGroup;
    private bool loading;
    private bool dirty;
    private bool hooked;

    public GlossaryPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            if (hooked && model != null)
            {
                hooked = false;
                model.Glossary.Changed -= OnGlossaryChanged;
            }
        };
    }

    public void Bind(AppModel appModel, string? addText = null)
    {
        model = appModel;
        if (!hooked)
        {
            hooked = true;
            model.Glossary.Changed += OnGlossaryChanged;
        }
        var first = model.Glossary.Terms.FirstOrDefault();
        Show(addText != null ? new GlossaryTerm { Text = addText } : first ?? new GlossaryTerm());
    }

    private void OnGlossaryChanged() => Dispatcher.BeginInvoke(() => { RenderList(); RenderTry(); });
    private bool IsNew => model != null && model.Glossary.Terms.All(t => t.Id != current.Id);

    private void Show(GlossaryTerm t)
    {
        if (model == null) return;
        current = t.Clone();
        loading = true;
        TextBox.Text = current.Text;
        MisheardBox.Text = string.Join("，", current.Misheard);
        TranslationBox.Text = GlossaryTerm.FormatTranslations(current.Translations);
        NoteBox.Text = current.Note;
        EnabledBox.IsChecked = current.Enabled;
        ExactBox.IsChecked = current.ExactOnly;
        GroupBox.Items.Clear();
        foreach (var g in model.Glossary.Groups) GroupBox.Items.Add(g);
        GroupBox.Text = current.Group;
        loading = false;
        dirty = false;
        SavedText.Text = "";
        RenderTitle();
        RenderList();
        RenderTry();
    }

    private void RenderTitle()
    {
        TitleText.Text = current.Text.Length > 0 ? current.Text : L.T("新词条");
        DeleteBtn.Visibility = IsNew ? Visibility.Collapsed : Visibility.Visible;
        SaveBtn.IsEnabled = TextBox.Text.Trim().Length > 0;
    }

    private void RenderList()
    {
        if (model == null) return;
        var all = model.Glossary.Terms;
        var q = SearchBox.Text.Trim();
        var shown = all.Where(t => q.Length == 0 || t.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
            || t.Misheard.Any(m => m.Contains(q, StringComparison.OrdinalIgnoreCase))
            || t.Note.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Text, StringComparer.CurrentCulture).ToList();
        ListHost.Children.Clear();
        if (all.Count == 0)
            ListHost.Children.Add(new TextBlock { Text = L.T("还没有词条。把常被认错的人名、产品名、术语加进来，以后的会议都会自动纠正。"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Theme.Grey2, Margin = new Thickness(6, 10, 8, 0) });

        var groups = shown.GroupBy(t => t.Group).OrderBy(g => g.Key.Length == 0 ? 0 : 1).ThenBy(g => g.Key, StringComparer.CurrentCulture).ToList();
        foreach (var group in groups)
        {
            if (groups.Count > 1 || group.Key.Length > 0) ListHost.Children.Add(Header(group.Key));
            foreach (var t in group) ListHost.Children.Add(Row(t));
        }
        CountText.Text = L.F("共 {0} 个词条", all.Count);
    }

    private UIElement Header(string group)
    {
        var where = group.Length == 0 ? L.T("所有会议") : ScopeText(group);
        var panel = new DockPanel { Margin = new Thickness(6, 10, 6, 4) };
        if (group.Length > 0)
        {
            var set = new TextBlock { Text = L.T("设置"), FontSize = 11, Foreground = Theme.Primary, Cursor = Cursors.Hand };
            set.MouseLeftButtonUp += (_, _) => OpenScopePopup(group);
            DockPanel.SetDock(set, Dock.Right);
            panel.Children.Add(set);
        }
        panel.Children.Add(new TextBlock { Text = (group.Length == 0 ? L.T("通用") : group) + " · " + where, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Theme.Grey2, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }

    private string ScopeText(string group)
    {
        if (model == null) return L.T("所有会议");
        var ids = model.Glossary.TemplatesOf(group);
        if (ids.Count == 0) return L.T("所有会议");
        var names = ids.Select(id => model.Templates.FirstOrDefault(t => t.Id == id) is { } t ? (t.BuiltIn ? L.T(t.Name) : t.Name) : null).Where(n => n != null).ToList();
        return names.Count == 0 ? L.T("所有会议") : L.F("只在：{0}", string.Join("、", names));
    }

    private void OpenScopePopup(string group)
    {
        if (model == null) return;
        scopeEditingGroup = group;
        ScopeTitleText.Text = L.F("「{0}」在哪些会议里用", group);
        var currentIds = model.Glossary.TemplatesOf(group);
        ScopeAllRadio.IsChecked = currentIds.Count == 0;
        ScopeSomeRadio.IsChecked = currentIds.Count > 0;
        ScopeTemplateList.Children.Clear();
        scopeBoxes.Clear();
        foreach (var t in model.Templates)
        {
            var box = new CheckBox { Content = t.BuiltIn ? L.T(t.Name) : t.Name, IsChecked = currentIds.Contains(t.Id), Margin = new Thickness(0, 3, 0, 3) };
            box.Checked += (_, _) => ScopeSomeRadio.IsChecked = true;
            scopeBoxes.Add((box, t.Id));
            ScopeTemplateList.Children.Add(box);
        }
        ScopePopup.IsOpen = true;
    }

    private void ScopeCancel_Click(object sender, RoutedEventArgs e) => ScopePopup.IsOpen = false;
    private void ScopeSave_Click(object sender, RoutedEventArgs e)
    {
        if (model != null && scopeEditingGroup != null)
        {
            var chosen = ScopeAllRadio.IsChecked == true ? [] : scopeBoxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList();
            model.Glossary.SetTemplates(scopeEditingGroup, chosen);
            RenderList();
        }
        ScopePopup.IsOpen = false;
    }

    private UIElement Row(GlossaryTerm t)
    {
        var selected = t.Id == current.Id;
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = t.Text, FontSize = 13, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = t.Enabled ? Theme.Ink : Theme.Grey2 });
        var detail = new List<string>();
        if (!t.Enabled) detail.Add(L.T("已停用"));
        if (t.Misheard.Count > 0) detail.Add(L.F("常被听成 {0}", string.Join("、", t.Misheard)));
        if (t.TranslationFor("en") is { } en) detail.Add(en);
        if (detail.Count > 0) body.Children.Add(new TextBlock { Text = string.Join(" · ", detail), FontSize = 11, Foreground = Theme.Grey2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });

        var row = new Border { Background = selected ? Theme.PrimarySoft : Brushes.Transparent, CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 1, 4, 1), Cursor = Cursors.Hand, Child = body };
        row.MouseLeftButtonUp += (_, _) => { if (ConfirmLeave()) Show(t); };
        return row;
    }

    private bool ConfirmLeave()
    {
        if (!dirty || TextBox.Text.Trim().Length == 0) return true;
        Save();
        return true;
    }

    private GlossaryTerm FromFields() => new()
    {
        Id = current.Id,
        Text = TextBox.Text.Trim(),
        Misheard = GlossaryTerm.ParseList(MisheardBox.Text),
        Translations = GlossaryTerm.ParseTranslations(TranslationBox.Text),
        Note = NoteBox.Text.Trim(),
        Enabled = EnabledBox.IsChecked == true,
        ExactOnly = ExactBox.IsChecked == true,
        Group = (GroupBox.Text ?? "").Trim(),
    };

    private void Group_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || GroupBox.SelectedItem is not string g) return;
        GroupBox.Text = g;
        Field_Changed(sender, e);
    }

    private void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (loading || (!IsLoaded && sender != TextBox)) return;
        dirty = true;
        SavedText.Text = "";
        SaveBtn.IsEnabled = TextBox.Text.Trim().Length > 0;
        RenderTry();
    }

    private void Save()
    {
        if (model == null) return;
        var t = FromFields();
        if (t.Text.Length == 0) return;
        model.Glossary.Save(t);
        current = model.Glossary.Terms.FirstOrDefault(x => x.Id == t.Id) ?? model.Glossary.Terms.First(x => x.Text == t.Text);
        dirty = false;
        SavedText.Text = L.T("已保存，之后识别、翻译和纪要都会用上");
        RenderTitle();
        RenderList();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => UiWatch.Time("glossary save", Save);
    private void New_Click(object sender, RoutedEventArgs e) { if (ConfirmLeave()) Show(new GlossaryTerm()); }
    private void Search_Changed(object sender, TextChangedEventArgs e) => RenderList();
    private void Try_Changed(object sender, TextChangedEventArgs e) => RenderTry();

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (model == null || IsNew) return;
        if (!Dialog.Confirm(Window.GetWindow(this), L.F("删除词条「{0}」？", current.Text), L.T("之后的会议不再按它纠正和翻译，已经记下的内容不受影响。"), L.T("删除"), danger: true)) return;
        model.Glossary.Remove(current.Id);
        dirty = false;
        Show(model.Glossary.Terms.FirstOrDefault() ?? new GlossaryTerm());
    }

    private void Candidates_Click(object sender, RoutedEventArgs e)
    {
        RenderCandidates();
        CandidatesPopup.IsOpen = true;
    }

    private void RenderCandidates()
    {
        if (model == null) return;
        CandListPanel.Children.Clear();
        candRows.Clear();
        foreach (var c in GlossaryCandidates.Collect(model.Store.All, model.Glossary, dismissed.Names))
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = c.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var detail = new List<string>();
            if (c.Heard.Count > 0) detail.Add(L.F("听成：{0}", string.Join("、", c.Heard)));
            if (c.Note.Length > 0) detail.Add(c.Note);
            detail.Add(L.F("{0} 场会议", c.Meetings));
            text.Children.Add(new TextBlock { Text = string.Join(" · ", detail), FontSize = 11.5, Foreground = Theme.Grey, TextWrapping = TextWrapping.Wrap });
            var box = new CheckBox { IsChecked = c.Heard.Count > 0, Content = text, Margin = new Thickness(0, 0, 0, 10) };
            box.Checked += (_, _) => UpdateCandButtons();
            box.Unchecked += (_, _) => UpdateCandButtons();
            CandListPanel.Children.Add(box);
            candRows.Add((box, c));
        }
        CandEmptyText.Visibility = candRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCandButtons();
    }

    private void UpdateCandButtons()
    {
        var count = candRows.Count(r => r.Box.IsChecked == true);
        CandAddBtn.Content = L.F("加入所选（{0}）", count);
        CandAddBtn.IsEnabled = CandIgnoreBtn.IsEnabled = count > 0;
    }

    private void CandAdd_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var picked = candRows.Where(r => r.Box.IsChecked == true).Select(r => r.Candidate).ToList();
        foreach (var c in picked) model.Glossary.Learn(c.Name, c.Heard, c.Note);
        model.Say(L.F("已加入 {0} 个词", picked.Count));
        RenderCandidates();
        RenderList();
    }

    private void CandIgnore_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var picked = candRows.Where(r => r.Box.IsChecked == true).Select(r => r.Candidate).ToList();
        dismissed.Add(picked.Select(c => c.Name));
        model.Say(L.F("已忽略 {0} 个词，以后不再提示", picked.Count));
        RenderCandidates();
    }

    private void RenderTry()
    {
        if (model == null || TryResult == null) return;
        var text = TryBox.Text;
        if (text.Trim().Length == 0) { TryResult.Text = ""; TryFixes.Text = L.T("比如输入「我和毕丽静都没想到」，看它会不会被改对。"); return; }
        var terms = model.Glossary.Terms.Where(t => t.Id != current.Id).ToList();
        var edited = FromFields();
        if (edited.Text.Length > 0) terms.Add(edited);
        var (fixedText, fixes) = new TermFixer(terms).Fix(text);
        TryResult.Text = fixedText;
        TryFixes.Text = fixes.Count == 0 ? L.T("没有需要改的。") : string.Join("；", fixes.Select(f => L.F("{0} → {1}", f.From, f.To)));
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var dialog = new OpenFileDialog { Title = L.T("导入词库"), Filter = L.T("文本文件") + " (*.txt;*.tsv;*.csv)|*.txt;*.tsv;*.csv|" + L.T("所有文件") + " (*.*)|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var (added, updated) = model.Glossary.Import(MainWindow.ReadTextFile(dialog.FileName));
            SavedText.Text = L.F("导入完成：新增 {0} 个，更新 {1} 个", added, updated);
            RenderList();
        }
        catch (Exception ex) { Dialog.Warn(Window.GetWindow(this), L.T("导入失败"), ex.Message); }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (model == null) return;
        var dialog = new SaveFileDialog { Title = L.T("导出词库"), FileName = L.T("拾声词库") + ".txt", Filter = L.T("文本文件") + " (*.txt)|*.txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            MainWindow.WriteTextFile(dialog.FileName, model.Glossary.Export(), new UTF8Encoding(true));
            SavedText.Text = L.F("已导出到 {0}", dialog.FileName);
        }
        catch (Exception ex) { Dialog.Warn(Window.GetWindow(this), L.T("导出失败"), ex.Message); }
    }

    private void Panel_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && SaveBtn.IsEnabled) { UiWatch.Time("glossary save", Save); e.Handled = true; }
        else if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (ScopePopup.IsOpen) { ScopePopup.IsOpen = false; e.Handled = true; return; }
            if (CandidatesPopup.IsOpen) { CandidatesPopup.IsOpen = false; e.Handled = true; return; }
            if (SearchBox.Text.Length > 0) { SearchBox.Clear(); e.Handled = true; }
        }
    }
}
