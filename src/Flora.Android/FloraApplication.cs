using Android.App;
using Android.Content;
using Android.Runtime;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;

namespace Flora.App;

[Application(Name = "app.echonote.mobile.FloraApplication")]
public sealed class FloraApplication : Application
{
    public static AndroidAppModel CurrentModel { get; private set; } = null!;
    private ActivityScreenSecurityRegistrar? screenSecurityRegistrar;

    public FloraApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        base.OnCreate();

        Log.Echo = line => Android.Util.Log.Info("Flora", line);
        AndroidEnvironment.UnhandledExceptionRaiser += (_, args) =>
        {
            Log.Debug($"app: unhandled android exception ({args.Exception.GetType().Name})");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var typeName = args.ExceptionObject?.GetType().Name ?? "Unknown";
            Log.Debug($"app: unhandled domain exception ({typeName})");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Debug($"app: unobserved task exception ({args.Exception.GetType().Name})");
            args.SetObserved();
        };

        AndroidPaths.Init(this);
        AIKey.Backend = new AndroidKeyStore();
        CurrentModel = new AndroidAppModel();
        screenSecurityRegistrar = new ActivityScreenSecurityRegistrar(CurrentModel);
        RegisterActivityLifecycleCallbacks(screenSecurityRegistrar);
        UI.AndroidTheme.Apply(CurrentModel.Settings.Theme);
        CurrentModel.IsBackgroundServiceBusy = () => MeetingForegroundService.IsBusy || PocketRecorder.Active;
        CurrentModel.OnStartMeetingRequested = (ctx, request) =>
        {
            MeetingForegroundService.StartRecording(ctx, request);
            return Task.CompletedTask;
        };
        CurrentModel.OnStopMeetingRequested = MeetingForegroundService.RequestStopRecording;
        FloatingSubtitleOverlay.Attach(this, CurrentModel);
        CurrentModel.StateChanged += () => QuickRecordWidgetProvider.RefreshAll(this, CurrentModel.IsListening);
        L.Changed += () => QuickRecordWidgetProvider.RefreshAll(this, CurrentModel.IsListening);
        QuickRecordWidgetProvider.RefreshAll(this, CurrentModel.IsListening);
        Log.Debug("app: android started");
    }

    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);
        if (level is TrimMemory.RunningLow or TrimMemory.RunningCritical
            or TrimMemory.UiHidden or TrimMemory.Background
            || (int)level >= (int)TrimMemory.UiHidden)
        {
            CurrentModel?.ReleaseIdleModels();
        }
    }
}
