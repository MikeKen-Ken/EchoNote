using Android.App;
using Android.Content;
using Flora.Localization;

namespace Flora.App.UI;

public sealed partial class PocketActivity
{
    private const int ExportRequest = 59;
    private string? pendingExport;

    private void ChooseExport(PocketRecording clip)
    {
        if (sending || recording || pendingExport != null) return;
        try
        {
            pendingExport = clip.Id.ToString("N");
            var picker = new Intent(Intent.ActionCreateDocument);
            picker.AddCategory(Intent.CategoryOpenable);
            picker.SetType("audio/wav");
            picker.PutExtra(Intent.ExtraTitle, $"EchoNote-{clip.Recorded.ToLocalTime():yyyyMMdd-HHmmss}.wav");
            StartActivityForResult(picker, ExportRequest);
        }
        catch
        {
            pendingExport = null;
            status.Text = L.T("导出失败");
        }
    }

    private async Task ExportRecording(Result result, Android.Net.Uri? destination)
    {
        var id = pendingExport;
        pendingExport = null;
        if (result != Result.Ok) return;
        var token = lifetime.Token;
        var resolver = ApplicationContext!.ContentResolver!;
        sending = true;
        Refresh();
        status.Text = L.T("正在导出 WAV…");
        try
        {
            if (destination == null || destination.Scheme != "content" || !Guid.TryParseExact(id, "N", out var clipId))
                throw new InvalidDataException();
            await Task.Run(async () =>
            {
                using var output = resolver.OpenOutputStream(destination, "wt") ?? throw new IOException();
                await Sync.ExportWavAsync(clipId, output, token, FloraApplication.CurrentModel.Store);
            }, token);
            if (!token.IsCancellationRequested) status.Text = L.T("WAV 已导出，手机原件已保留。");
        }
        catch
        {
            if (!token.IsCancellationRequested) status.Text = L.T("导出失败");
        }
        finally
        {
            sending = false;
            if (!token.IsCancellationRequested) Refresh();
        }
    }
}
