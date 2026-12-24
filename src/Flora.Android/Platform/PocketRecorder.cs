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
    private static readonly object StateGate = new();
    private readonly object outputGate = new();
    private AndroidMicSource? mic;
    private Action<string>? micFailedHandler;
    private Action<bool>? micSilencedHandler;
    private Action<float[]>? micSamplesHandler;
    private PowerManager.WakeLock? wake;
    private Pcm16WavWriter? output;
    private bool outputClosed;
    private string? path;
    private readonly Handler main = new(Looper.MainLooper!);
    private bool stopped;
    private bool isForeground;
    private bool ownsMicReservation;
    private static volatile bool active;
    public static bool Active => active;
    public static string? Error { get; private set; }
    public static DateTime Began { get; private set; }
    private static int audioSeconds;
    public static int AudioSeconds => Volatile.Read(ref audioSeconds);
    public static string? CurrentWav { get; private set; }
    public static string Folder => Path.Combine(Paths.Local, "Pocket");

    public static void Begin(Context context)
    {
        lock (StateGate)
        {
            if (active || !MeetingForegroundService.TryReservePocketMic()) return;
            active = true;
            Began = DateTime.UtcNow;
            Volatile.Write(ref audioSeconds, 0);
            CurrentWav = Path.Combine(Folder, $"{Began.Ticks}-{Guid.NewGuid():N}.wav");
            Error = null;
        }
        try { ContextCompat.StartForegroundService(context, new Intent(context, typeof(PocketRecorder))); }
        catch
        {
            lock (StateGate)
            {
                active = false;
                Error = "录音中断，请检查麦克风和存储空间。";
            }
            MeetingForegroundService.ReleasePocketMic();
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    private Notification BuildNotice(bool silenced = false)
    {
        var channel = MeetingForegroundService.ChannelId;
        (GetSystemService(NotificationService) as NotificationManager)?.CreateNotificationChannel(
            new NotificationChannel(channel, L.T("会议记录"), NotificationImportance.Low));
        var mode = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
        var stop = PendingIntent.GetService(this, 203, new Intent(this, typeof(PocketRecorder)).SetAction(Finish), mode);
        var open = PendingIntent.GetActivity(this, 204, new Intent(this, typeof(PocketActivity))
            .AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop), mode);
        var title = silenced ? L.T("正在录音") + " · " + L.T("麦克风被系统静音") : L.T("正在录音");
        return new NotificationCompat.Builder(this, channel)
            .SetSmallIcon(Resource.Drawable.ic_notification_mic)!
            .SetOngoing(true)!.SetUsesChronometer(true)!
            .SetContentTitle(title)!.SetContentIntent(open)!
            .AddAction(0, L.T("结束录音"), stop)!.Build()!;
    }

    private void EnsureForeground(bool silenced = false)
    {
        var notice = BuildNotice(silenced);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            StartForeground(NotificationId, notice, ForegroundService.TypeMicrophone);
        else StartForeground(NotificationId, notice);
        isForeground = true;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, [GeneratedEnum] StartCommandFlags flags, int startId)
    {
        if (intent?.Action == Finish)
        {
            // Satisfy Android 8+ FGS start contract if a stop intent lands before initial StartForeground,
            // without crashing if Android 14+ rejects TypeMicrophone start eligibility on shutdown.
            try { if (!isForeground) EnsureForeground(); } catch { }
            lock (StateGate)
            {
                if (active) ownsMicReservation = true;
            }
            End();
            return StartCommandResult.NotSticky;
        }
        if (mic != null) return StartCommandResult.NotSticky;
        try
        {
            EnsureForeground();
            lock (StateGate)
            {
                if (active)
                {
                    ownsMicReservation = true;
                }
                else
                {
                    if (!MeetingForegroundService.TryReservePocketMic())
                        throw new InvalidOperationException("microphone busy");
                    active = true;
                    ownsMicReservation = true;
                }
                if (string.IsNullOrEmpty(CurrentWav))
                {
                    Began = DateTime.UtcNow;
                    CurrentWav = Path.Combine(Folder, $"{Began.Ticks}-{Guid.NewGuid():N}.wav");
                }
            }
            wake = (GetSystemService(PowerService) as PowerManager)?.NewWakeLock(WakeLockFlags.Partial, "EchoNote::Recorder");
            if (wake != null)
            {
                wake.SetReferenceCounted(false);
                wake.Acquire(8L * 3600000);
            }
            Directory.CreateDirectory(Folder);
            path = Path.ChangeExtension(CurrentWav!, ".part");
            lock (outputGate)
            {
                outputClosed = false;
                output = new Pcm16WavWriter(path);
            }
            var createdMic = new AndroidMicSource(this);
            micFailedHandler = _ => main.Post(Fail);
            micSilencedHandler = silent =>
            {
                Log.Debug($"pocket: mic silenced={silent}");
                main.Post(() =>
                {
                    if (stopped || !isForeground) return;
                    (GetSystemService(NotificationService) as NotificationManager)?.Notify(NotificationId, BuildNotice(silent));
                });
            };
            micSamplesHandler = StoreSamples;
            createdMic.Failed += micFailedHandler;
            createdMic.SilencedChanged += micSilencedHandler;
            createdMic.Samples += micSamplesHandler;
            mic = createdMic;
            createdMic.Start();
        }
        catch { Fail(); }
        return StartCommandResult.NotSticky;
    }

    private void StoreSamples(float[] data)
    {
        try
        {
            lock (outputGate)
            {
                if (outputClosed || output == null) return;
                output.Write(data);
                Volatile.Write(ref audioSeconds, (int)(output.DataBytes / 32000));
                if (output.DataBytes > 8L * 3600 * 32000) main.Post(End);
            }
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
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(Folder, "*.part").ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (var file in files)
        {
            try { FinalizeFile(file, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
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
        if (File.Exists(wav))
        {
            var dir = Path.GetDirectoryName(wav) ?? Folder;
            var stem = Path.GetFileNameWithoutExtension(wav);
            wav = Path.Combine(dir, $"{stem}-recovered-{Guid.NewGuid():N}.wav");
        }
        if (interrupted) File.WriteAllText(wav + ".interrupted", "");
        File.Move(file, wav);
    }

    private void Cleanup()
    {
        if (stopped) return;
        stopped = true;
        try
        {
            var currentMic = mic;
            mic = null;
            if (currentMic != null)
            {
                if (micFailedHandler != null) currentMic.Failed -= micFailedHandler;
                if (micSilencedHandler != null) currentMic.SilencedChanged -= micSilencedHandler;
                if (micSamplesHandler != null) currentMic.Samples -= micSamplesHandler;
                micFailedHandler = null;
                micSilencedHandler = null;
                micSamplesHandler = null;
                currentMic.Dispose();
            }

            // Close and dispose the WAV writer under outputGate so even if the capture thread
            // stalled past Join(2000), a late StoreSamples callback returns cleanly without racing.
            lock (outputGate)
            {
                outputClosed = true;
                output?.Dispose();
                output = null;
            }
            if (path != null && File.Exists(path)) FinalizeFile(path, Error != null);
        }
        catch { Error = "录音中断，请检查麦克风和存储空间。"; }
        finally
        {
            if (isForeground)
            {
                try { StopForeground(StopForegroundFlags.Remove); } catch { }
                isForeground = false;
            }
            var w = wake;
            wake = null;
            if (w != null)
            {
                try { if (w.IsHeld) w.Release(); } catch { }
                try { w.Dispose(); } catch { }
            }
            var releaseReservation = false;
            lock (StateGate)
            {
                if (ownsMicReservation)
                {
                    ownsMicReservation = false;
                    active = false;
                    releaseReservation = true;
                }
            }
            if (releaseReservation)
            {
                MeetingForegroundService.ReleasePocketMic();
                PocketJobs.Kick(this);
            }
        }
    }

    public override void OnDestroy()
    {
        Cleanup();
        base.OnDestroy();
    }
}
