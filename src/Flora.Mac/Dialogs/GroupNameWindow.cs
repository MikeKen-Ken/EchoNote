using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Flora.Localization;

namespace Flora.Mac;

/// Names a new group (moving a meeting into it when opened from its menu) or renames one.
public sealed class GroupNameWindow : CardWindow<SessionGroup>
{
    /// The group made or renamed, or null when cancelled.
    public static Task<SessionGroup?> Ask(Window owner, SessionStore store, string? meetingId = null, SessionGroup? editGroup = null) =>
        new GroupNameWindow(store, meetingId, editGroup).Ask(owner);

    public static Window ForSnapshot(SessionStore store) => new GroupNameWindow(store, null, null);

    private GroupNameWindow(SessionStore store, string? meetingId, SessionGroup? editGroup)
    {
        UiText.Set(this, TitleProperty, () => editGroup == null ? L.T("新建分组") : L.T("重命名分组"));
        var body = new StackPanel { Width = 380 };
        body.Children.Add(Heading(() => editGroup == null ? L.T("新建分组") : L.T("重命名分组")));
        body.Children.Add(Label(() => L.T("分组名称"), 14));
        var name = UiText.Bind(new TextBox { MaxLength = 80, Text = editGroup?.Name ?? "" }, (TextBox.PlaceholderTextProperty, () => L.T("例如：项目周会、客户沟通")));
        body.Children.Add(name);
        var error = new TextBlock { Foreground = Palette.Warn, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(error);
        if (meetingId != null) body.Children.Add(Note(() => L.T("新建后将会议移入此分组。"), 8));
        void Save()
        {
            var value = (name.Text ?? "").Trim();
            string? failure = value.Length == 0 ? "请输入分组名称"
                : store.Groups.Any(g => g.Id != editGroup?.Id && string.Equals(g.Name, value, StringComparison.OrdinalIgnoreCase)) ? "分组名称已存在" : null;
            if (failure == null)
            {
                try
                {
                    if (editGroup == null) { Finish(store.CreateGroup(value, meetingId)); return; }
                    store.RenameGroup(editGroup.Id, value);
                    Finish(editGroup);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    failure = e is IOException or UnauthorizedAccessException ? "保存失败，请检查数据目录的写入权限后重试。" : "会议或分组已变更，请重新选择。";
                }
            }
            UiText.Set(error, TextBlock.TextProperty, () => L.T(failure));
            error.IsVisible = true;
        }
        var ok = Btn(() => editGroup == null ? L.T("创建分组") : L.T("保存"), "primary", Save);
        ok.IsDefault = true;
        body.Children.Add(Buttons(CancelButton(), ok));
        SetBody(body);
        Opened += (_, _) => { name.Focus(); name.SelectAll(); };
    }
}
