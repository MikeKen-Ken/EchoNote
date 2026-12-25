using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;
using Google.Android.Material.Dialog;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;
using File = System.IO.File;

namespace Flora.App.UI;

public sealed partial class PocketActivity
{
    private LinearLayout mediaBar = null!;
    private TextView mediaSummary = null!;
    private string? pendingWav;
    private int pendingSecond;
    private bool savingMedia;

    private void BindMediaBar(View root)
    {
        mediaBar = root.FindViewById<LinearLayout>(Resource.Id.pocketMediaBar)!;
        mediaSummary = root.FindViewById<TextView>(Resource.Id.pocketMediaSummary)!;
        BindAction(root, Resource.Id.pocketCamera, "拍照", () => { if (Mark()) Camera(57); });
        BindAction(root, Resource.Id.pocketImport, "选择图片或 MP4", () =>
        {
            if (!Mark()) return;
            try
            {
                var picker = new Intent(Intent.ActionOpenDocument).AddCategory(Intent.CategoryOpenable);
                picker.SetType("*/*");
                picker.PutExtra(Intent.ExtraMimeTypes, new[] { "image/*", "video/mp4" });
                StartActivityForResult(picker, 58);
            }
            catch { status.Text = L.T("无法打开相册"); }
        });
        BindAction(root, Resource.Id.pocketNote, "添加文字备注", () =>
        {
            if (!Mark()) return;
            var input = new EditText(this);
            input.SetMaxLines(5);
            input.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_ink));
            input.SetPadding(Dp(16), Dp(12), Dp(16), Dp(12));
            var builder = new MaterialAlertDialogBuilder(this);
            builder.SetTitle(L.T("添加文字备注"));
            builder.SetView(input);
            builder.SetNegativeButton(L.T("取消"), (_, _) => { });
            builder.SetPositiveButton(L.T("保存"), async (_, _) =>
            {
                string text = input.Text?.Trim() ?? "";
                if (text.Length > 0) await SaveMedia("txt", () => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
            });
            builder.Show();
        });
    }

    private void UpdateMediaBar()
    {
        mediaBar.Visibility = recording ? ViewStates.Visible : ViewStates.Gone;
        if (!recording || PocketRecorder.CurrentWav is not { } wav) return;
        try
        {
            var entries = PocketMedia.List(PocketMedia.Folder(wav));
            mediaSummary.Text = L.T("附件随录音发送，单个最多 128 MB") +
                (entries.Length == 0 ? "" : $" · {entries.Length}\n" + string.Join(" · ", entries.TakeLast(4).Select(m => m.Time)));
        }
        catch { mediaSummary.Text = L.T("附件保存失败，请检查格式和大小。"); }
    }

    private bool Mark()
    {
        if (savingMedia || !PocketRecorder.Active) return false;
        pendingWav = PocketRecorder.CurrentWav;
        pendingSecond = PocketRecorder.AudioSeconds;
        return pendingWav != null;
    }

    private void ShowMediaList(string wav)
    {
        try
        {
            var entries = PocketMedia.List(PocketMedia.Folder(wav));
            var labels = entries.Select(m => m.Time + "   " + (m.Kind == "txt"
                ? File.ReadAllText(m.Path) : L.T(m.Kind == "mp4" ? "播放视频" : "查看图片"))).ToArray();
            var builder = new MaterialAlertDialogBuilder(this);
            builder.SetTitle(L.T("录音附件"));
            builder.SetItems(labels, (_, args) => ShowEntry(wav, entries[args.Which]));
            builder.SetNegativeButton(L.T("关闭"), (_, _) => { });
            builder.Show();
        }
        catch { status.Text = L.T("附件不存在或格式不支持"); }
    }

    private void ShowEntry(string wav, PocketMedia entry)
    {
        if (PocketRecorder.Active) return;
        StopPlaying();
        try
        {
            var builder = new MaterialAlertDialogBuilder(this);
            builder.SetTitle(entry.Time);
            builder.SetPositiveButton(L.T("回听"), (_, _) => Play(wav, entry.Second));
            builder.SetNegativeButton(L.T("关闭"), (_, _) => { });
            if (entry.Kind == "txt") builder.SetMessage(File.ReadAllText(entry.Path));
            else if (entry.Kind == "jpg")
            {
                var image = new ImageView(this);
                image.SetAdjustViewBounds(true);
                image.SetImageURI(Android.Net.Uri.FromFile(new Java.IO.File(entry.Path)));
                builder.SetView(image);
            }
            else
            {
                var video = new VideoView(this);
                video.SetVideoPath(entry.Path);
                video.SetMediaController(new MediaController(this));
                builder.SetView(video);
                var popup = builder.Show();
                if (popup != null) popup.DismissEvent += (_, _) => video.StopPlayback();
                video.Start();
                return;
            }
            builder.Show();
        }
        catch { status.Text = L.T("附件不存在或格式不支持"); }
    }

    private async Task HandleMedia(int code, Result result, Intent? data)
    {
        string? temp = code == 57 ? photo : null;
        if (code == 57) photo = null;
        try
        {
            if (result != Result.Ok) return;
            var uri = temp != null ? CameraUri(temp) : data?.Data ?? throw new InvalidDataException();
            var app = ApplicationContext!;
            if (code == 58 && app.ContentResolver?.GetType(uri) == "video/mp4")
                await SaveMedia("mp4", () => app.ContentResolver.OpenInputStream(uri) ?? throw new IOException());
            else
                await SaveMedia("jpg", () => new MemoryStream(AndroidAppModel.CompressUriToJpeg(app, uri) ?? throw new IOException()));
        }
        catch { status.Text = L.T("附件保存失败，请检查格式和大小。"); }
        finally { if (temp != null) try { File.Delete(temp); } catch { } }
    }

    private async Task SaveMedia(string kind, Func<Stream> open)
    {
        if (savingMedia || pendingWav is not { } wav) return;
        savingMedia = true;
        int second = pendingSecond;
        var token = lifetime.Token;
        Refresh();
        status.Text = L.T("正在保存附件…");
        try
        {
            if (!PocketRecorder.Active || wav != PocketRecorder.CurrentWav) throw new InvalidOperationException();
            await Task.Run(async () =>
            {
                using var source = open();
                await PocketMedia.AddAsync(PocketMedia.Folder(wav), second, kind, source, token);
            }, token);
            if (!token.IsCancellationRequested) status.Text = L.T("附件已保存");
        }
        catch { if (!token.IsCancellationRequested) status.Text = L.T("附件保存失败，请检查格式和大小。"); }
        finally
        {
            savingMedia = false;
            if (!token.IsCancellationRequested) Refresh();
        }
    }
}
