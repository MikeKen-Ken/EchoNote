using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// Where a glossary group counts: every meeting, or only meetings with some notes templates (a
/// project's word list in its weekly and review meetings).
public sealed class GroupScopeWindow : CardWindow<List<string>>
{
    /// The templates chosen (empty: every meeting), or null when cancelled.
    public static Task<List<string>?> Ask(Window owner, string group, IReadOnlyList<NoteTemplate> templates, IReadOnlyList<string> current) =>
        new GroupScopeWindow(group, templates, current).Ask(owner);

    public static Window ForSnapshot(string group, IReadOnlyList<NoteTemplate> templates, IReadOnlyList<string> current) =>
        new GroupScopeWindow(group, templates, current);

    private GroupScopeWindow(string group, IReadOnlyList<NoteTemplate> templates, IReadOnlyList<string> current)
    {
        Title = L.F("「{0}」在哪些会议里用", group);
        var body = new StackPanel { Width = 380 };
        body.Children.Add(Heading(() => L.F("「{0}」在哪些会议里用", group)));
        body.Children.Add(Note(() => L.T("只在选中模板的会议里按这组词纠正、翻译和写纪要；其他会议不受影响。"), 6, 12));
        var all = new RadioButton { Content = L.T("所有会议都用"), GroupName = "scope", IsChecked = current.Count == 0, Margin = new Thickness(0, 0, 0, 2) };
        var some = new RadioButton { Content = L.T("只在这些模板的会议里用："), GroupName = "scope", IsChecked = current.Count > 0 };
        body.Children.Add(all);
        body.Children.Add(some);
        var list = new StackPanel { Margin = new Thickness(26, 4, 0, 0) };
        var boxes = new List<(CheckBox Box, string Id)>();
        foreach (var t in templates)
        {
            var box = new CheckBox { Content = t.BuiltIn ? L.T(t.Name) : t.Name, IsChecked = current.Contains(t.Id) };
            box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) some.IsChecked = true; };
            boxes.Add((box, t.Id));
            list.Children.Add(box);
        }
        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 300 });
        void Save() => Finish(all.IsChecked == true ? [] : boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList());
        DefaultAction = Save;
        body.Children.Add(Buttons(CancelButton(), Btn(() => L.T("保存"), "primary", Save)));
        SetBody(body);
    }
}
