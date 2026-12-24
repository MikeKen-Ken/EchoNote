using Android.App.Job;
using Android.Content;
using Android.Net;
using Android.Runtime;

namespace Flora.App.Platform;

// The process may disappear at any time. Scheduling only supplies wakeups. The audio files
// and per-recording receipts, not the scheduler or an Activity, own the pending work.
public static class PocketJobs
{
    public const string Key = "echo-lan-pc";
    private const int JobId = 47683;
    private static readonly object Gate = new();
    public static PocketSync Sync { get; } = new(PocketRecorder.Folder);
    private static WifiChanges? changes;

    private sealed class WifiChanges(Context app) : ConnectivityManager.NetworkCallback
    {
        private Android.Net.Network? current;
        public override void OnCapabilitiesChanged(Android.Net.Network network, NetworkCapabilities caps)
        {
            if (!caps.HasTransport(TransportType.Wifi) && !caps.HasTransport(TransportType.Ethernet)) return;
            if (network.Equals(current)) return;
            current = network;
            Kick(app);
        }
        public override void OnLost(Android.Net.Network network)
        {
            if (network.Equals(current)) current = null;
        }
    }

    private static void Observe(Context context, bool enable)
    {
        var app = context.ApplicationContext ?? context;
        if (app.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager) return;
        lock (Gate)
        {
            try
            {
                if (enable && changes == null)
                {
                    var callback = new WifiChanges(app);
                    manager.RegisterDefaultNetworkCallback(callback);
                    changes = callback;
                }
                else if (!enable && changes != null)
                {
                    manager.UnregisterNetworkCallback(changes);
                    changes = null;
                }
            }
            catch { Log.Debug("inbox: network callbacks unavailable"); }
        }
    }

    private static CancellationTokenSource generation = new();
    public static volatile bool Offline;
    public static volatile bool Running;
    public static LanPeer? Computer
    {
        get
        {
            try { return AIKey.Read(Key) is { } s ? LanPeer.Parse(s) : null; }
            catch (InvalidDataException) { return null; }
        }
    }

    private static bool OnLan(Context context)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager connectivity) return false;
        var network = connectivity.ActiveNetwork;
        if (network == null) return false;
        var caps = connectivity.GetNetworkCapabilities(network);
        return caps != null && (caps.HasTransport(TransportType.Wifi) || caps.HasTransport(TransportType.Ethernet));
    }

    private static void Schedule(Context context, bool enable)
    {
        if (context.GetSystemService(Context.JobSchedulerService) is not JobScheduler scheduler)
            throw new InvalidOperationException();
        if (!enable) { scheduler.Cancel(JobId); return; }
        if (scheduler.GetPendingJob(JobId) != null) return;
        var service = new ComponentName(context, Java.Lang.Class.FromType(typeof(PocketJobService)));
        using var info = new JobInfo.Builder(JobId, service)
            .SetRequiredNetworkType(NetworkType.Any)!
            .SetPeriodic(15 * 60 * 1000L)!
            .SetPersisted(true)!.Build();
        if (info == null || scheduler.Schedule(info) != JobScheduler.ResultSuccess)
            throw new InvalidOperationException();
    }

    public static void Configure(Context context, LanPeer peer, bool enabled)
    {
        lock (Gate)
        {
            generation.Cancel();
            generation.Dispose();
            generation = new();
            Offline = false;
            if (enabled)
            {
                Schedule(context, true);
                Sync.SetAutomatic(peer, true);
                Observe(context, true);
            }
            else
            {
                Sync.SetAutomatic(peer, false);
                Observe(context, false);
                Schedule(context, false);
            }
        }
        if (enabled) Kick(context);
    }

    public static void Kick(Context context, bool restore = false)
    {
        var app = context.ApplicationContext ?? context;
        if (restore && Computer is { } pc && Sync.Enabled(pc))
        {
            Observe(app, true);
            try { Schedule(app, true); }
            catch { Log.Debug("inbox: scheduler unavailable"); }
        }
        _ = Run(app, default);
    }

    internal static async Task Run(Context context, CancellationToken stopped)
    {
        CancellationTokenSource run;
        LanPeer? peer;
        lock (Gate)
        {
            peer = Computer;
            if (Running || peer == null || !Sync.Enabled(peer) || PocketRecorder.Active) return;
            Running = true;
            run = CancellationTokenSource.CreateLinkedTokenSource(stopped, generation.Token);
        }
        try
        {
            run.CancelAfter(TimeSpan.FromMinutes(8));
            if (!OnLan(context)) { Offline = true; return; }
            await Task.Run(() => Sync.RunAsync(peer, run.Token), run.Token).ConfigureAwait(false);
            Offline = false;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch { Offline = true; }
        finally { lock (Gate) { Running = false; run.Dispose(); } }
    }
}

[Register("app.echonote.mobile.Platform.PocketJobService")]
public sealed class PocketJobService : JobService
{
    private readonly object jobGate = new();
    private CancellationTokenSource? current;

    public override bool OnStartJob(JobParameters? parameters)
    {
        if (parameters == null) return false;
        CancellationTokenSource? previous;
        var run = new CancellationTokenSource();
        lock (jobGate)
        {
            previous = current;
            current = run;
        }
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        _ = Execute(parameters, run);
        return true;
    }

    private async Task Execute(JobParameters parameters, CancellationTokenSource run)
    {
        try
        {
            await Task.Yield();
            await PocketJobs.Run(this, run.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Debug($"inbox: job failed ({e.GetType().Name})"); }
        finally
        {
            lock (jobGate)
            {
                if (ReferenceEquals(current, run)) current = null;
                run.Dispose();
            }
            try { JobFinished(parameters, needsReschedule: false); }
            catch (Exception e) { Log.Debug($"inbox: JobFinished failed ({e.GetType().Name})"); }
        }
    }

    public override bool OnStopJob(JobParameters? parameters)
    {
        lock (jobGate)
        {
            if (current != null)
            {
                try { current.Cancel(); } catch (ObjectDisposedException) { }
                current = null;
            }
        }
        return true;
    }
}
