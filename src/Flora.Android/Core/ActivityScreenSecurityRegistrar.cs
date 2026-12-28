using Android.App;
using Android.OS;

namespace Flora.App.Core;

/// Enforces opt-in FLAG_SECURE across all Activities via Application.IActivityLifecycleCallbacks
/// and dynamically updates live Activities whenever BlockScreenCapture changes.
internal sealed class ActivityScreenSecurityRegistrar : Java.Lang.Object, Application.IActivityLifecycleCallbacks
{
    private readonly AndroidAppModel model;
    private readonly object gate = new();
    private readonly List<WeakReference<Activity>> liveActivities = [];
    private bool lastBlockScreenCapture;
    private bool disposed;

    public ActivityScreenSecurityRegistrar(AndroidAppModel model)
    {
        this.model = model ?? throw new ArgumentNullException(nameof(model));
        lastBlockScreenCapture = model.BlockScreenCapture;
        model.StateChanged += OnModelStateChanged;
    }

    public void OnActivityCreated(Activity activity, Bundle? savedInstanceState)
    {
        TrackActivity(activity);
        ApplyIfAlive(activity);
    }

    public void OnActivityResumed(Activity activity)
    {
        TrackActivity(activity);
        ApplyIfAlive(activity);
    }

    public void OnActivityStarted(Activity activity) { }
    public void OnActivityPaused(Activity activity) { }
    public void OnActivityStopped(Activity activity) { }
    public void OnActivitySaveInstanceState(Activity activity, Bundle outState) { }
    public void OnActivityDestroyed(Activity activity) => UntrackActivity(activity);

    private void OnModelStateChanged()
    {
        var current = model.BlockScreenCapture;
        List<Activity> targets;
        lock (gate)
        {
            if (disposed || current == lastBlockScreenCapture) return;
            lastBlockScreenCapture = current;
            targets = CollectAliveLocked();
        }
        if (targets.Count == 0) return;
        model.Ui(() =>
        {
            foreach (var activity in targets) ApplyIfAlive(activity);
        });
    }

    private void ApplyIfAlive(Activity activity)
    {
        if (!activity.IsFinishing && !activity.IsDestroyed) model.ApplyScreenSecurity(activity);
    }

    private void TrackActivity(Activity activity)
    {
        lock (gate)
        {
            if (disposed) return;
            var alreadyTracked = false;
            for (var i = liveActivities.Count - 1; i >= 0; i--)
            {
                if (!liveActivities[i].TryGetTarget(out var target) || target.IsDestroyed)
                    liveActivities.RemoveAt(i);
                else if (ReferenceEquals(target, activity))
                    alreadyTracked = true;
            }
            if (!alreadyTracked) liveActivities.Add(new WeakReference<Activity>(activity));
        }
    }

    private void UntrackActivity(Activity activity)
    {
        lock (gate)
        {
            for (var i = liveActivities.Count - 1; i >= 0; i--)
            {
                if (!liveActivities[i].TryGetTarget(out var target) || target.IsDestroyed || ReferenceEquals(target, activity))
                    liveActivities.RemoveAt(i);
            }
        }
    }

    private List<Activity> CollectAliveLocked()
    {
        var targets = new List<Activity>(liveActivities.Count);
        for (var i = liveActivities.Count - 1; i >= 0; i--)
        {
            if (!liveActivities[i].TryGetTarget(out var target) || target.IsDestroyed)
                liveActivities.RemoveAt(i);
            else if (!target.IsFinishing)
                targets.Add(target);
        }
        return targets;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            model.StateChanged -= OnModelStateChanged;
            lock (gate) liveActivities.Clear();
        }
        base.Dispose(disposing);
    }
}
