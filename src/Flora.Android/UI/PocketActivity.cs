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
using AndroidX.Core.View;
using Google.Android.Material.MaterialSwitch;
using Flora.App.Platform;
using Flora.Localization;
using Google.Android.Material.Button;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Flora.App.UI;

[Register("app.echonote.mobile.UI.PocketActivity")]
public sealed partial class PocketActivity : AppCompatActivity
{
    private const string Peer = PocketJobs.Key;
    private static PocketSync Sync => PocketJobs.Sync;
    private MaterialSwitch automatic = null!;
    private TextView syncState = null!;
    private long revision;
    private bool visible, wasRunning, updatingAutomatic;
    private DateTime nextPoll;
    private MaterialButton record = null!, pair = null!, revoke = null!;
    private TextView status = null!, elapsed = null!, target = null!;
    private TextView mode = null!, empty = null!, hint = null!;
    private View library = null!;
    private LinearLayout rows = null!;
    private MediaPlayer? player;
    private string? photo;
    private bool recording, sending;
    private CancellationTokenSource? transfer;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationToken lifetimeToken;
    private bool destroyed;
    private int recoveryStarted;
    private int refreshGeneration;
    private bool IsAlive => !destroyed && !lifetimeToken.IsCancellationRequested && !IsDestroyed && !IsFinishing;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        pendingExport = state?.GetString("exportId");
        pendingWav = state?.GetString("mediaWav");
        pendingSecond = state?.GetInt("mediaSecond") ?? 0;
        photo = state?.GetString("photo");
        SetContentView(Resource.Layout.activity_pocket);
        AndroidTheme.ApplyStatusBar(this);
        var root = FindViewById<View>(Resource.Id.pocketRoot)!;
        ViewCompat.SetOnApplyWindowInsetsListener(root, new PocketInsets());
        ViewCompat.RequestApplyInsets(root);

        var back = FindViewById<ImageButton>(Resource.Id.pocketBack)!;
        back.ContentDescription = L.T("返回");
        back.Click += (_, _) => Finish();
        FindViewById<TextView>(Resource.Id.pocketTitle)!.Text = L.T("录音与电脑转写");
        hint = FindViewById<TextView>(Resource.Id.pocketHint)!;
        FindViewById<TextView>(Resource.Id.pocketTransfer)!.Text = L.T("手机直传");
        FindViewById<TextView>(Resource.Id.pocketLibraryTitle)!.Text = L.T("本机录音");
        library = FindViewById<View>(Resource.Id.pocketLibrary)!;
        empty = FindViewById<TextView>(Resource.Id.pocketEmpty)!;
        empty.Text = L.T("还没有录音。录完后可在这里回听或发送到电脑。");
        rows = FindViewById<LinearLayout>(Resource.Id.pocketRows)!;
        status = FindViewById<TextView>(Resource.Id.pocketStatus)!;
        status.AfterTextChanged += (_, _) =>
            status.Visibility = string.IsNullOrEmpty(status.Text) ? ViewStates.Gone : ViewStates.Visible;
        elapsed = FindViewById<TextView>(Resource.Id.pocketElapsed)!;
        mode = FindViewById<TextView>(Resource.Id.pocketMode)!;
        record = BindAction(root, Resource.Id.pocketRecord, "结束录音", () => StopService(new Intent(this, typeof(PocketRecorder))));
        BindMediaBar(root);
        target = FindViewById<TextView>(Resource.Id.pocketTarget)!;
        pair = BindAction(root, Resource.Id.pocketPair, "扫码配对电脑", Scan);
        automatic = FindViewById<MaterialSwitch>(Resource.Id.pocketAutomatic)!;
        automatic.Text = L.T("在 Wi-Fi 下自动补传新录音并取回结果");
        automatic.CheckedChange += (_, args) =>
        {
            if (updatingAutomatic) return;
            if (PocketJobs.Computer is not { } pc) { Refresh(); return; }
            try
            {
                PocketJobs.Configure(this, pc, args.IsChecked);
                status.Text = args.IsChecked ? "" : L.T("自动补传已关闭");
            }
            catch { status.Text = L.T("无法保存设置，请检查磁盘空间和权限。"); }
            Refresh();
        };
        syncState = FindViewById<TextView>(Resource.Id.pocketSyncState)!;
        revoke = BindAction(root, Resource.Id.pocketRevoke, "解除配对", () =>
        {
            transfer?.Cancel();
            try { if (PocketJobs.Computer is { } pc) PocketJobs.Configure(this, pc, false); }
            catch { status.Text = L.T("无法保存设置，请检查磁盘空间和权限。"); }
            AIKey.Remove(Peer);
            status.Text = L.T("已解除配对");
            Refresh();
        });
        lifetimeToken = lifetime.Token;
        if (PocketRecorder.Error != null) status.Text = L.T(PocketRecorder.Error);
        Refresh();
        EnsureRecoveredAsync();
        _ = Tick();
    }

    private sealed class PocketInsets : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(View? view, WindowInsetsCompat? insets)
        {
            var bars = insets?.GetInsets(WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());
            if (bars != null) view?.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return insets;
        }
    }

    private static MaterialButton BindAction(View parent, int id, string label, Action? click)
    {
        var button = parent.FindViewById<MaterialButton>(id)!;
        button.Visibility = click == null ? ViewStates.Gone : ViewStates.Visible;
        if (click != null)
        {
            button.Text = L.T(label);
            button.Click += (_, _) => click();
        }
        return button;
    }

    private void RenderTimer()
    {
        elapsed.Text = recording ? (DateTime.UtcNow - PocketRecorder.Began).ToString(@"hh\:mm\:ss") : "00:00:00";
    }

    private void RenderSyncState()
    {
        syncState.Visibility = automatic.Checked ? ViewStates.Visible : ViewStates.Gone;
        if (automatic.Checked)
            syncState.Text = PocketJobs.Running ? L.T("正在同步…")
                : PocketJobs.Offline ? L.T("等待电脑上线或连接同一 Wi-Fi") : L.T("仅自动发送开启后新录的文件。");
    }

    private async void EnsureRecoveredAsync()
    {
        if (Interlocked.Exchange(ref recoveryStarted, 1) != 0) return;
        try
        {
            await Task.Run(PocketRecorder.Recover, lifetimeToken);
            if (IsAlive && !recording) Refresh();
        }
        catch (System.OperationCanceledException) { }
        catch (Exception e) { Log.Debug($"pocket: recover failed ({e.GetType().Name})"); }
    }

    private async Task Tick()
    {
        while (IsAlive)
        {
            try
            {
                if (!visible)
                {
                    await Task.Delay(500, lifetimeToken);
                    continue;
                }
                if (!sending && !recording && (revision != Sync.Changes || wasRunning != PocketJobs.Running)) Refresh();
                if (!sending && !recording && automatic.Checked && DateTime.UtcNow >= nextPoll)
                {
                    nextPoll = DateTime.UtcNow.AddSeconds(15);
                    PocketJobs.Kick(this);
                }
                RenderSyncState();
                if (recording != PocketRecorder.Active)
                {
                    if (PocketRecorder.Error != null) status.Text = L.T(PocketRecorder.Error);
                    Refresh();
                }
                if (recording) RenderTimer();
                await Task.Delay(500, lifetimeToken);
            }
            catch (System.OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                Log.Debug($"pocket: tick failed ({e.GetType().Name})");
                try { await Task.Delay(1000, lifetimeToken); }
                catch (System.OperationCanceledException) { break; }
            }
        }
    }

    private sealed record PocketClipRow(
        PocketRecording Clip,
        PocketStatus? Receipt,
        bool Received,
        bool Eligible,
        bool Interrupted,
        int MediaCount,
        string? SessionTitle,
        bool HasLocalMeeting);

    private sealed record PocketRefreshSnapshot(
        LanPeer? Computer,
        bool AutomaticEnabled,
        List<PocketClipRow> Clips,
        bool ScanFailed);

    private void Refresh()
    {
        var gen = Interlocked.Increment(ref refreshGeneration);
        revision = Sync.Changes;
        wasRunning = PocketJobs.Running;
        recording = PocketRecorder.Active;
        RenderTimer();
        mode.Visibility = elapsed.Visibility = record.Visibility = recording ? ViewStates.Visible : ViewStates.Gone;
        mode.Text = L.T("正在录音");
        record.Enabled = !sending && !savingMedia;
        UpdateMediaBar();
        hint.Text = L.T("会议录音仅在点击「发到电脑」时发送。电脑重新转写，不覆盖手机逐字稿。");
        library.Visibility = recording ? ViewStates.Gone : ViewStates.Visible;

        // Synchronously disable destructive/concurrent controls before async disk scan completes.
        if (sending || savingMedia || recording)
        {
            automatic.Enabled = false;
            pair.Enabled = false;
            revoke.Enabled = false;
            for (var i = 0; i < rows.ChildCount; i++)
            {
                var child = rows.GetChildAt(i);
                if (child == null) continue;
                if (child.FindViewById<View>(Resource.Id.pocketDelete) is { } delBtn) delBtn.Enabled = false;
                if (child.FindViewById<View>(Resource.Id.pocketExport) is { } expBtn) expBtn.Enabled = false;
                if (child.FindViewById<View>(Resource.Id.pocketSend) is { } sendBtn) sendBtn.Enabled = false;
            }
        }
        else if (wasRunning)
        {
            for (var i = 0; i < rows.ChildCount; i++)
            {
                var child = rows.GetChildAt(i);
                if (child == null) continue;
                if (child.FindViewById<View>(Resource.Id.pocketDelete) is { } delBtn) delBtn.Enabled = false;
                if (child.FindViewById<View>(Resource.Id.pocketSend) is { } sendBtn) sendBtn.Enabled = false;
            }
        }

        if (recording)
        {
            rows.RemoveAllViews();
            empty.Visibility = ViewStates.Visible;
        }

        var store = FloraApplication.CurrentModel.Store;
        var selected = Intent?.GetStringExtra("meeting");
        var isRecording = recording;
        var token = lifetimeToken;

        _ = RefreshAsync(gen, store, selected, isRecording, token);
    }

    private async Task RefreshAsync(int gen, SessionStore store, string? selected, bool isRecording, CancellationToken token)
    {
        PocketRefreshSnapshot? snapshot = null;
        var faulted = false;
        try
        {
            snapshot = await Task.Run(() => LoadRefreshSnapshot(store, selected, isRecording, token), token);
        }
        catch (System.OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Debug($"pocket: refresh failed ({ex.GetType().Name})");
            faulted = true;
        }

        if (token.IsCancellationRequested) return;
        RunOnUiThread(() =>
        {
            if (!IsAlive || IsFinishing || IsDestroyed || gen != Volatile.Read(ref refreshGeneration))
                return;
            ApplyRefreshSnapshot(snapshot, faulted);
        });
    }

    private static PocketRefreshSnapshot LoadRefreshSnapshot(SessionStore store, string? selected, bool isRecording, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pc = PocketJobs.Computer;
        var automaticEnabled = pc != null && Sync.Enabled(pc);
        if (isRecording)
            return new PocketRefreshSnapshot(pc, automaticEnabled, [], false);

        var clips = new List<PocketClipRow>();
        var scanFailed = false;
        try
        {
            var ordered = PocketRecording.Meetings(store).Concat(Sync.Files())
                .OrderByDescending(c => selected != null && c.SessionId == selected)
                .ThenByDescending(c => c.Recorded);
            foreach (var clip in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var file = clip.Path;
                var receipt = pc == null ? null : Sync.Status(clip, pc);
                var received = receipt?.Received == true || (pc != null && File.Exists(file + ".sent") &&
                    File.ReadAllText(file + ".sent") == pc.Fingerprint);
                var eligible = !received && pc != null && Sync.Eligible(clip, pc);
                var interrupted = File.Exists(file + ".interrupted");
                var mediaCount = PocketMedia.List(PocketMedia.Folder(file)).Length;
                var sessionTitle = clip.SessionId is { } sid ? store.Get(sid)?.DisplayTitle : null;
                var hasLocalMeeting = pc != null && receipt?.State == InboxState.Complete
                    && receipt.Meeting is { } meeting && store.Get(meeting) != null;
                clips.Add(new PocketClipRow(clip, receipt, received, eligible, interrupted, mediaCount, sessionTitle, hasLocalMeeting));
            }
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch
        {
            scanFailed = true;
        }
        return new PocketRefreshSnapshot(pc, automaticEnabled, clips, scanFailed);
    }

    private void ApplyRefreshSnapshot(PocketRefreshSnapshot? snapshot, bool faulted)
    {
        if (snapshot == null || faulted)
        {
            empty.Visibility = ViewStates.Gone;
            status.Text = L.T("请检查录音格式、磁盘空间和权限。");
            return;
        }

        var pc = snapshot.Computer;
        var paired = pc != null;
        automatic.Visibility = paired && snapshot.AutomaticEnabled ? ViewStates.Visible : ViewStates.Gone;
        updatingAutomatic = true;
        try { automatic.Checked = paired && snapshot.AutomaticEnabled; }
        finally { updatingAutomatic = false; }
        automatic.Enabled = !sending && !recording;
        RenderSyncState();
        pair.Visibility = paired ? ViewStates.Gone : ViewStates.Visible;
        target.Text = pc == null ? L.T("在电脑的「录音收件箱」打开「手机直传」，开启接收后扫码配对。")
            : L.F("发到电脑 {0}", pc.Address + " · " + pc.Fingerprint[..8]);
        pair.Enabled = !recording && !sending && !paired;
        revoke.Visibility = paired ? ViewStates.Visible : ViewStates.Gone;
        revoke.Enabled = !sending;

        library.Visibility = recording ? ViewStates.Gone : ViewStates.Visible;
        rows.RemoveAllViews();
        if (recording)
        {
            empty.Visibility = ViewStates.Visible;
            return;
        }

        if (snapshot.ScanFailed)
        {
            empty.Visibility = ViewStates.Gone;
            status.Text = L.T("请检查录音格式、磁盘空间和权限。");
            return;
        }

        if (snapshot.Clips.Count == 0)
        {
            empty.Visibility = ViewStates.Visible;
            return;
        }

        empty.Visibility = ViewStates.Gone;
        foreach (var item in snapshot.Clips)
        {
            var clip = item.Clip;
            var file = clip.Path;
            var date = clip.Recorded;
            var receipt = item.Receipt;
            var received = item.Received;
            string sent = receipt?.Missing == true ? L.T("电脑上未找到记录，请重新发送") : receipt?.State switch
            {
                InboxState.Complete => L.T("可查看"),
                InboxState.Queued => L.T("排队中"),
                InboxState.Working => L.T("正在转写"),
                InboxState.Waiting => L.T("等待显存，稍后自动重试"),
                InboxState.Cancelled => L.T("已取消"),
                InboxState.Failed => L.T("转写失败"),
                _ => received ? L.T("电脑已收") : item.Eligible ? L.T("待发送") : L.T("仅在手机")
            };
            if (item.Interrupted) sent += " · " + L.T("录音中断");
            var count = item.MediaCount;
            if (count > 0) sent += " · " + L.F("附件 {0} · 已传 {1}", count, receipt?.Media?.Length ?? 0);

            var row = LayoutInflater!.Inflate(Resource.Layout.item_pocket_recording, rows, false)!;
            var label = clip.SessionId != null ? item.SessionTitle + "\n" : "";
            row.FindViewById<TextView>(Resource.Id.pocketDate)!.Text = label + date.ToLocalTime().ToString("g");
            row.FindViewById<TextView>(Resource.Id.pocketReceipt)!.Text = sent;
            BindAction(row, Resource.Id.pocketPlay, "回听", () => Play(file));
            BindAction(row, Resource.Id.pocketExport, "导出 WAV", () => ChooseExport(clip)).Enabled = !sending;
            BindAction(row, Resource.Id.pocketAttachments, "录音附件", count > 0 ? () => ShowMediaList(file) : null);
            bool send = !received || receipt?.Missing == true;
            BindAction(row, Resource.Id.pocketSend, send ? "发到电脑" : "刷新结果", () => Send(clip, send))
                .Enabled = paired && !sending && !wasRunning;
            bool complete = pc != null && receipt?.State == InboxState.Complete;
            BindAction(row, Resource.Id.pocketResult, "查看逐字稿与纪要", complete ? () => ViewResult(clip, pc!) : null);
            BindAction(row, Resource.Id.pocketMeeting, "打开本机会议",
                complete && item.HasLocalMeeting && receipt?.Meeting is { } meeting
                    ? () => StartActivity(SessionDetailActivity.CreateIntent(this, meeting)) : null);
            BindAction(row, Resource.Id.pocketDelete, "删除", () => new Android.App.AlertDialog.Builder(this)!.SetMessage(L.T("删除手机上的这段录音？"))!
                .SetNegativeButton(L.T("取消"), (_, _) => { })!
                .SetPositiveButton(L.T("删除"), async (_, _) =>
                {
                    StopPlaying();
                    try { await Sync.DeleteAsync(clip); if (IsAlive) Refresh(); }
                    catch { if (IsAlive) status.Text = L.T("请检查录音格式、磁盘空间和权限。"); }
                })!.Show()).Enabled = !sending && !wasRunning;
            if (clip.SessionId != null) row.FindViewById<View>(Resource.Id.pocketDelete)!.Visibility = ViewStates.Gone;
            rows.AddView(row);
        }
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
            if (!IsAlive || PocketJobs.Computer != pc) return;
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
        catch { if (IsAlive) status.Text = L.T("请刷新结果后重试。"); }
    }

    private async void Send(PocketRecording clip, bool send)
    {
        if (!IsAlive || sending || recording || PocketJobs.Running) return;
        sending = true;
        transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        Refresh();
        status.Text = send ? L.T("正在发送…") : L.T("正在同步…");
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        try
        {
            var pc = LanPeer.Parse(AIKey.Read(Peer) ?? "");
            int last = -1;
            var progress = new Progress<double>(p =>
            {
                if (sending && IsAlive && (int)(p * 100) != last)
                {
                    last = (int)(p * 100);
                    status.Text = L.T("正在发送…") + $" {last}%";
                }
            });
            var token = transfer.Token;
            await Task.Run(() => Sync.ManualAsync(clip, pc, send, progress, token), token);
            if (IsAlive) status.Text = L.T("已同步");
        }
        catch
        {
            if (IsAlive)
            {
                var errMsg = await Task.Run(() =>
                {
                    try
                    {
                        return PocketJobs.Computer is { } pc && Sync.Status(clip, pc) is { Received: true }
                            ? Directory.Exists(PocketMedia.Folder(clip.Path))
                                ? L.T("录音已发送，请检查电脑版本并刷新附件和结果。")
                                : L.T("暂时无法刷新结果，请检查电脑接收状态。")
                            : L.T("发送失败，原件已保留。请检查电脑接收窗口并重试。");
                    }
                    catch
                    {
                        return L.T("发送失败，原件已保留。请检查电脑接收窗口并重试。");
                    }
                });
                if (IsAlive) status.Text = errMsg;
            }
        }
        finally
        {
            sending = false;
            transfer?.Dispose();
            transfer = null;
            if (IsAlive)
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
            var camera = MeetingCameraActivity.Create(this, photo);
            StartActivityForResult(camera, code);
        }
        catch { status.Text = L.T("无法调用相机"); }
    }

    protected override void OnSaveInstanceState(Bundle state)
    {
        state.PutString("exportId", pendingExport);
        state.PutString("mediaWav", pendingWav);
        state.PutInt("mediaSecond", pendingSecond);
        state.PutString("photo", photo);
        base.OnSaveInstanceState(state);
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == ExportRequest)
        {
            await ExportRecording(resultCode, data?.Data);
            return;
        }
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
            var token = lifetimeToken;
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
        catch { if (IsAlive) status.Text = L.T("配对失败，请重新扫码。"); }
        finally
        {
            try { File.Delete(path); } catch { }
            sending = false;
            if (IsAlive) Refresh();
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
    protected override void OnDestroy()
    {
        destroyed = true;
        Interlocked.Increment(ref refreshGeneration);
        try { transfer?.Cancel(); } catch { }
        try { lifetime.Cancel(); } catch { }
        lifetime.Dispose();
        StopPlaying();
        base.OnDestroy();
    }
}
