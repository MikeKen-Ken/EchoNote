using Flora.Localization;
using Microsoft.Win32;
using System.Windows.Controls;

namespace Flora.App;

public partial class MainWindow
{
    private void AddGroupExportActions(ContextMenu menu, SessionGroup group)
    {
        var folder = model.Store.GroupExportFolder(group.Id);
        var bind = UiText.Bind(new MenuItem(), ("Header", () => L.T("绑定导出文件夹…")));
        bind.Click += (_, _) =>
        {
            menu.IsOpen = false;
            var picker = new OpenFolderDialog { Title = L.T("绑定导出文件夹…") };
            if (folder != null && System.IO.Directory.Exists(folder)) picker.InitialDirectory = folder;
            if (picker.ShowDialog(this) == true)
                LibraryAction(() => model.Store.SetGroupExportFolder(group.Id, picker.FolderName));
        };
        menu.Items.Add(bind);
        var unbind = UiText.Bind(new MenuItem { IsEnabled = folder != null }, ("Header", () => L.T("取消绑定")));
        unbind.Click += (_, _) => LibraryAction(() => model.Store.SetGroupExportFolder(group.Id, null));
        menu.Items.Add(unbind);
    }
}
