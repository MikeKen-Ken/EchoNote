using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.Content;
using Flora.App.Platform;
using Flora.Localization;
using Google.Android.Material.Button;
using File = System.IO.File;
using Path = System.IO.Path;
using Orientation = Android.Widget.Orientation;

namespace Flora.App.UI;

[Register("app.echonote.mobile.UI.PocketActivity")]
public sealed partial class PocketActivity : AppCompatActivity
{
    private const string Peer = PocketJobs.Key;
    private static PocketSync Sync => PocketJobs.Sync;
    private CheckBox automatic = null!;
    private TextView syncState = null!;
    private long revision;
    private bool visible, wasRunning;
    private DateTime nextPoll;
    private MaterialButton record = null!, pair = null!, revoke = null!;
    private TextView status = null!, elapsed = null!, target = null!;
    private LinearLayout rows = null!;
    private MediaPlayer? player;
    private string? photo;
    private bool recording, sending;
    private CancellationTokenSource? transfer;
    private readonly CancellationTokenSource lifetime = new();

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        pendingWav = state?.GetString("mediaWav");
        pendingSecond = state?.GetInt("mediaSecond") ?? 0;
        photo = state?.GetString("photo");
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        int dp = (int)(Resources!.DisplayMetrics!.Density * 20);
        page.SetPadding(dp, dp * 3, dp, dp * 3);
        var scroll = new ScrollView(this);
        scroll.AddView(page);
        SetContentView(scroll);
        page.AddView(new TextView(this) { Text = L.T("纯录音与手机直传"), TextSize = 23 });
        elapsed = new TextView(this) { TextSize = 18 };
        page.AddView(elapsed);
        record = Add(page, "开始录音", Record);
        CreateMediaBar(page);
        target = new TextView(this) { TextSize = 15 };
        page.AddView(target);
        pair = Add(page, "扫码配对电脑", Scan);
        automatic = new CheckBox(this) { Text = L.T("在 Wi-Fi 下自动补传新录音并取回结果") };
        page.AddView(automatic);
        automatic.Click += (_, _) =>
        {
            if (PocketJobs.Computer is not { } pc) return;
            try
            {
                PocketJobs.Configure(this, pc, automatic.Checked);
                status.Text = automatic.Checked ? L.T("仅自动发送开启后新录的文件。") : L.T("自动补传已关闭");
            }
            catch { status.Text = L.T("无法保存设置，请检查磁盘空间和权限。"); }
            Refresh();
        };
        syncState = new TextView(this) { TextSize = 14 };
        page.AddView(syncState);
        revoke = Add(page, "解除配对", () =>
        {
            transfer?.Cancel();
            try { if (PocketJobs.Computer is { } pc) PocketJobs.Configure(this, pc, false); }
            catch { status.Text = L.T("无法保存设置，请检查磁盘空间和权限。"); }
            AIKey.Remove(Peer);
            status.Text = L.T("已解除配对");
            Refresh();
        });
        status = new TextView(this) { TextSize = 15 };
        page.AddView(status);
        if (PocketRecorder.Error != null) status.Text = L.T(PocketRecorder.Error);
        rows = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.AddView(rows);
        Add(page, "返回", Finish);
        Refresh();
        _ = Tick();
    }

    private MaterialButton Add(LinearLayout parent, string label, Action click)
    {
        var button = new MaterialButton(this) { Text = L.T(label) };
        button.Click += (_, _) => click();
        parent.AddView(button);
        return button;
    }

    private async Task Tick()
    {
        while (!lifetime.IsCancellationRequested)
        {
            if (!visible) { await Task.Delay(500); continue; }
            if (!sending && !recording && (revision != Sync.Changes || wasRunning != PocketJobs.Running)) Refresh();
            if (!sending && !recording && automatic.Checked && DateTime.UtcNow >= nextPoll)
            {
                nextPoll = DateTime.UtcNow.AddSeconds(15);
                PocketJobs.Kick(this);
            }
            syncState.Text = !automatic.Checked ? "" : PocketJobs.Running ? L.T("正在同步…")
                : PocketJobs.Offline ? L.T("等待电脑上线或连接同一 Wi-Fi") : L.T("仅自动发送开启后新录的文件。");
            if (recording != PocketRecorder.Active)
            {
                if (PocketRecorder.Error != null) status.Text = L.T(PocketRecorder.Error);
                Refresh();
            }
            elapsed.Text = recording ? L.T("正在录音") + "  " + (DateTime.UtcNow - PocketRecorder.Began).ToString(@"hh\:mm\:ss")
                : L.T("录音保存在手机，发送后仍保留原件。");
            await Task.Delay(500);
        }
    }

    private void Record()
    {
        if (PocketRecorder.Active)
        {
            StopService(new Intent(this, typeof(PocketRecorder)));
            return;
        }
        if (MeetingForegroundService.IsBusy) { status.Text = L.T("请先结束当前任务。"); return; }
        if (CheckSelfPermission(Android.Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            var permissions = new List<string> { Android.Manifest.Permission.RecordAudio };
            if (OperatingSystem.IsAndroidVersionAtLeast(33)) permissions.Add(Android.Manifest.Permission.PostNotifications);
            RequestPermissions(permissions.ToArray(), 55);
            return;
        }
        StopPlaying();
        PocketRecorder.Begin(this);
        status.Text = L.T(PocketRecorder.Error ?? "");
        Refresh();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grants)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grants);
        if (requestCode != 55) return;
        if (grants.Length > 0 && grants[0] == Permission.Granted) Record();
        else status.Text = L.T("请允许使用麦克风。");
    }

    private void Refresh()
    {
        revision = Sync.Changes;
        wasRunning = PocketJobs.Running;
        recording = PocketRecorder.Active;
        record.Text = L.T(recording ? "结束录音" : "开始录音");
        record.Enabled = !sending && !savingMedia;
        UpdateMediaBar();
        var pc = PocketJobs.Computer;
        automatic.Visibility = pc == null ? ViewStates.Gone : ViewStates.Visible;
        automatic.Checked = pc != null && Sync.Enabled(pc);
        automatic.Enabled = !sending && !recording;
        var paired = pc != null;
        target.Text = pc == null ? "" : L.F("发到电脑 {0}", pc.Address + " · " + pc.Fingerprint[..8]);
        pair.Enabled = !recording && !sending && !paired;
        revoke.Visibility = paired ? ViewStates.Visible : ViewStates.Gone;
        revoke.Enabled = !sending;
        rows.RemoveAllViews();
        if (recording) return;
        try
        {
            PocketRecorder.Recover();
            if (!Directory.Exists(PocketRecorder.Folder)) return;
            foreach (var clip in Sync.Files())
            {
                var file = clip.Path;
                var date = clip.Recorded;
                var receipt = pc == null ? null : Sync.Status(clip, pc);
                bool received = receipt?.Received == true || (pc != null && File.Exists(file + ".sent") &&
                    File.ReadAllText(file + ".sent") == pc.Fingerprint);
                string sent = receipt?.Missing == true ? L.T("电脑上未找到记录，请重新发送") : receipt?.State switch
                {
                    InboxState.Complete => L.T("可查看"),
                    InboxState.Queued => L.T("排队中"),
                    InboxState.Working => L.T("正在转写"),
                    InboxState.Waiting => L.T("等待显存，稍后自动重试"),
                    InboxState.Cancelled => L.T("已取消"),
                    InboxState.Failed => L.T("转写失败"),
                    _ => received ? L.T("电脑已收") : pc != null && Sync.Eligible(clip, pc) ? L.T("待发送") : L.T("仅在手机")
                };
                if (File.Exists(file + ".interrupted")) sent += " · " + L.T("录音中断");
                var count = PocketMedia.List(PocketMedia.Folder(file)).Length;
                if (count > 0) sent += " · " + L.F("附件 {0} · 已传 {1}", count, receipt?.Media?.Length ?? 0);
                var line = new TextView(this) { Text = $"{date.ToLocalTime():g}  ·  {sent}", TextSize = 16 };
                line.SetPadding(0, 32, 0, 6);
                rows.AddView(line);
                Add(rows, "回听", () => Play(file));
                if (count > 0) Add(rows, "录音附件", () => ShowMediaList(file));
                bool send = !received || receipt?.Missing == true;
                Add(rows, send ? "发到电脑" : "刷新结果", () => Send(clip, send)).Enabled = paired && !sending && !wasRunning;
                if (pc != null && receipt?.State == InboxState.Complete)
                {
                    Add(rows, "查看逐字稿与纪要", () => ViewResult(clip, pc));
                    if (receipt.Meeting is { } meeting && FloraApplication.CurrentModel.Store.Get(meeting) != null)
                        Add(rows, "打开本机会议", () => StartActivity(SessionDetailActivity.CreateIntent(this, meeting)));
                }
                Add(rows, "删除", () => new Android.App.AlertDialog.Builder(this)!.SetMessage(L.T("删除手机上的这段录音？"))!
                    .SetNegativeButton(L.T("取消"), (_, _) => { })!
                    .SetPositiveButton(L.T("删除"), async (_, _) =>
                    {
                        StopPlaying();
                        try { await Sync.DeleteAsync(clip); if (!lifetime.IsCancellationRequested) Refresh(); }
                        catch { if (!lifetime.IsCancellationRequested) status.Text = L.T("请检查录音格式、磁盘空间和权限。"); }
                    })!.Show()).Enabled = !sending && !wasRunning;
            }
        }
        catch { status.Text = L.T("请检查录音格式、磁盘空间和权限。"); }
    }

    private void StopPlaying()
    {
        player?.Release();
        player?.Dispose();
        player = null;
    }

    private void Play(string file, int second = 0)
    {
        StopPlaying();
        try
        {
            player = new MediaPlayer();
            player.SetDataSource(file);
            player.Prepare();
            if (second > 0) player.SeekTo(second * 1000);
            player.Start();
        }
        catch { StopPlaying(); status.Text = L.T("请检查录音格式、磁盘空间和权限。"); }
    }

    private async void ViewResult(PocketRecording clip, LanPeer pc)
    {
        try
        {
            var result = await Task.Run(() => Sync.Result(clip, pc));
            if (lifetime.IsCancellationRequested || PocketJobs.Computer != pc) return;
            if (result == null) { status.Text = L.T("请刷新结果后重试。"); return; }
            var text = new System.Text.StringBuilder();
            text.AppendLine(L.T("会议纪要")).AppendLine(result.Notes ?? L.T("电脑尚未生成纪要")).AppendLine();
            text.AppendLine(L.T("逐字稿"));
            foreach (var line in result.Lines ?? [])
                text.Append(TimeSpan.FromSeconds(line.Seconds).ToString(@"hh\:mm\:ss")).Append("  ").AppendLine(line.Text);
            var view = new TextView(this) { Text = text.ToString(), TextSize = 16 };
            view.SetPadding(32, 20, 32, 32);
            view.SetTextIsSelectable(true);
            var scroll = new ScrollView(this);
            scroll.AddView(view);
            new Android.App.AlertDialog.Builder(this)!.SetTitle(result.Title)!.SetView(scroll)!
                .SetPositiveButton(L.T("关闭"), (_, _) => { })!.Show();
        }
        catch { if (!lifetime.IsCancellationRequested) status.Text = L.T("请刷新结果后重试。"); }
    }

    private async void Send(PocketRecording clip, bool send)
    {
        if (sending || recording || PocketJobs.Running) return;
        sending = true;
        transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        Refresh();
        status.Text = send ? L.T("正在发送…") : L.T("正在同步…");
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        try
        {
            var pc = LanPeer.Parse(AIKey.Read(Peer) ?? "");
            int last = -1;
            var progress = new Progress<double>(p =>
            {
                if (sending && !lifetime.IsCancellationRequested && (int)(p * 100) != last)
                {
                    last = (int)(p * 100);
                    status.Text = L.T("正在发送…") + $" {last}%";
                }
            });
            var token = transfer.Token;
            await Task.Run(() => Sync.ManualAsync(clip, pc, send, progress, token), token);
            if (!lifetime.IsCancellationRequested) status.Text = L.T("已同步");
        }
        catch
        {
            if (!lifetime.IsCancellationRequested)
                status.Text = PocketJobs.Computer is { } pc && Sync.Status(clip, pc) is { Received: true }
                    ? Directory.Exists(PocketMedia.Folder(clip.Path))
                        ? L.T("录音已发送，请检查电脑版本并刷新附件和结果。")
                        : L.T("暂时无法刷新结果，请检查电脑接收状态。")
                    : L.T("发送失败，原件已保留。请检查电脑接收窗口并重试。");
        }
        finally
        {
            sending = false;
            transfer.Dispose();
            transfer = null;
            if (!lifetime.IsCancellationRequested)
            {
                Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
                Refresh();
            }
        }
    }

    private void Scan() => Camera(56);

    private Android.Net.Uri CameraUri(string path) =>
        FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(path))!;

    private void Camera(int code)
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(CacheDir!.AbsolutePath, "exports"));
            photo = Path.Combine(folder.FullName, $"pair-{Guid.NewGuid():N}.jpg");
            var uri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(photo));
            var camera = new Intent(MediaStore.ActionImageCapture);
            camera.PutExtra(MediaStore.ExtraOutput, uri);
            camera.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
            StartActivityForResult(camera, code);
        }
        catch { status.Text = L.T("无法调用相机"); }
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        state.PutString("mediaWav", pendingWav);
        state.PutInt("mediaSecond", pendingSecond);
        state.PutString("photo", photo);
        base.OnSaveInstanceState(state);
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode is 57 or 58)
        {
            await HandleMedia(requestCode, resultCode, data);
            return;
        }
        if (requestCode != 56 || photo == null) return;
        var path = photo;
        photo = null;
        sending = true;
        Refresh();
        try
        {
            if (resultCode != Result.Ok) return;
            status.Text = L.T("请在电脑确认配对。");
            var token = lifetime.Token;
            var peer = await Task.Run(async () =>
            {
                using var bmp = CloudSyncActivity.DecodeSampledBitmap(() => BitmapFactory.DecodeFile(path),
                    opt => BitmapFactory.DecodeFile(path, opt));
                if (bmp == null) throw new InvalidDataException();
                var invitation = LanPeer.Parse(CloudSyncActivity.DecodeQrBitmap(bmp) ?? "");
                return await invitation.PairAsync(token);
            }, token);
            if (token.IsCancellationRequested) return;
            if (!AIKey.Save(Peer, peer.Encode())) throw new IOException();
            status.Text = L.T("已配对");
        }
        catch { if (!lifetime.IsCancellationRequested) status.Text = L.T("配对失败，请重新扫码。"); }
        finally
        {
            try { File.Delete(path); } catch { }
            sending = false;
            if (!lifetime.IsCancellationRequested) Refresh();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        visible = true;
        nextPoll = DateTime.UtcNow.AddSeconds(15);
        PocketJobs.Kick(this, restore: true);
        Refresh();
    }

    protected override void OnStop() { visible = false; StopPlaying(); base.OnStop(); }
    protected override void OnDestroy() { lifetime.Cancel(); StopPlaying(); base.OnDestroy(); }
}
