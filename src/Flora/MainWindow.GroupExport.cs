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
        var exportAll = UiText.Bind(new MenuItem { IsEnabled = folder != null }, ("Header", () => L.T("立即导出本组已完成会议")));
        exportAll.Click += (_, _) =>
        {
            menu.IsOpen = false;
            _ = ExportGroupCompletedAsync(group.Id);
        };
        menu.Items.Add(exportAll);
        var unbind = UiText.Bind(new MenuItem { IsEnabled = folder != null }, ("Header", () => L.T("取消绑定")));
        unbind.Click += (_, _) => LibraryAction(() => model.Store.SetGroupExportFolder(group.Id, null));
        menu.Items.Add(unbind);
    }

    private async Task ExportGroupCompletedAsync(string groupId)
    {
        if (model.Store.GroupExportFolder(groupId) == null) return;
        try
        {
            var (exported, failed) = await model.ExportGroupAsync(groupId);
            model.Say(L.F("已导出 {0} 场，失败 {1} 场", exported, failed));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Debug($"group export batch: {ex.GetType().Name}");
            model.Say(L.T("批量导出失败，请检查分组绑定的文件夹。"));
        }
    }
}
