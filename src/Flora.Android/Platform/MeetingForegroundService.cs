using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Flora.App.Core;
using Flora.Audio;
using Flora.Localization;

namespace Flora.App.Platform;

/// Two-phase foreground service protecting live microphone capture (TypeMicrophone) and seamlessly
/// transitioning into post-processing (TypeMediaProcessing / TypeDataSync) until MeetingRedo and
/// final AI notes finish, plus a reusable background task channel for local media import.
[Register("app.echonote.mobile.Platform.MeetingForegroundService")]
public sealed class MeetingForegroundService : Service
{
    public const string ChannelId = "flora_meeting_channel";

    private const int NotificationId = 1001;
    private const int RequestCodeLaunch = 100;
    private const int RequestCodeStop = 101;
    private const int RequestCodeCancelTask = 102;
    private const int RequestCodeTogglePause = 103;
    private const long WakeLockTimeoutMs = 8L * 60 * 60 * 1000;

    private const string ActionStartRecording = "app.echonote.mobile.action.START_RECORDING";
    private const string ActionStopRecording = "app.echonote.mobile.action.STOP_RECORDING";
    private const string ActionTogglePause = "app.echonote.mobile.action.TOGGLE_PAUSE";
    private const string ActionRunBackgroundTask = "app.echonote.mobile.action.RUN_BACKGROUND_TASK";
    private const string ActionCancelBackgroundTask = "app.echonote.mobile.action.CANCEL_BACKGROUND_TASK";
    private const string ExtraForegroundStart = "app.echonote.mobile.extra.FOREGROUND_START";
    private const string WakeLockTag = "Flora::MeetingForegroundWakeLock";

    private enum ServicePhase
    {
        Idle,
        StartingRecording,
        Recording,
        PostProcessing,
        BackgroundTask,
    }

    private sealed class BackgroundJob
    {
        public string Title { get; }
        public Func<IProgress<double>, CancellationToken, Task> Work { get; }
        public Action? OnCancel { get; }
        public CancellationToken Token { get; }

        private readonly object ctsGate = new();
        private readonly CancellationTokenSource cts = new();
        private bool ctsDisposed;
        private int cancelInvoked;

        public BackgroundJob(
            string title,
            Func<IProgress<double>, CancellationToken, Task> work,
            Action? onCancel)
        {
            Title = title;
            Work = work;
            OnCancel = onCancel;
            Token = cts.Token;
        }

        public void RequestCancel()
        {
            lock (ctsGate)
            {
                if (!ctsDisposed)
                {
                    try { cts.Cancel(); } catch { }
                }
            }
            InvokeOnCancelOnce();
        }

        public void DisposeCts()
        {
            lock (ctsGate)
            {
                if (ctsDisposed) return;
                ctsDisposed = true;
                cts.Dispose();
            }
        }

        public void InvokeOnCancelOnce()
        {
            if (Interlocked.Exchange(ref cancelInvoked, 1) == 0)
            {
                try { OnCancel?.Invoke(); } catch { }
            }
        }
    }

    private static readonly object stateGate = new();
    private static readonly Queue<BackgroundJob> pendingJobs = new();
    private static ServicePhase phase = ServicePhase.Idle;
    private static long sessionToken;
    private static MeetingStart? pendingStart;
    private static bool stopRequestedBeforeStart;
    private static bool pocketMicReserved;
    private static BackgroundJob? activeJob;
    private static MeetingForegroundService? activeInstance;

    private static AndroidAppModel Model => FloraApplication.CurrentModel;

    /// Atomically reserves the microphone for PocketRecorder when MeetingForegroundService is idle.
    internal static bool TryReservePocketMic()
    {
        lock (stateGate)
        {
            if (pocketMicReserved || phase != ServicePhase.Idle || pendingJobs.Count > 0 || activeJob != null)
                return false;
            pocketMicReserved = true;
            return true;
        }
    }

    internal static void ReleasePocketMic()
    {
        lock (stateGate)
        {
            pocketMicReserved = false;
        }
    }

    internal static bool IsStartingRecording
    {
        get { lock (stateGate) return phase == ServicePhase.StartingRecording; }
    }

    public static bool IsBusy
    {
        get
        {
            lock (stateGate)
            {
                return pocketMicReserved || phase != ServicePhase.Idle || pendingJobs.Count > 0 || activeJob != null;
            }
        }
    }

    public static bool IsBackgroundTaskRunning
    {
        get
        {
            lock (stateGate)
            {
                return phase == ServicePhase.BackgroundTask || pendingJobs.Count > 0 || activeJob != null;
            }
        }
    }

    public static bool IsRecordingOrStarting
    {
        get
        {
            lock (stateGate)
            {
                return phase is ServicePhase.StartingRecording or ServicePhase.Recording;
            }
        }
    }

    public static string? ActiveBackgroundTaskTitle
    {
        get
        {
            lock (stateGate)
            {
                return activeJob?.Title ?? (pendingJobs.Count > 0 ? pendingJobs.Peek().Title : null);
            }
        }
    }

    public static void CancelBackgroundTasks(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;
        BackgroundJob? jobToCancel;
        List<BackgroundJob> queued = [];
        bool dispatchCancelIntent;
        lock (stateGate)
        {
            jobToCancel = activeJob;
            while (pendingJobs.Count > 0)
                queued.Add(pendingJobs.Dequeue());
            dispatchCancelIntent = activeInstance != null && phase == ServicePhase.BackgroundTask;
        }
        foreach (var q in queued)
        {
            q.DisposeCts();
            q.InvokeOnCancelOnce();
        }
        jobToCancel?.RequestCancel();
        if (!dispatchCancelIntent) return;
        try
        {
            var intent = new Intent(appContext, typeof(MeetingForegroundService));
            intent.SetAction(ActionCancelBackgroundTask);
            appContext.StartService(intent);
        }
        catch (Exception e)
        {
            Log.Debug($"fgs: CancelBackgroundTasks failed ({e.GetType().Name})");
        }
    }

    internal static void StartRecording(Context context, MeetingStart request)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;

        ServicePhase previousPhase;
        long previousToken;
        long myToken;
        lock (stateGate)
        {
            if (pocketMicReserved || PocketRecorder.Active)
            {
                Log.Debug("fgs: StartRecording ignored while PocketRecorder owns the microphone");
                return;
            }
            if (phase is ServicePhase.StartingRecording or ServicePhase.Recording or ServicePhase.BackgroundTask)
            {
                Log.Debug($"fgs: StartRecording ignored in phase={phase}");
                return;
            }

            previousPhase = phase;
            previousToken = sessionToken;
            // Only an accepted start owns the one-meeting choices. Never put consent in an Intent.
            pendingStart = request;
            sessionToken++;
            myToken = sessionToken;
            phase = ServicePhase.StartingRecording;
            stopRequestedBeforeStart = false;
        }

        try
        {
            var intent = new Intent(appContext, typeof(MeetingForegroundService));
            intent.SetAction(ActionStartRecording);
            ContextCompat.StartForegroundService(appContext, intent);
        }
        catch (Exception e)
        {
            lock (stateGate)
            {
                if (sessionToken == myToken && phase == ServicePhase.StartingRecording)
                {
                    phase = previousPhase;
                    pendingStart = null;
                    sessionToken = previousToken;
                    stopRequestedBeforeStart = false;
                }
            }

            Log.Debug($"fgs: StartForegroundService failed ({e.GetType().Name}: {e.Message})");
            Model.Say(L.T("无法打开麦克风：") + e.Message);
        }
    }

    public static void RequestStopRecording(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var appContext = context.ApplicationContext ?? context;

        bool shouldStop;
        lock (stateGate)
        {
            if (phase is ServicePhase.StartingRecording or ServicePhase.Recording)
            {
                stopRequestedBeforeStart = true;
                shouldStop = true;
            }
            else
            {
                shouldStop = Model.IsListening;
            }
        }

        if (!shouldStop) return;

        // Release mic immediately on stop request; Model.StopListeningInternal() may already
        // fire StateChanged synchronously on the main Looper and complete service shutdown.
        Model.StopListeningInternal();

        bool dispatchStopIntent;
        lock (stateGate)
        {
            dispatchStopIntent = activeInstance != null
                && phase is ServicePhase.StartingRecording or ServicePhase.Recording;
        }

        if (!dispatchStopIntent) return;

        try
        {
            var intent = new Intent(appContext, typeof(MeetingForegroundService));
            intent.SetAction(ActionStopRecording);
            appContext.StartService(intent);
        }
        catch (Exception e)
        {
            Log.Debug($"fgs: RequestStopRecording failed ({e.GetType().Name})");
        }
    }

    public static bool RunBackgroundTask(
        Context context,
        string title,
        Func<IProgress<double>, CancellationToken, Task> work,
        Action? onCancel = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(work);

        var appContext = context.ApplicationContext ?? context;
        var jobTitle = string.IsNullOrWhiteSpace(title) ? L.T("正在处理…") : title;
        var job = new BackgroundJob(jobTitle, work, onCancel);

        bool shouldStartService = false;
        bool rejected = false;
        lock (stateGate)
        {
            if (phase is ServicePhase.StartingRecording or ServicePhase.Recording)
            {
                rejected = true;
            }
            else
            {
                pendingJobs.Enqueue(job);
                if (phase == ServicePhase.Idle)
                {
                    phase = ServicePhase.BackgroundTask;
                    shouldStartService = true;
                }
                else
                {
                    shouldStartService = activeInstance == null;
                }
            }
        }

        if (rejected)
        {
            Log.Debug("fgs: rejected background task while recording is active");
            job.DisposeCts();
            job.InvokeOnCancelOnce();
            Model.Say(L.T("会议录音进行中，无法同时导入音视频，请结束录音后重试"));
            return false;
        }

        if (!shouldStartService) return true;

        try
        {
            var intent = new Intent(appContext, typeof(MeetingForegroundService));
            intent.SetAction(ActionRunBackgroundTask);
            ContextCompat.StartForegroundService(appContext, intent);
            return true;
        }
        catch (Exception e)
        {
            lock (stateGate)
            {
                var remaining = pendingJobs.Where(j => !ReferenceEquals(j, job)).ToArray();
                pendingJobs.Clear();
                foreach (var item in remaining) pendingJobs.Enqueue(item);
                if (pendingJobs.Count == 0 && activeJob == null && phase == ServicePhase.BackgroundTask)
                {
                    phase = ServicePhase.Idle;
                }
            }

            job.DisposeCts();
            Log.Debug($"fgs: background task StartForegroundService failed ({e.GetType().Name})");
            job.InvokeOnCancelOnce();
            return false;
        }
    }

    private readonly Handler mainHandler = new(Looper.MainLooper!);
    private readonly object wakeLockGate = new();
    private PowerManager.WakeLock? wakeLock;
    private AndroidMicSource? activeMic;
    private Action<bool>? activeSilencedHandler;
    private Action<string>? activeFailedHandler;
    private bool subscribedToModelState;
    private bool micSilenced;
    private bool isDrainingJobs;
    private bool isForeground;
    private long recordingStartElapsedMs;
    private long pausedAtElapsedMs;
    private long totalPausedMs;
    private bool lastKnownPaused;
    private int lastStartId;

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        lock (stateGate)
        {
            activeInstance = this;
        }
        EnsureNotificationChannel();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        lastStartId = startId;
        EnsureNotificationChannel();

        var startedViaForegroundService = intent?.GetBooleanExtra(ExtraForegroundStart, false) == true;
        var action = intent?.Action;
        switch (action)
        {
            case ActionStartRecording:
                HandleStartRecordingCommand();
                break;
            case ActionStopRecording:
                HandleStopRecordingCommand(startedViaForegroundService);
                break;
            case ActionRunBackgroundTask:
                HandleRunBackgroundTaskCommand();
                break;
            case ActionCancelBackgroundTask:
                HandleCancelBackgroundTaskCommand(startedViaForegroundService);
                break;
            case ActionTogglePause:
                if (Model.IsListening)
                {
                    Model.TogglePaused();
                    if (startedViaForegroundService && !isForeground)
                    {
                        StartMicForeground(BuildRecordingNotification(TimeSpan.Zero, silenced: micSilenced, paused: Model.IsPaused, muted: Model.IsMicMuted));
                    }
                    UpdateRecordingNotification();
                }
                else
                {
                    EnsureForegroundIfNeeded(startedViaForegroundService);
                    if (!IsBusy) FinishAndStopSelf();
                }
                break;
            default:
                if (!IsBusy)
                {
                    StartPostProcessForeground(BuildPostProcessNotification());
                    FinishAndStopSelf();
                }
                break;
        }

        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        StopDurationTick();
        EnsureModelStateSubscribed(false);
        DetachActiveMic();
        CancelAndResetServiceState(clearActiveInstance: true);
        ReleaseWakeLock();
        base.OnDestroy();
    }

    [SupportedOSPlatform("android35.0")]
    public override void OnTimeout(int startId, [GeneratedEnum] ForegroundService fgsType)
    {
        Log.Debug($"fgs: timeout (startId={startId}, type={fgsType})");
        CancelAndResetServiceState(clearActiveInstance: false);
        FinishAndStopSelf();
        if (OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            base.OnTimeout(startId, fgsType);
        }
    }

    private void CancelAndResetServiceState(bool clearActiveInstance)
    {
        BackgroundJob? runningJob;
        List<BackgroundJob>? droppedJobs = null;
        var shouldStopModel = false;

        lock (stateGate)
        {
            if (clearActiveInstance && ReferenceEquals(activeInstance, this))
            {
                activeInstance = null;
            }

            if (phase is ServicePhase.StartingRecording or ServicePhase.Recording)
            {
                shouldStopModel = true;
            }

            runningJob = activeJob;
            activeJob = null;

            if (pendingJobs.Count > 0)
            {
                droppedJobs = [.. pendingJobs];
                pendingJobs.Clear();
            }

            phase = ServicePhase.Idle;
            pendingStart = null;
            stopRequestedBeforeStart = false;
            sessionToken++;
        }

        if (shouldStopModel)
        {
            try { Model.StopListeningInternal(); } catch { }
        }

        runningJob?.RequestCancel();
        if (droppedJobs != null)
        {
            foreach (var job in droppedJobs)
            {
                job.RequestCancel();
                job.DisposeCts();
            }
        }
    }

    private void HandleStartRecordingCommand()
    {
        MeetingStart request;
        long myToken;
        bool abortedBeforeStart;
        ServicePhase currentPhase;
        string? activeTaskTitle = null;
        lock (stateGate)
        {
            if (phase == ServicePhase.Idle)
            {
                sessionToken++;
                phase = ServicePhase.StartingRecording;
            }
            myToken = sessionToken;
            currentPhase = phase;
            abortedBeforeStart = stopRequestedBeforeStart || phase != ServicePhase.StartingRecording;
            request = pendingStart ?? new MeetingStart(null, MeetingUpdates.Defaults);
            pendingStart = null;
            if (currentPhase == ServicePhase.BackgroundTask)
            {
                activeTaskTitle = activeJob?.Title
                    ?? (pendingJobs.Count > 0 ? pendingJobs.Peek().Title : null);
            }
        }

        if (abortedBeforeStart)
        {
            if (currentPhase == ServicePhase.StartingRecording)
            {
                // Satisfy Android's 5s FGS start contract before transitioning through PostProcessing to Idle.
                if (StartMicForeground(BuildRecordingNotification(TimeSpan.Zero, silenced: false)))
                    AcquireWakeLock();
                TransitionToPostProcessingOrFinish(myToken);
            }
            else if (currentPhase == ServicePhase.PostProcessing)
            {
                var notice = BuildPostProcessNotification();
                if (!StartPostProcessForeground(notice) && !isForeground)
                    try { Notify(notice); } catch { }
            }
            else if (currentPhase == ServicePhase.BackgroundTask)
            {
                var notice = BuildBackgroundTaskNotification(activeTaskTitle ?? L.T("正在处理…"), -1);
                if (!StartPostProcessForeground(notice) && !isForeground)
                    try { Notify(notice); } catch { }
            }
            return;
        }

        // Enter foreground immediately with microphone type to satisfy Android's 5s start budget.
        // On Android 14-16 background starts without microphone FGS eligibility, fail softly instead of crashing.
        if (!StartMicForeground(BuildRecordingNotification(TimeSpan.Zero, silenced: false)))
        {
            lock (stateGate)
            {
                if (sessionToken == myToken && phase == ServicePhase.StartingRecording)
                {
                    phase = ServicePhase.Idle;
                    stopRequestedBeforeStart = false;
                }
            }
            Model.Say(L.T("无法打开麦克风：") + L.T("请在系统设置 › 应用 › 电池中允许后台运行"));
            FinishAndStopSelf();
            return;
        }
        AcquireWakeLock();

        // Android AudioRecord streams continuous hardware-clocked PCM (including during silence), so
        // wrapping it in SteadySource is unnecessary and can inject artificial silence holes on jitter.
        var mic = new AndroidMicSource(this)
        {
            IsMuted = Model.IsMicMuted,
        };

        Action<bool> onSilenced = silenced =>
        {
            Model.ReportMicSilenced(silenced);
            mainHandler.Post(() =>
            {
                lock (stateGate)
                {
                    if (phase != ServicePhase.Recording || myToken != sessionToken) return;
                    micSilenced = silenced;
                }
                UpdateRecordingNotification();
            });
        };

        Action<string> onFailed = _ => mainHandler.Post(() => HandleMicFailed(myToken));

        mic.SilencedChanged += onSilenced;
        mic.Failed += onFailed;

        lock (stateGate)
        {
            activeMic = mic;
            activeSilencedHandler = onSilenced;
            activeFailedHandler = onFailed;
            micSilenced = false;
        }

        EnsureModelStateSubscribed(true);
        _ = StartRecordingSessionAsync(myToken, mic, request);
    }

    private async Task StartRecordingSessionAsync(long myToken, AndroidMicSource mic, MeetingStart request)
    {
        bool started;
        try
        {
            started = await Model.StartListeningInternalAsync(mic, request);
        }
        catch (Exception e)
        {
            Log.Debug($"fgs: start listening threw ({e.GetType().Name}: {e.Message})");
            started = false;
        }

        bool superseded;
        lock (stateGate)
        {
            superseded = myToken != sessionToken
                || phase != ServicePhase.StartingRecording
                || stopRequestedBeforeStart;

            if (!superseded && started)
            {
                phase = ServicePhase.Recording;
                recordingStartElapsedMs = SystemClock.ElapsedRealtime();
                pausedAtElapsedMs = 0;
                totalPausedMs = 0;
                lastKnownPaused = false;
                micSilenced = Model.IsMicSilenced;
            }
        }

        if (superseded)
        {
            DetachMicIfMatches(mic);
            try { mic.Dispose(); } catch { }
            return;
        }

        if (!started)
        {
            DetachMicIfMatches(mic);
            try { mic.Dispose(); } catch { }

            var resumedExisting = false;
            if (Model.IsListening)
            {
                lock (stateGate)
                {
                    if (myToken == sessionToken && phase == ServicePhase.StartingRecording && !stopRequestedBeforeStart)
                    {
                        phase = ServicePhase.Recording;
                        if (recordingStartElapsedMs == 0)
                            recordingStartElapsedMs = SystemClock.ElapsedRealtime();
                        micSilenced = Model.IsMicSilenced;
                        resumedExisting = true;
                    }
                }
            }

            if (resumedExisting)
            {
                if (!Model.IsListening)
                {
                    OnModelStateChanged();
                    return;
                }
                UpdateRecordingNotification();
                return;
            }

            TransitionToPostProcessingOrFinish(myToken);
            return;
        }

        UpdateRecordingNotification();
    }

    private void HandleStopRecordingCommand(bool startedViaForegroundService)
    {
        long myToken;
        ServicePhase currentPhase;
        string? activeTaskTitle = null;
        lock (stateGate)
        {
            currentPhase = phase;
            if (phase is ServicePhase.PostProcessing or ServicePhase.BackgroundTask)
            {
                if (phase == ServicePhase.BackgroundTask)
                {
                    activeTaskTitle = activeJob?.Title
                        ?? (pendingJobs.Count > 0 ? pendingJobs.Peek().Title : null);
                }
                myToken = -1;
            }
            else
            {
                if (phase == ServicePhase.Idle)
                {
                    sessionToken++;
                }

                myToken = sessionToken;
                stopRequestedBeforeStart = true;
                phase = ServicePhase.PostProcessing;
            }
        }

        if (myToken < 0)
        {
            if (startedViaForegroundService && !isForeground)
            {
                var notice = currentPhase == ServicePhase.BackgroundTask
                    ? BuildBackgroundTaskNotification(activeTaskTitle ?? L.T("正在处理…"), -1)
                    : BuildPostProcessNotification();
                StartPostProcessForeground(notice);
            }
            return;
        }

        // Satisfy Android 8+ startForeground() contract whenever invoked via GetForegroundService,
        // including stop requests arriving during Idle or StartingRecording with no post-processing.
        EnsureForegroundIfNeeded(startedViaForegroundService);

        StopDurationTick();
        DetachActiveMic();
        Model.StopListeningInternal();
        BeginPostProcessingOrFinish(myToken);
    }

    private void HandleMicFailed(long failedToken)
    {
        long myToken;
        lock (stateGate)
        {
            if (failedToken != sessionToken || phase is not (ServicePhase.StartingRecording or ServicePhase.Recording))
            {
                return;
            }
            myToken = sessionToken;
            stopRequestedBeforeStart = true;
            phase = ServicePhase.PostProcessing;
        }

        StopDurationTick();
        DetachActiveMic();
        Model.StopListeningInternal();
        BeginPostProcessingOrFinish(myToken);
    }

    private void OnModelStateChanged()
    {
        long myToken = -1;
        AndroidMicSource? micToSync = null;
        var shouldRefreshNotification = false;
        lock (stateGate)
        {
            if (phase == ServicePhase.Recording && !Model.IsListening)
            {
                myToken = sessionToken;
                stopRequestedBeforeStart = true;
                phase = ServicePhase.PostProcessing;
            }
            else if (phase is ServicePhase.StartingRecording or ServicePhase.Recording)
            {
                micToSync = activeMic;
                shouldRefreshNotification = true;
            }
        }

        if (micToSync != null)
            micToSync.IsMuted = Model.IsMicMuted;

        if (myToken < 0)
        {
            if (shouldRefreshNotification) UpdateRecordingNotification();
            return;
        }

        Log.Debug("fgs: meeting stopped by controller, checking post-processing");
        StopDurationTick();
        DetachActiveMic();
        BeginPostProcessingOrFinish(myToken);
    }

    private void TransitionToPostProcessingOrFinish(long myToken)
    {
        lock (stateGate)
        {
            if (myToken != sessionToken || phase != ServicePhase.StartingRecording) return;
            phase = ServicePhase.PostProcessing;
        }
        BeginPostProcessingOrFinish(myToken);
    }

    private void BeginPostProcessingOrFinish(long myToken)
    {
        EnsureModelStateSubscribed(false);

        var needsPostProcess = (Model.Meeting?.IsRedoing == true) || Model.Notes.IsBusy;
        if (!needsPostProcess)
        {
            FinishPostProcessingAndDrainOrStop(myToken);
            return;
        }

        var postNotice = BuildPostProcessNotification();
        if (StartPostProcessForeground(postNotice) || isForeground)
        {
            AcquireWakeLock();
        }
        else
        {
            // Keep post-processing alive with a regular notification fallback rather than crashing or holding WakeLock without FGS.
            try { Notify(postNotice); } catch { }
        }
        _ = WaitForPostProcessingAsync(myToken);
    }

    private async Task WaitForPostProcessingAsync(long myToken)
    {
        try
        {
            await Model.WaitAllPostProcessingAsync();
        }
        catch (Exception e)
        {
            Log.Debug($"fgs: WaitAllPostProcessingAsync failed ({e.GetType().Name})");
        }

        FinishPostProcessingAndDrainOrStop(myToken);
    }

    private void FinishPostProcessingAndDrainOrStop(long myToken)
    {
        bool startDrain = false;
        bool stopNow = false;
        lock (stateGate)
        {
            if (myToken != sessionToken || phase != ServicePhase.PostProcessing)
            {
                return;
            }

            if (pendingJobs.Count > 0)
            {
                phase = ServicePhase.BackgroundTask;
                if (!isDrainingJobs)
                {
                    isDrainingJobs = true;
                    startDrain = true;
                }
            }
            else
            {
                phase = ServicePhase.Idle;
                stopRequestedBeforeStart = false;
                stopNow = true;
            }
        }

        if (startDrain)
        {
            _ = DrainBackgroundJobsAsync();
        }
        else if (stopNow)
        {
            FinishAndStopSelf();
        }
    }

    private void HandleRunBackgroundTaskCommand()
    {
        string initialTitle;
        bool startDrain = false;
        bool stopNow = false;
        bool alreadyRecording;
        lock (stateGate)
        {
            alreadyRecording = phase is ServicePhase.StartingRecording or ServicePhase.Recording;
            initialTitle = pendingJobs.Count > 0 ? pendingJobs.Peek().Title
                : activeJob?.Title ?? L.T("正在处理…");
        }

        if (alreadyRecording) return;

        if (!StartPostProcessForeground(BuildBackgroundTaskNotification(initialTitle, -1)) && !isForeground)
        {
            List<BackgroundJob> dropped = [];
            var postProcessingOwned = false;
            lock (stateGate)
            {
                if (phase == ServicePhase.PostProcessing)
                {
                    postProcessingOwned = true;
                }
                else if (phase == ServicePhase.BackgroundTask && activeJob == null)
                {
                    while (pendingJobs.Count > 0)
                        dropped.Add(pendingJobs.Dequeue());
                    phase = ServicePhase.Idle;
                }
            }
            if (postProcessingOwned) return;
            if (dropped.Count > 0)
            {
                foreach (var job in dropped)
                {
                    job.DisposeCts();
                    job.InvokeOnCancelOnce();
                }
                Model.Say(L.T("请在系统设置 › 应用 › 电池中允许后台运行"));
                FinishAndStopSelf();
                return;
            }
            FinishAndStopSelf();
            return;
        }
        AcquireWakeLock();

        lock (stateGate)
        {
            if (phase == ServicePhase.PostProcessing)
            {
                // Post-processing owns the foreground notification and will drain pendingJobs next.
                return;
            }

            if (pendingJobs.Count == 0 && activeJob == null)
            {
                phase = ServicePhase.Idle;
                stopNow = true;
            }
            else
            {
                phase = ServicePhase.BackgroundTask;
                if (!isDrainingJobs)
                {
                    isDrainingJobs = true;
                    startDrain = true;
                }
            }
        }

        if (stopNow)
        {
            FinishAndStopSelf();
            return;
        }

        if (startDrain)
        {
            _ = DrainBackgroundJobsAsync();
        }
    }

    private void HandleCancelBackgroundTaskCommand(bool startedViaForegroundService)
    {
        BackgroundJob? job;
        bool shouldStop;
        ServicePhase currentPhase;
        string? activeTaskTitle = null;
        lock (stateGate)
        {
            job = activeJob;
            currentPhase = phase;
            if (currentPhase == ServicePhase.BackgroundTask)
            {
                activeTaskTitle = job?.Title
                    ?? (pendingJobs.Count > 0 ? pendingJobs.Peek().Title : null);
            }
            shouldStop = phase == ServicePhase.Idle && job == null && pendingJobs.Count == 0;
        }

        if (startedViaForegroundService && !isForeground)
        {
            var notice = currentPhase == ServicePhase.BackgroundTask
                ? BuildBackgroundTaskNotification(activeTaskTitle ?? L.T("正在处理…"), -1)
                : BuildPostProcessNotification();
            StartPostProcessForeground(notice);
        }

        if (job != null)
        {
            job.RequestCancel();
            return;
        }

        if (shouldStop)
        {
            FinishAndStopSelf();
        }
    }

    private async Task DrainBackgroundJobsAsync()
    {
        while (true)
        {
            BackgroundJob job;
            lock (stateGate)
            {
                if (pendingJobs.Count == 0)
                {
                    isDrainingJobs = false;
                    activeJob = null;
                    if (phase == ServicePhase.BackgroundTask)
                    {
                        phase = ServicePhase.Idle;
                    }
                    break;
                }

                job = pendingJobs.Dequeue();
                activeJob = job;
                phase = ServicePhase.BackgroundTask;
            }

            var taskNotice = BuildBackgroundTaskNotification(job.Title, -1);
            if (!StartPostProcessForeground(taskNotice))
            {
                if (!isForeground)
                {
                    List<BackgroundJob> remaining = [];
                    lock (stateGate)
                    {
                        if (ReferenceEquals(activeJob, job)) activeJob = null;
                        isDrainingJobs = false;
                        while (pendingJobs.Count > 0)
                            remaining.Add(pendingJobs.Dequeue());
                        if (phase == ServicePhase.BackgroundTask)
                            phase = ServicePhase.Idle;
                    }
                    job.RequestCancel();
                    job.DisposeCts();
                    foreach (var q in remaining)
                    {
                        q.DisposeCts();
                        q.InvokeOnCancelOnce();
                    }
                    Model.Say(L.T("请在系统设置 › 应用 › 电池中允许后台运行"));
                    break;
                }
                try { Notify(taskNotice); } catch { }
            }
            AcquireWakeLock();

            long lastNotifyMs = 0;
            var progress = new InlineProgress<double>(value =>
            {
                var now = SystemClock.ElapsedRealtime();
                if (value < 1.0 && now - Interlocked.Read(ref lastNotifyMs) < 250) return;
                Interlocked.Exchange(ref lastNotifyMs, now);

                mainHandler.Post(() =>
                {
                    lock (stateGate)
                    {
                        if (!ReferenceEquals(activeJob, job) || phase != ServicePhase.BackgroundTask) return;
                    }
                    Notify(BuildBackgroundTaskNotification(job.Title, value));
                });
            });

            try
            {
                await Task.Run(() => job.Work(progress, job.Token), job.Token);
            }
            catch (System.OperationCanceledException)
            {
                job.InvokeOnCancelOnce();
            }
            catch (Exception e)
            {
                Log.Debug($"fgs: background task failed ({e.GetType().Name}: {e.Message})");
            }
            finally
            {
                lock (stateGate)
                {
                    if (ReferenceEquals(activeJob, job)) activeJob = null;
                }
                job.DisposeCts();
            }
        }

        FinishAndStopSelf();
    }

    private void FinishAndStopSelf()
    {
        lock (stateGate)
        {
            if (phase != ServicePhase.Idle || pendingJobs.Count > 0 || activeJob != null)
            {
                return;
            }
        }

        StopDurationTick();
        EnsureModelStateSubscribed(false);
        DetachActiveMic();
        ReleaseWakeLock();
        if (isForeground)
        {
            StopForeground(StopForegroundFlags.Remove);
            isForeground = false;
        }

        if (lastStartId > 0) StopSelfResult(lastStartId);
        else StopSelf();
    }

    private void EnsureModelStateSubscribed(bool subscribe)
    {
        if (subscribe && !subscribedToModelState)
        {
            Model.StateChanged += OnModelStateChanged;
            subscribedToModelState = true;
        }
        else if (!subscribe && subscribedToModelState)
        {
            Model.StateChanged -= OnModelStateChanged;
            subscribedToModelState = false;
        }
    }

    private void DetachActiveMic()
    {
        AndroidMicSource? mic;
        Action<bool>? onSilenced;
        Action<string>? onFailed;

        lock (stateGate)
        {
            mic = activeMic;
            activeMic = null;
            onSilenced = activeSilencedHandler;
            activeSilencedHandler = null;
            onFailed = activeFailedHandler;
            activeFailedHandler = null;
        }

        if (mic != null)
        {
            if (onSilenced != null) mic.SilencedChanged -= onSilenced;
            if (onFailed != null) mic.Failed -= onFailed;
        }
    }

    private void DetachMicIfMatches(AndroidMicSource target)
    {
        Action<bool>? onSilenced = null;
        Action<string>? onFailed = null;
        var matched = false;

        lock (stateGate)
        {
            if (ReferenceEquals(activeMic, target))
            {
                matched = true;
                activeMic = null;
                onSilenced = activeSilencedHandler;
                activeSilencedHandler = null;
                onFailed = activeFailedHandler;
                activeFailedHandler = null;
            }
        }

        if (matched)
        {
            if (onSilenced != null) target.SilencedChanged -= onSilenced;
            if (onFailed != null) target.Failed -= onFailed;
        }
    }

    private static void StopDurationTick() { }

    private void UpdateRecordingNotification()
    {
        bool silenced;
        long startMs;
        var nowMs = SystemClock.ElapsedRealtime();
        var paused = Model.IsPaused;
        long fallbackElapsedMs;
        lock (stateGate)
        {
            if (phase is not (ServicePhase.StartingRecording or ServicePhase.Recording)) return;
            silenced = micSilenced;
            startMs = recordingStartElapsedMs;
            if (paused && !lastKnownPaused)
            {
                lastKnownPaused = true;
                pausedAtElapsedMs = nowMs;
            }
            else if (!paused && lastKnownPaused)
            {
                if (pausedAtElapsedMs > 0)
                    totalPausedMs += Math.Max(0, nowMs - pausedAtElapsedMs);
                pausedAtElapsedMs = 0;
                lastKnownPaused = false;
            }
            var effectiveNow = paused && pausedAtElapsedMs > 0 ? pausedAtElapsedMs : nowMs;
            fallbackElapsedMs = startMs > 0 ? Math.Max(0, effectiveNow - startMs - totalPausedMs) : 0;
        }

        var elapsed = Model.Meeting?.IsListening == true
            ? TimeSpan.FromSeconds(Model.Meeting.ElapsedSeconds)
            : TimeSpan.FromMilliseconds(fallbackElapsedMs);
        Notify(BuildRecordingNotification(elapsed, silenced, paused: paused, muted: Model.IsMicMuted));
    }

    private void EnsureNotificationChannel()
    {
        if (GetSystemService(NotificationService) is not NotificationManager nm) return;
        var channel = new NotificationChannel(ChannelId, L.T("会议记录"), NotificationImportance.Low);
        channel.SetShowBadge(false);
        nm.CreateNotificationChannel(channel);
    }

    private void Notify(Notification notification)
    {
        if (GetSystemService(NotificationService) is not NotificationManager nm) return;
        nm.Notify(NotificationId, notification);
    }

    private void EnsureForegroundIfNeeded(bool startedViaForegroundService, Notification? fallback = null)
    {
        if (startedViaForegroundService && !isForeground)
        {
            StartPostProcessForeground(fallback ?? BuildPostProcessNotification());
        }
    }

    private static bool IsForegroundStartBlocked(Exception e) =>
        e is Java.Lang.SecurityException
        || e is Java.Lang.IllegalStateException
        || (OperatingSystem.IsAndroidVersionAtLeast(31) && e is ForegroundServiceStartNotAllowedException)
        || (OperatingSystem.IsAndroidVersionAtLeast(34) && e is InvalidForegroundServiceTypeException);

    private bool StartMicForeground(Notification notification)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
                StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
            else
                StartForeground(NotificationId, notification);
            isForeground = true;
            return true;
        }
        catch (Exception e) when (IsForegroundStartBlocked(e))
        {
            Log.Debug($"fgs: StartMicForeground blocked ({e.GetType().Name}: {e.Message})");
            return false;
        }
    }

    private bool StartPostProcessForeground(Notification notification)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(35))
                StartForeground(NotificationId, notification, ForegroundService.TypeMediaProcessing);
            else if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            else
                StartForeground(NotificationId, notification);
            isForeground = true;
            return true;
        }
        catch (Exception e) when (IsForegroundStartBlocked(e))
        {
            Log.Debug($"fgs: StartPostProcessForeground blocked ({e.GetType().Name}: {e.Message})");
            return false;
        }
    }

    private void AcquireWakeLock()
    {
        lock (wakeLockGate)
        {
            if (wakeLock?.IsHeld == true) return;
            var pm = GetSystemService(PowerService) as PowerManager;
            wakeLock = pm?.NewWakeLock(WakeLockFlags.Partial, WakeLockTag);
            if (wakeLock == null) return;
            wakeLock.SetReferenceCounted(false);
            wakeLock.Acquire(WakeLockTimeoutMs);
        }
    }

    private void ReleaseWakeLock()
    {
        lock (wakeLockGate)
        {
            if (wakeLock == null) return;
            try
            {
                if (wakeLock.IsHeld) wakeLock.Release();
            }
            catch { }
            try { wakeLock.Dispose(); } catch { }
            wakeLock = null;
        }
    }

    private Notification BuildRecordingNotification(TimeSpan elapsed, bool silenced, bool paused = false, bool muted = false)
    {
        var duration = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        var contentText = paused
            ? $"{duration} · {L.T("已暂停")}"
            : muted
                ? L.T("已闭麦")
                : silenced
                    ? L.T("麦克风被系统静音")
                    : L.T("收听中");

        var builder = CreateBaseNotificationBuilder(
                title: Brand.Name + (paused ? L.T(" · 已暂停") : L.T(" · 正在记录")),
                text: contentText,
                accentColorResId: paused || silenced ? Resource.Color.flora_warn : muted ? Resource.Color.flora_danger_btn_bg : Resource.Color.flora_on_air_btn_bg,
                category: NotificationCompat.CategoryService)
            .AddAction(0, paused ? L.T("继续") : L.T("暂停"), BuildServicePendingIntent(ActionTogglePause, RequestCodeTogglePause))!
            .AddAction(0, L.T("结束会议"), BuildServicePendingIntent(ActionStopRecording, RequestCodeStop))!;

        // Use Android's native Chronometer while actively recording to eliminate 1 Hz Binder IPC wakeups.
        if (paused)
        {
            builder.SetUsesChronometer(false)!.SetShowWhen(false);
        }
        else
        {
            var elapsedMs = Math.Max(0L, (long)Math.Round(elapsed.TotalMilliseconds));
            var baseWhen = Java.Lang.JavaSystem.CurrentTimeMillis() - elapsedMs;
            builder.SetShowWhen(true)!.SetUsesChronometer(true)!.SetWhen(baseWhen);
        }

        return builder.Build()!;
    }

    private Notification BuildPostProcessNotification()
    {
        return CreateBaseNotificationBuilder(
                title: Brand.Name,
                text: Model.Notes.IsBusy ? L.T("纪要整理中…") : L.T("正在处理本机录音…"),
                accentColorResId: Resource.Color.flora_primary_btn_bg,
                category: NotificationCompat.CategoryProgress)
            .SetProgress(0, 0, true)!
            .Build()!;
    }

    private Notification BuildBackgroundTaskNotification(string title, double progressValue)
    {
        var indeterminate = progressValue < 0 || double.IsNaN(progressValue);
        var clamped = indeterminate ? 0.0 : Math.Clamp(progressValue, 0.0, 1.0);
        var permille = (int)Math.Round(clamped * 1000.0);
        var text = indeterminate ? L.T("正在处理…") : $"{(int)Math.Round(clamped * 100.0)}%";

        return CreateBaseNotificationBuilder(
                title: title,
                text: text,
                accentColorResId: Resource.Color.flora_primary_btn_bg,
                category: NotificationCompat.CategoryProgress)
            .SetProgress(1000, permille, indeterminate)!
            .AddAction(0, L.T("取消"), BuildServicePendingIntent(ActionCancelBackgroundTask, RequestCodeCancelTask))!
            .Build()!;
    }

    private NotificationCompat.Builder CreateBaseNotificationBuilder(
        string title,
        string text,
        int accentColorResId,
        string category)
    {
        return new NotificationCompat.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_notification_mic)!
            .SetContentTitle(title)!
            .SetContentText(text)!
            .SetColor(UI.AndroidTheme.ColorOf(this, accentColorResId))!
            .SetOngoing(true)!
            .SetOnlyAlertOnce(true)!
            .SetShowWhen(false)!
            .SetCategory(category)!
            .SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate)!
            .SetContentIntent(BuildLaunchAppPendingIntent())!;
    }

    private PendingIntent BuildLaunchAppPendingIntent()
    {
        var launchIntent = new Intent(this, typeof(MainActivity));
        launchIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(
            this,
            RequestCodeLaunch,
            launchIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private PendingIntent BuildServicePendingIntent(string action, int requestCode)
    {
        var intent = new Intent(this, typeof(MeetingForegroundService));
        intent.SetAction(action);
        intent.PutExtra(ExtraForegroundStart, true);
        return PendingIntent.GetForegroundService(
            this,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
