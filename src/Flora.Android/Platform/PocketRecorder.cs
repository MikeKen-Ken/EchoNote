using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Flora.App.UI;
using Flora.Audio;
using Flora.Localization;
using Path = System.IO.Path;
using File = System.IO.File;

namespace Flora.App.Platform;

[Register("app.echonote.mobile.Platform.PocketRecorder")]
public sealed class PocketRecorder : Service
{
    private const int NotificationId = 1024;
    private const string Finish = "app.echonote.mobile.action.POCKET_STOP";
    private AndroidMicSource? mic;
    private PowerManager.WakeLock? wake;
    private Pcm16WavWriter? output;
    private string? path;
    private readonly Handler main = new(Looper.MainLooper!);
    private bool stopped;
    public static bool Active { get; private set; }
    public static string? Error { get; private set; }
    public static DateTime Began { get; private set; }
    private static int audioSeconds;
    public static int AudioSeconds => Volatile.Read(ref audioSeconds);
    public static string? CurrentWav { get; private set; }
    public static string Folder => Path.Combine(Paths.Local, "Pocket");

    public static void Begin(Context context)
    {
        if (Active || MeetingForegroundService.IsBusy) return;
        Active = true;
        Began = DateTime.UtcNow;
        Volatile.Write(ref audioSeconds, 0);
        CurrentWav = Path.Combine(Folder, $"{Began.Ticks}-{Guid.NewGuid():N}.wav");
        Error = null;
        try { ContextCompat.StartForegroundService(context, new Intent(context, typeof(PocketRecorder))); }
        catch { Active = false; Error = "录音中断，请检查麦克风和存储空间。"; }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        if (intent?.Action == Finish) { End(); return StartCommandResult.NotSticky; }
        if (mic != null) return StartCommandResult.NotSticky;
        try
        {
            var channel = MeetingForegroundService.ChannelId;
            (GetSystemService(NotificationService) as NotificationManager)?.CreateNotificationChannel(
                new NotificationChannel(channel, L.T("会议记录"), NotificationImportance.Low));
            var mode = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
            var stop = PendingIntent.GetService(this, 203, new Intent(this, typeof(PocketRecorder)).SetAction(Finish), mode);
            var open = PendingIntent.GetActivity(this, 204, new Intent(this, typeof(PocketActivity))
                .AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop), mode);
            var notice = new NotificationCompat.Builder(this, channel)
                .SetSmallIcon(Resource.Drawable.ic_notification_mic)!
                .SetOngoing(true)!.SetUsesChronometer(true)!
                .SetContentTitle(L.T("正在录音"))!.SetContentIntent(open)!
                .AddAction(0, L.T("结束录音"), stop)!.Build()!;
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
                StartForeground(NotificationId, notice, ForegroundService.TypeMicrophone);
            else StartForeground(NotificationId, notice);
            if (MeetingForegroundService.IsBusy) throw new InvalidOperationException();
            wake = (GetSystemService(PowerService) as PowerManager)?.NewWakeLock(WakeLockFlags.Partial, "EchoNote::Recorder");
            wake?.Acquire(8L * 3600000);
            Directory.CreateDirectory(Folder);
            path = Path.ChangeExtension(CurrentWav!, ".part");
            output = new Pcm16WavWriter(path);
            mic = new AndroidMicSource(this);
            mic.Failed += _ => main.Post(Fail);
            mic.SilencedChanged += silent => { if (silent) main.Post(Fail); };
            mic.Samples += StoreSamples;
            mic.Start();
        }
        catch { Fail(); }
        return StartCommandResult.NotSticky;
    }

    private void StoreSamples(float[] data)
    {
        try
        {
            output?.Write(data);
            if (output != null) Volatile.Write(ref audioSeconds, (int)(output.DataBytes / 32000));
            if (output?.DataBytes > 8L * 3600 * 32000) main.Post(End);
        }
        catch { main.Post(Fail); }
    }

    private void Fail()
    {
        if (stopped) return;
        Error = "录音中断，请检查麦克风和存储空间。";
        End();
    }

    private void End()
    {
        Cleanup();
        StopSelf();
    }

    public static void Recover()
    {
        if (Active || !Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, "*.part"))
            try { FinalizeFile(file, true); } catch (IOException) { }
    }

    private static void FinalizeFile(string file, bool interrupted)
    {
        // A killed process cannot finalize the RIFF header. Recover only our private PCM drafts.
        using (var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (stream.Length <= 44 || stream.Length > RecordingInbox.Limit) return;
            using var writer = new BinaryWriter(stream);
            stream.Position = 4;
            writer.Write((int)stream.Length - 8);
            stream.Position = 40;
            writer.Write((int)stream.Length - 44);
            stream.Flush(true);
        }
        string wav = Path.ChangeExtension(file, ".wav");
        if (interrupted) File.WriteAllText(wav + ".interrupted", "");
        File.Move(file, wav);
    }

    private void Cleanup()
    {
        if (stopped) return;
        stopped = true;
        try
        {
            try { mic?.Dispose(); } finally { output?.Dispose(); }
            if (path != null && File.Exists(path)) FinalizeFile(path, Error != null);
        }
        catch { Error = "录音中断，请检查麦克风和存储空间。"; }
        finally
        {
            if (wake?.IsHeld == true) wake.Release();
            Active = false;
            PocketJobs.Kick(this);
        }
    }

    public override void OnDestroy()
    {
        Cleanup();
        base.OnDestroy();
    }
}
