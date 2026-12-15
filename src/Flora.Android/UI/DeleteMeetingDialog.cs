using Android.Content;
using Android.Widget;
using Flora.App.Core;
using Flora.Localization;
using Google.Android.Material.Dialog;

namespace Flora.App.UI;

internal static class DeleteMeetingDialog
{
    public static AndroidX.AppCompat.App.AlertDialog? Show(Context context, AndroidAppModel model,
        string id, string title, Action? beforeDelete = null)
    {
        void Notify(string text) => Toast.MakeText(context, text, ToastLength.Short)?.Show();
        bool Recording() => id == model.Store.LiveId || id == model.LiveSessionId;
        if (Recording())
        {
            Notify(L.T("录制中的会议无法删除"));
            return null;
        }

        var message = L.T("本场录音、逐字稿、纪要和附件将一起删除，无法恢复。");
        if (model.Settings.Sync.Enabled)
            message += "\n" + L.T("云同步可能将删除操作同步到其他设备。");
        var dialog = new MaterialAlertDialogBuilder(context)
            .SetTitle(L.F("删除「{0}」？", title))!
            .SetMessage(message)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("删除"), (_, _) =>
            {
                if (Recording()) { Notify(L.T("录制中的会议无法删除")); return; }
                try
                {
                    beforeDelete?.Invoke();
                    model.Store.Delete(id);
                    Notify(L.T("会议已删除"));
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    && model.Store.Get(id) == null)
                {
                    // The folder was removed before the organization sidecar failed to save.
                    Notify(L.T("会议已删除，但分组信息未能保存。"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Notify(L.T("保存失败，请检查数据目录的写入权限后重试。"));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    Notify(Recording() ? L.T("录制中的会议无法删除") : L.T("会议不存在或已被删除"));
                }
            })!.Show();
        dialog?.GetButton((int)DialogButtonType.Positive)?.SetTextColor(
            AndroidTheme.ArgbColorOf(context, Resource.Color.flora_danger));
        return dialog;
    }
}
