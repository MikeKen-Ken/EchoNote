using Avalonia;
using Avalonia.Controls;
using Flora.Localization;

namespace Flora.Mac;

/// A misheard word picked in the transcript: how it is written, and whether to correct this meeting
/// too. The glossary corrects it from then on (the Windows app's TermFixWindow).
public sealed class TermFixWindow : CardWindow<(string Text, bool Everywhere)?>
{
    public static Task<(string Text, bool Everywhere)?> Ask(Window owner, string heard, int count) =>
        new TermFixWindow(heard, count).Ask(owner);

    public static Window ForSnapshot(string heard, int count) => new TermFixWindow(heard, count);

    private TermFixWindow(string heard, int count)
    {
        UiText.Set(this, TitleProperty, () => L.T("改正并加入词库"));
        var body = new StackPanel { Width = 380 };
        body.Children.Add(Heading(() => L.T("改正并加入词库")));
        body.Children.Add(Note(() => L.F("识别成「{0}」的，以后都改成下面的写法。", heard), 6, 12));
        var right = UiText.Bind(new TextBox { Text = heard }, (TextBox.PlaceholderTextProperty, () => L.T("正确写法")));
        body.Children.Add(right);
        var everywhere = UiText.Bind(new CheckBox { IsChecked = count > 0, IsEnabled = count > 0, Margin = new Thickness(0, 12, 0, 0), FontSize = 12.5 },
            (ContentControl.ContentProperty, () => L.F("同时改正这场会议里的 {0} 处「{1}」", count, heard)));
        body.Children.Add(everywhere);
        void Save()
        {
            var text = (right.Text ?? "").Trim();
            if (text.Length > 0) Finish((text, everywhere.IsChecked == true));
        }
        var ok = Btn(() => L.T("加入词库"), "primary", Save);
        ok.IsDefault = true;
        right.TextChanged += (_, _) => ok.IsEnabled = (right.Text ?? "").Trim().Length > 0;
        body.Children.Add(Buttons(CancelButton(), ok));
        SetBody(body);
        Opened += (_, _) => { right.Focus(); right.SelectAll(); };
    }
}
