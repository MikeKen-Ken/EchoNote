using System.Windows.Threading;

namespace Flora.App;

internal sealed record WeChatSharedState(
    string? FolderPath,
    WeChatFolder? Folder,
    IReadOnlyDictionary<string, ChatThread> Threads,
    bool ReadFailed,
    bool Automatic)
{
    public static readonly IReadOnlyDictionary<string, ChatThread> EmptyThreads = new Dictionary<string, ChatThread>();
    public static readonly WeChatSharedState Empty = new(null, null, EmptyThreads, ReadFailed: false, Automatic: false);
}

internal enum WeChatScanStatus
{
    Ok,
    Cancelled,
    SaveFailed,
    ReadFailed,
}

internal sealed record WeChatScanResult(WeChatScanStatus Status, WeChatSharedState State, bool Unchanged);

/// Process-wide coordinator sharing one WeChatFolder snapshot, its grouped threads, and a single 8s
/// polling cadence across MainWindow and WeChatWindow. Single-file previews remain local to WeChatWindow.
internal sealed class WeChatSharedCache : IDisposable
{
    private readonly WeChatPreference preference;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer poll;
    private int subscribers;
    private int pauseCount;
    private bool suppressPreferenceChanged;
    private bool disposed;
    private CancellationTokenSource? activeScan;
    private WeChatSharedState current = WeChatSharedState.Empty;
    private Task currentTask = Task.CompletedTask;

    public WeChatSharedState Current => current;
    public Task CurrentTask => currentTask;
    public bool IsScanning => activeScan != null;
    public event Action<WeChatSharedState>? Updated;
    public event Action? PollTicked;

    public WeChatSharedCache(WeChatPreference preference, Dispatcher dispatcher)
    {
        this.preference = preference;
        this.dispatcher = dispatcher;
        poll = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(8),
        };
        poll.Tick += Poll_Tick;
    }

    public IDisposable Attach()
    {
        if (disposed) return NoopDisposable.Instance;
        if (++subscribers == 1)
        {
            preference.Changed += OnPreferenceChanged;
            if (pauseCount == 0) poll.Start();
        }
        return new ActionDisposable(Detach);
    }

    private void Detach()
    {
        if (disposed || subscribers <= 0) return;
        if (--subscribers == 0)
        {
            poll.Stop();
            preference.Changed -= OnPreferenceChanged;
            CancelActiveScan();
            current = WeChatSharedState.Empty;
            currentTask = Task.CompletedTask;
        }
    }

    public IDisposable PausePolling()
    {
        if (disposed) return NoopDisposable.Instance;
        pauseCount++;
        poll.Stop();
        return new ActionDisposable(() =>
        {
            if (disposed || pauseCount <= 0) return;
            if (--pauseCount == 0 && subscribers > 0) poll.Start();
        });
    }

    public Task<WeChatSharedState> EnsureLoadedAsync()
    {
        if (disposed) return Task.FromResult(WeChatSharedState.Empty);
        string? folder;
        try { folder = preference.Load(); }
        catch (Exception e) when (WeChatFolder.ReadError(e))
        {
            Publish(new WeChatSharedState(null, null, WeChatSharedState.EmptyThreads, ReadFailed: true, Automatic: false));
            return Task.FromResult(current);
        }
        if (folder == null)
        {
            if (current.FolderPath != null || current.Folder != null || current.ReadFailed)
                Publish(WeChatSharedState.Empty);
            return Task.FromResult(current);
        }
        if (current.Folder != null && !current.ReadFailed &&
            string.Equals(current.FolderPath, folder, StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(current);
        if (activeScan != null)
            return WaitCurrentStateAsync();
        return RefreshFromPreferenceAsync(automatic: false, forceRescan: false);
    }

    private async Task<WeChatSharedState> WaitCurrentStateAsync()
    {
        try { await currentTask; }
        catch { }
        return current;
    }

    public async Task<WeChatSharedState> RefreshFromPreferenceAsync(bool automatic = false, bool forceRescan = false)
    {
        if (disposed) return WeChatSharedState.Empty;
        if (automatic && activeScan != null) return await WaitCurrentStateAsync();

        string? folder;
        try { folder = preference.Load(); }
        catch (Exception e) when (WeChatFolder.ReadError(e))
        {
            Publish(new WeChatSharedState(null, null, WeChatSharedState.EmptyThreads, ReadFailed: true, Automatic: automatic));
            return current;
        }
        if (folder == null)
        {
            if (current.FolderPath != null || current.Folder != null || current.ReadFailed)
                Publish(WeChatSharedState.Empty);
            return current;
        }
        var result = await ScanAndPublishAsync(folder, remember: false, automatic: automatic, forceRescan: forceRescan);
        return result.State;
    }

    public async Task<WeChatScanResult> ScanAndPublishAsync(
        string path,
        bool remember = false,
        bool automatic = false,
        bool forceRescan = false,
        CancellationToken externalCt = default)
    {
        if (disposed) return new WeChatScanResult(WeChatScanStatus.Cancelled, WeChatSharedState.Empty, Unchanged: false);

        if (remember)
        {
            // Explicit re-linking replaces the active folder: cancel any previous shared scan and honor caller cancellation.
            CancelActiveScan();
            var rememberCts = externalCt.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
                : new CancellationTokenSource();
            activeScan = rememberCts;
            var rememberTask = RunScanCoreAsync(rememberCts, path, remember: true, automatic: automatic, forceRescan: true);
            currentTask = rememberTask;
            return await rememberTask;
        }

        // For non-relinking refreshes, never let a closing child window cancel a shared scan serving MainWindow.
        while (activeScan != null)
        {
            if (externalCt.CanBeCanceled)
            {
                try { await currentTask.WaitAsync(externalCt); }
                catch (OperationCanceledException) when (externalCt.IsCancellationRequested)
                {
                    return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);
                }
                catch { }
            }
            else
            {
                try { await currentTask; } catch { }
            }

            if (disposed || externalCt.IsCancellationRequested)
                return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);

            if (!forceRescan &&
                string.Equals(current.FolderPath, path, StringComparison.OrdinalIgnoreCase) &&
                current.Folder != null && !current.ReadFailed)
            {
                return new WeChatScanResult(WeChatScanStatus.Ok, current, Unchanged: false);
            }
        }

        var scanCts = new CancellationTokenSource();
        activeScan = scanCts;
        var runTask = RunScanCoreAsync(scanCts, path, remember: false, automatic: automatic, forceRescan: forceRescan);
        currentTask = runTask;
        if (!externalCt.CanBeCanceled) return await runTask;
        try
        {
            return await runTask.WaitAsync(externalCt);
        }
        catch (OperationCanceledException) when (externalCt.IsCancellationRequested)
        {
            return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);
        }
    }

    private async Task<WeChatScanResult> RunScanCoreAsync(
        CancellationTokenSource scanCts,
        string path,
        bool remember,
        bool automatic,
        bool forceRescan)
    {
        var token = scanCts.Token;
        var samePath = string.Equals(current.FolderPath, path, StringComparison.OrdinalIgnoreCase);
        var previous = !remember && !forceRescan && samePath ? current.Folder : null;
        var previousThreads = samePath ? current.Threads : WeChatSharedState.EmptyThreads;
        try
        {
            var result = await Task.Run(() =>
            {
                var scan = WeChatFolder.Scan(path, previous, token);
                var unchanged = previous != null && ReferenceEquals(scan, previous);
                var grouped = unchanged ? previousThreads : ChatThread.Build(scan.Messages, token);
                return (scan, grouped, unchanged);
            }, token);

            if (disposed || activeScan != scanCts || token.IsCancellationRequested)
                return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);

            if (remember)
            {
                suppressPreferenceChanged = true;
                try
                {
                    preference.Save(path);
                }
                catch (Exception e) when (WeChatFolder.ReadError(e))
                {
                    return new WeChatScanResult(WeChatScanStatus.SaveFailed, current, Unchanged: false);
                }
                finally
                {
                    suppressPreferenceChanged = false;
                }
            }

            var next = new WeChatSharedState(path, result.scan, result.grouped, ReadFailed: false, Automatic: automatic);
            if (!result.unchanged || !samePath || current.ReadFailed || remember)
                Publish(next);
            else
                current = next;

            return new WeChatScanResult(WeChatScanStatus.Ok, current, Unchanged: result.unchanged);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);
        }
        catch (Exception e) when (WeChatFolder.ReadError(e))
        {
            if (disposed || activeScan != scanCts || token.IsCancellationRequested)
                return new WeChatScanResult(WeChatScanStatus.Cancelled, current, Unchanged: false);

            if (remember)
                return new WeChatScanResult(WeChatScanStatus.ReadFailed, current, Unchanged: false);

            var failed = new WeChatSharedState(path, null, WeChatSharedState.EmptyThreads, ReadFailed: true, Automatic: automatic);
            Publish(failed);
            return new WeChatScanResult(WeChatScanStatus.ReadFailed, failed, Unchanged: false);
        }
        finally
        {
            if (activeScan == scanCts) activeScan = null;
            scanCts.Dispose();
        }
    }

    private void OnPreferenceChanged()
    {
        if (dispatcher.CheckAccess()) TriggerPreferenceChanged();
        else dispatcher.BeginInvoke(TriggerPreferenceChanged);
    }

    private void TriggerPreferenceChanged()
    {
        if (disposed || suppressPreferenceChanged) return;
        CancelActiveScan();
        if (current.FolderPath != null || current.Folder != null || current.ReadFailed)
            Publish(WeChatSharedState.Empty);
        currentTask = RefreshFromPreferenceAsync(automatic: false, forceRescan: true);
    }

    private async void Poll_Tick(object? sender, EventArgs e)
    {
        try
        {
            if (disposed || pauseCount > 0 || subscribers <= 0) return;
            if (activeScan == null)
                await RefreshFromPreferenceAsync(automatic: true, forceRescan: false);
            if (!disposed && pauseCount == 0 && subscribers > 0)
                PollTicked?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Debug($"wechat-cache: poll failed ({ex.GetType().Name})");
        }
    }

    private void Publish(WeChatSharedState state)
    {
        current = state;
        Updated?.Invoke(state);
    }

    private void CancelActiveScan()
    {
        var cts = activeScan;
        activeScan = null;
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        poll.Stop();
        poll.Tick -= Poll_Tick;
        preference.Changed -= OnPreferenceChanged;
        CancelActiveScan();
        current = WeChatSharedState.Empty;
        currentTask = Task.CompletedTask;
        subscribers = 0;
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? action = onDispose;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
