using Android.Content;
using AndroidX.Activity.Result;
using Flora.App.Core;
using Flora.Localization;

namespace Flora.App.UI;

public sealed partial class LiveFragment
{
    private string? captureSession, capturePath;
    private double captureTime;
    private bool savingCapture;

    private void Capture(string kind)
    {
        if (!IsAdded || snapshotPickerLauncher == null || savingCapture || captureSession != null ||
            Model.Meeting?.CapturePosition() is not { } mark) return;
        captureSession = mark.Id;
        captureTime = mark.Seconds;
        try
        {
            var ctx = RequireContext();
            Intent intent;
            if (kind == "gallery")
            {
                intent = new Intent(Intent.ActionGetContent);
                intent.SetType("image/*");
                intent.AddCategory(Intent.CategoryOpenable);
            }
            else
            {
                var dir = Directory.CreateDirectory(Path.Combine(ctx.CacheDir!.AbsolutePath, "exports"));
                var ext = kind == "video" ? "mp4" : "jpg";
                capturePath = Path.Combine(dir.FullName, $"capture-{Guid.NewGuid():N}.{ext}");
                intent = MeetingCameraActivity.Create(ctx, capturePath, mark.Id);
            }
            snapshotPickerLauncher.Launch(intent);
        }
        catch
        {
            captureSession = capturePath = null;
            Model.Say(L.T(kind == "gallery" ? "无法打开相册" : "无法调用相机"));
        }
    }

    private async void CompleteCapture(ActivityResult? result)
    {
        var id = captureSession;
        var path = capturePath;
        var isVideo = path?.EndsWith(".mp4", StringComparison.Ordinal) == true;
        var seconds = isVideo ? result?.Data?.GetDoubleExtra("seconds", captureTime) ?? captureTime : captureTime;
        captureSession = capturePath = null;
        savingCapture = true;
        try
        {
            if (id == null || result?.ResultCode != (int)Android.App.Result.Ok) return;
            var ctx = RequireContext().ApplicationContext!;
            var model = Model;
            var uri = path == null ? result.Data?.Data : Android.Net.Uri.FromFile(new Java.IO.File(path));
            await Task.Run(async () =>
            {
                if (isVideo && path != null)
                {
                    using var source = File.OpenRead(path);
                    await model.Store.AddVideoAsync(id, seconds, source);
                    model.Say(L.T("附件已保存") + " · " + TranscriptExport.Clock(seconds));
                    return;
                }
                if (uri == null || AndroidAppModel.CompressUriToJpeg(ctx, uri) is not { Length: > 0 } bytes ||
                    model.AttachSnapshot(id, seconds, bytes) == null) throw new IOException();
            });
            if (IsAdded && View != null) RenderLiveActionButtons();
        }
        catch { Model.Say(L.T("附件保存失败，请检查格式和大小。")); }
        finally
        {
            savingCapture = false;
            if (path != null) try { File.Delete(path); } catch { }
        }
    }
}
