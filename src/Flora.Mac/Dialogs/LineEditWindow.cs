using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// From `LineEditWindow.Ask`: delete the line, or save its edited text. `Dst` null: the translation
/// wasn't shown and stays; "": the user cleared it.
public sealed record LineEditResult(bool Deleted, string Src, string? Dst);

/// Edits or deletes one transcript line (the Windows app's LineEditWindow).
public sealed class LineEditWindow : CardWindow<LineEditResult>
{
    private readonly TextBox srcBox;
    private readonly TextBox? dstBox;

    public static Task<LineEditResult?> Ask(Window owner, string speakerLabel, string timeText, string src, string? dst) =>
        new LineEditWindow(speakerLabel, timeText, src, dst).Ask(owner);

    public static Task<bool> ConfirmDelete(Window owner) =>
        Dialog.Confirm(owner, L.T("删除此句？"), L.T("这句逐字稿将从本场会议中删除，删除后无法恢复。"), L.T("删除"), danger: true);

    public static Window ForSnapshot(string speakerLabel, string timeText, string src, string? dst) => new LineEditWindow(speakerLabel, timeText, src, dst);

    private LineEditWindow(string speakerLabel, string timeText, string src, string? dst)
    {
        UiText.Set(this, TitleProperty, () => L.T("编辑逐字稿"));
        var body = new StackPanel { Width = 468 };
        body.Children.Add(Heading(() => L.T("编辑逐字稿")));
        var meta = string.Join(" · ", new[] { speakerLabel, timeText }.Where(s => !string.IsNullOrWhiteSpace(s)));
        body.Children.Add(new TextBlock { Text = meta, FontSize = 12, Foreground = Palette.Grey, Margin = new Thickness(0, 4, 0, 14), IsVisible = meta.Length > 0 });
        body.Children.Add(Label(() => L.T("原文")));
        srcBox = UiText.Bind(new TextBox
        {
            Text = src, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 76, MaxHeight = 180, FontSize = 13.5,
            VerticalContentAlignment = VerticalAlignment.Top,
        }, (TextBox.PlaceholderTextProperty, () => L.T("输入原文内容")));
        body.Children.Add(srcBox);
        if (!string.IsNullOrEmpty(dst))
        {
            body.Children.Add(Label(() => L.T("译文"), 12));
            dstBox = UiText.Bind(new TextBox
            {
                Text = dst, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 64, MaxHeight = 160, FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Top,
            }, (TextBox.PlaceholderTextProperty, () => L.T("留空可清除译文")));
            body.Children.Add(dstBox);
        }
        var delete = Btn(() => L.T("删除此句"), "deleteText", async () =>
        {
            if (await ConfirmDelete(this)) Finish(new LineEditResult(true, "", null));
        });
        delete.Padding = new Thickness(10, 6, 12, 6);
        var save = Btn(() => L.T("保存"), "primary", Save);
        ToolTip.SetTip(save, "⌘↩");
        save.IsEnabled = !string.IsNullOrWhiteSpace(src);
        srcBox.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(srcBox.Text);
        DefaultAction = Save;
        var footer = new DockPanel { LastChildFill = false };
        var right = Buttons(CancelButton(), save);
        DockPanel.SetDock(delete, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        delete.Margin = new Thickness(0, 20, 0, 0);
        footer.Children.Add(delete);
        footer.Children.Add(right);
        body.Children.Add(footer);
        SetBody(body);
        Opened += (_, _) =>
        {
            srcBox.Focus();
            srcBox.CaretIndex = srcBox.Text?.Length ?? 0;
        };
    }

    private void Save()
    {
        var clean = (srcBox.Text ?? "").Trim();
        if (clean.Length == 0) return;
        Finish(new LineEditResult(false, clean, dstBox != null ? (dstBox.Text ?? "").Trim() : null));
    }
}
