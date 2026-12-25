using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Views;
using Android.Widget;
using Flora.Localization;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using FileProvider = AndroidX.Core.Content.FileProvider;

namespace Flora.App.UI;

// Declaring CAMERA for silent video means ACTION_IMAGE_CAPTURE also needs the runtime grant,
// including the two QR pairing flows. Keep the permission and cancellation path in one place.
[Activity(Exported = false, ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize)]
public sealed class MeetingCameraActivity : Activity, ISurfaceHolderCallback
{
    public static Intent Create(Context context, string path, string? session = null) =>
        new Intent(context, typeof(MeetingCameraActivity)).PutExtra("path", path).PutExtra("session", session);

    private string path = "";
    private CameraDevice? camera;
    private CameraCaptureSession? session;
    private Surface? recordingSurface;
    private Surface? displaySurface;
    private MediaRecorder? recorder;
    private Button? action;
    private SurfaceView? preview;
    private int width, height, angle;
    private bool recording;
    private double seconds;
    private readonly Handler timer = new(Looper.MainLooper!);
    private Java.Lang.Runnable? tickRunnable;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        path = Intent?.GetStringExtra("path") ?? "";
        if (path.Length == 0) { Finish(); return; }
        if (state != null && !path.EndsWith(".mp4", StringComparison.Ordinal)) return;
        if (CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.Camera], 1);
        else OpenCapture();
    }

    public override void OnRequestPermissionsResult(int code, string[] permissions, [GeneratedEnum] Permission[] results)
    {
        base.OnRequestPermissionsResult(code, permissions, results);
        if (code != 1) return;
        if (results is [Permission.Granted, ..]) OpenCapture();
        else Fail();
    }

    private void OpenCapture()
    {
        try
        {
            if (!path.EndsWith(".mp4", StringComparison.Ordinal))
            {
                var uri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(path));
                var intent = new Intent(MediaStore.ActionImageCapture);
                intent.PutExtra(MediaStore.ExtraOutput, uri);
                intent.ClipData = ClipData.NewRawUri("photo", uri);
                intent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
                StartActivityForResult(intent, 2);
                return;
            }
            Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
            var box = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
            var frame = new FrameLayout(this);
            preview = new SurfaceView(this);
            preview.Holder!.AddCallback(this);
            frame.AddView(preview);
            box.AddView(frame, new LinearLayout.LayoutParams(-1, 0, 1));
            action = new Button(this) { Text = L.T("开始录像（无声）"), Enabled = false };
            action.Click += (_, _) => { if (recording) Save(); else StartVideo(); };
            box.AddView(action, new LinearLayout.LayoutParams(-1, -2));
            SetContentView(box);
            Flora.App.Platform.EdgeToEdgeHelper.Apply(box, null, frame, action, handleIme: false);
        }
        catch { Fail(); }
    }

    protected override void OnActivityResult(int code, Result result, Intent? data)
    {
        base.OnActivityResult(code, result, data);
        if (code != 2) return;
        if (result == Result.Ok && File.Exists(path)) SetResult(Result.Ok);
        else if (result == Result.Ok) { Fail(); return; }
        Finish();
    }

    // Use two surfaces on a single Camera2 session. MediaRecorder never acquires the microphone.
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        if (IsFinishing || camera != null) return;
        try
        {
            var manager = (CameraManager)GetSystemService(CameraService)!;
            var ids = manager.GetCameraIdList();
            if (ids == null || ids.Length == 0) { Fail(); return; }
            var id = ids.FirstOrDefault(x => manager.GetCameraCharacteristics(x)
                .Get(CameraCharacteristics.LensFacing!) is Java.Lang.Integer facing &&
                facing.IntValue() == (int)LensFacing.Back) ?? ids[0];
            using var info = manager.GetCameraCharacteristics(id);
            angle = ((Java.Lang.Integer)info.Get(CameraCharacteristics.SensorOrientation!)!).IntValue();
            var map = info.Get(CameraCharacteristics.ScalerStreamConfigurationMap!) as StreamConfigurationMap;
            var sizes = map?.GetOutputSizes(Java.Lang.Class.FromType(typeof(MediaRecorder)));
            if (sizes == null || sizes.Length == 0) { Fail(); return; }
            var chosen = sizes.Where(s => s != null && s.Width > 0 && s.Height > 0 && s.Width <= 1280 && s.Height <= 720)
                .OrderByDescending(s => s.Width * s.Height).FirstOrDefault()
                ?? sizes.LastOrDefault(s => s != null && s.Width > 0 && s.Height > 0);
            if (chosen == null) { Fail(); return; }
            width = chosen.Width;
            height = chosen.Height;
            holder.SetFixedSize(width, height);
            var parent = (FrameLayout)preview!.Parent!;
            var ratio = angle % 180 == 0 ? (double)width / height : (double)height / width;
            if (parent.Width > 0 && parent.Height > 0 && ratio > 0)
            {
                var w = Math.Min(parent.Width, (int)(parent.Height * ratio));
                var h = Math.Max(1, (int)(w / ratio));
                preview.LayoutParameters = new FrameLayout.LayoutParams(Math.Max(1, w), h, GravityFlags.Center);
            }
            displaySurface = holder.Surface;
            manager.OpenCamera(id, new DeviceCallback(this), timer);
        }
        catch { Fail(); }
    }

    private sealed class DeviceCallback(MeetingCameraActivity owner) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice device) => owner.Configure(device);
        public override void OnDisconnected(CameraDevice device) { device.Close(); owner.Fail(); }
        public override void OnError(CameraDevice device, CameraError error) { device.Close(); owner.Fail(); }
    }

    private sealed class SessionCallback(MeetingCameraActivity owner) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => owner.Preview(session);
        public override void OnConfigureFailed(CameraCaptureSession session) { session.Close(); owner.Fail(); }
    }

    private void Configure(CameraDevice device)
    {
        if (IsFinishing || IsDestroyed || displaySurface == null) { device.Close(); return; }
        camera = device;
        try
        {
            recorder = OperatingSystem.IsAndroidVersionAtLeast(31) ? new MediaRecorder(this) : new MediaRecorder();
            recorder.SetVideoSource(VideoSource.Surface);
            recorder.SetOutputFormat(OutputFormat.Mpeg4);
            recorder.SetVideoSize(width, height);
            recorder.SetVideoFrameRate(30);
            recorder.SetVideoEncodingBitRate(4_000_000);
            recorder.SetVideoEncoder(VideoEncoder.H264);
            recorder.SetOrientationHint(angle);
            recorder.SetOutputFile(path);
            recorder.Prepare();
            recordingSurface = recorder.Surface!;
            var callback = new SessionCallback(this);
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                using var config = new SessionConfiguration((int)SessionType.Regular,
                    [new OutputConfiguration(displaySurface), new OutputConfiguration(recordingSurface)],
                    MainExecutor!, callback);
                device.CreateCaptureSession(config);
            }
            else device.CreateCaptureSession([displaySurface, recordingSurface], callback, timer);
        }
        catch { Fail(); }
    }

    private void Preview(CameraCaptureSession configured)
    {
        if (IsFinishing || camera == null) { configured.Close(); return; }
        session = configured;
        try
        {
            using var previewRequest = camera.CreateCaptureRequest(CameraTemplate.Preview);
            previewRequest.AddTarget(displaySurface!);
            session.SetRepeatingRequest(previewRequest.Build(), null, timer);
            action!.Enabled = true;
        }
        catch { Fail(); }
    }

    public void SurfaceChanged(ISurfaceHolder holder, Android.Graphics.Format format, int w, int h) { }
    public void SurfaceDestroyed(ISurfaceHolder holder) => ReleaseCamera();

    private void StartVideo()
    {
        try
        {
            if (FloraApplication.CurrentModel.Meeting?.CapturePosition() is not { } mark ||
                mark.Id != Intent?.GetStringExtra("session")) { Finish(); return; }
            seconds = mark.Seconds;
            using var video = camera!.CreateCaptureRequest(CameraTemplate.Record);
            video.AddTarget(displaySurface!);
            video.AddTarget(recordingSurface!);
            session!.SetRepeatingRequest(video.Build(), null, timer);
            recorder!.Start();
            recording = true;
            var start = SystemClock.ElapsedRealtime();
            CancelTick();
            tickRunnable = new Java.Lang.Runnable(() =>
            {
                if (!recording) return;
                var elapsed = (SystemClock.ElapsedRealtime() - start) / 1000;
                var file = new FileInfo(path);
                if (!file.Exists) { Fail(); return; }
                if (file.Length >= PocketMedia.Limit - 4 * 1024 * 1024 || elapsed >= 240 ||
                    FloraApplication.CurrentModel.LiveSessionId != mark.Id) { Save(); return; }
                if (action != null) action.Text = L.T("结束录像") + " · " + TranscriptExport.Clock(elapsed);
                if (tickRunnable != null) timer.PostDelayed(tickRunnable, 500);
            });
            tickRunnable.Run();
        }
        catch { Fail(); }
    }

    private void Save()
    {
        if (!recording) return;
        recording = false;
        CancelTick();
        try
        {
            session?.StopRepeating();
            recorder!.Stop();
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0)
            {
                DeletePartialFile();
                SetResult(Result.Canceled);
                Finish();
                return;
            }
            SetResult(Result.Ok, new Intent().PutExtra("seconds", seconds));
            Finish();
        }
        catch (Java.Lang.RuntimeException)
        {
            // Android throws RuntimeException when MediaRecorder.Stop() runs before any frame is written.
            DeletePartialFile();
            SetResult(Result.Canceled);
            Finish();
        }
        catch { DeletePartialFile(); Fail(); }
        finally { ReleaseCamera(); }
    }

    private void Fail()
    {
        recording = false;
        DeletePartialFile();
        ReleaseCamera();
        if (IsFinishing || IsDestroyed) return;
        Toast.MakeText(this, L.T("无法调用相机"), ToastLength.Short)?.Show();
        Finish();
    }

    private void DeletePartialFile()
    {
        if (!path.EndsWith(".mp4", StringComparison.Ordinal)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void CancelTick()
    {
        if (tickRunnable != null)
        {
            timer.RemoveCallbacks(tickRunnable);
            tickRunnable.Dispose();
            tickRunnable = null;
        }
        timer.RemoveCallbacksAndMessages(null);
    }

    private void ReleaseCamera()
    {
        recording = false;
        CancelTick();
        try { session?.Close(); } catch { }
        session = null;
        try { camera?.Close(); } catch { }
        camera = null;
        displaySurface = null;
        recordingSurface?.Release();
        recordingSurface = null;
        try { recorder?.Release(); } catch { }
        recorder?.Dispose();
        recorder = null;
    }

    protected override void OnPause()
    {
        if (recording) Save();
        if (preview != null) { ReleaseCamera(); Finish(); }
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        ReleaseCamera();
        base.OnDestroy();
    }
}
