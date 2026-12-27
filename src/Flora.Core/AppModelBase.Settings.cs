namespace Flora;

public abstract partial class AppModelBase
{
    protected readonly object settingsIoGate = new();
    protected readonly object settingsSaveGate = new();
    private readonly object modelLoadGate = new();
    private Timer? settingsSaveTimer;
    private bool settingsSaveDirty;
    protected bool shuttingDown;

    private Task<bool>? modelLoadingTask;
    private int modelLoadEpoch;

    public bool IsModelLoading
    {
        get { lock (modelLoadGate) return modelLoadingTask is { IsCompleted: false }; }
    }

    protected int CurrentModelEpoch => Volatile.Read(ref modelLoadEpoch);
    protected int AdvanceModelEpoch() => Interlocked.Increment(ref modelLoadEpoch);

    protected void SaveSettingsNowCore()
    {
        lock (settingsIoGate)
        {
            lock (settingsSaveGate)
            {
                settingsSaveDirty = false;
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            Settings.Save();
        }
    }

    protected bool TrySaveSettingsNowCore()
    {
        lock (settingsIoGate)
        {
            lock (settingsSaveGate)
            {
                settingsSaveDirty = false;
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            return Settings.TrySave();
        }
    }

    public virtual void SaveSettings()
    {
        SaveSettingsNowCore();
        OnSettingsSaved();
        Ui(RaiseStateChanged);
    }

    /// Saves display-only settings (font size, reading scale, overlay opacity) after a short debounce
    /// so slider drags do not hammer disk I/O or broadcast full StateChanged refreshes.
    public void SaveSettingsDebounced(int delayMs = 250)
    {
        var due = Math.Max(0, delayMs);
        lock (settingsSaveGate)
        {
            if (shuttingDown) return;
            settingsSaveDirty = true;
            settingsSaveTimer ??= new Timer(_ => OnSettingsDebounceTick(), null, Timeout.Infinite, Timeout.Infinite);
            settingsSaveTimer.Change(due, Timeout.Infinite);
        }
    }

    protected virtual void OnSettingsDebounceTick()
    {
        lock (settingsSaveGate)
        {
            if (shuttingDown || !settingsSaveDirty) return;
        }
        if (!CanInvokeUi) return;
        FlushPendingSettingsSave();
    }

    public void FlushPendingSettingsSave()
    {
        lock (settingsIoGate)
        {
            bool shouldSave;
            lock (settingsSaveGate)
            {
                settingsSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                shouldSave = settingsSaveDirty;
                settingsSaveDirty = false;
            }
            if (!shouldSave) return;
            try { Settings.Save(); }
            catch (Exception ex) { Log.Debug($"settings: debounced save failed ({ex.GetType().Name})"); }
        }
    }

    private void FlushAndDisposeSettingsTimerOnShutdown()
    {
        Timer? timerToDispose;
        lock (settingsIoGate)
        {
            bool shouldSave;
            lock (settingsSaveGate)
            {
                shuttingDown = true;
                timerToDispose = settingsSaveTimer;
                settingsSaveTimer = null;
                shouldSave = settingsSaveDirty;
                settingsSaveDirty = false;
            }
            if (shouldSave)
            {
                try { Settings.Save(); }
                catch (Exception ex) { Log.Debug($"settings: shutdown flush failed ({ex.GetType().Name})"); }
            }
        }
        timerToDispose?.Dispose();
    }

    public void NotifyDisplaySettingsChanged() => RaiseDisplaySettingsChanged();

    /// Coordinates concurrent model/engine loading across callers, clearing failed tasks so subsequent calls retry cleanly.
    protected async Task<bool> RunModelLoadingAsync(Func<int, bool> loadCore, Action<Exception>? onFailure = null)
    {
        Task<bool> task;
        int epoch;
        lock (modelLoadGate)
        {
            if (Meeting != null) return true;
            if (!ModelsReady) return false;
            if (modelLoadingTask == null)
            {
                epoch = Volatile.Read(ref modelLoadEpoch);
                modelLoadingTask = Task.Run(() => loadCore(epoch));
            }
            task = modelLoadingTask;
        }

        try
        {
            var ok = await task.ConfigureAwait(false);
            if (!ok)
            {
                lock (modelLoadGate)
                {
                    if (ReferenceEquals(modelLoadingTask, task)) modelLoadingTask = null;
                }
            }
            return ok;
        }
        catch (Exception ex)
        {
            lock (modelLoadGate)
            {
                if (ReferenceEquals(modelLoadingTask, task)) modelLoadingTask = null;
            }
            onFailure?.Invoke(ex);
            return false;
        }
    }

    protected async Task WaitPendingModelLoadingAsync()
    {
        Task<bool>? pending;
        lock (modelLoadGate) pending = modelLoadingTask;
        if (pending != null)
        {
            try { await pending.ConfigureAwait(false); }
            catch { }
        }
    }

    protected void ClearModelLoadingTask()
    {
        lock (modelLoadGate) modelLoadingTask = null;
    }
}
