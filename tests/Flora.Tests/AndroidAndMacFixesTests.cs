using System.Text.RegularExpressions;

namespace Flora.Tests;

public class AndroidAndMacFixesTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate Flora.sln in the checkout.");
    }

    private static string Read(params string[] relative) =>
        File.ReadAllText(Path.Combine([RepoRoot(), .. relative]));

    // #1 [P0] KeyWatch native thread join + lock + MacKeyWatch disposal guard
    [Fact]
    public void MacKeyWatchInvalidatesTapAndJoinsThreadBeforeRelease()
    {
        var swift = Read("src", "Flora.Platform.Mac", "Native", "FloraMacSpeak.swift");
        Assert.Contains("private let lock = NSLock()", swift);
        Assert.Contains("private let exited = DispatchSemaphore(value: 0)", swift);
        Assert.Contains("CFMachPortInvalidate(", swift);
        Assert.Contains("CFRunLoopRemoveSource(", swift);
        Assert.Contains("exited.wait()", swift);
        Assert.Contains("exited.signal()", swift);
        Assert.Contains("watch.set(keycode: Int64(keycode), mask: mask)", swift);

        var cs = Read("src", "Flora.Platform.Mac", "Speak", "MacSpeak.cs");
        Assert.Contains("private readonly object gate = new();", cs);
        Assert.Contains("private bool disposed;", cs);
        Assert.Contains("if (s.IsAllocated) s.Free();", cs);
        Assert.Matches(@"public static void Refresh\(\)\s*\{\s*lock \(Lock\)", cs);
    }

    // #2 [P0] Android 8+ FGS startForeground() contract across stop/cancel/pause paths
    [Fact]
    public void ForegroundServicesTrackForegroundStateAndSatisfyStartContract()
    {
        var fgs = Read("src", "Flora.Android", "Platform", "MeetingForegroundService.cs");
        Assert.Contains("private bool isForeground;", fgs);
        Assert.Contains("EnsureForegroundIfNeeded(startedViaForegroundService)", fgs);
        Assert.Contains("if (isForeground)", fgs);
        Assert.Contains("isForeground = false;", fgs);

        var pocket = Read("src", "Flora.Android", "Platform", "PocketRecorder.cs");
        Assert.Contains("private bool isForeground;", pocket);
        Assert.Contains("try { if (!isForeground) EnsureForeground(); } catch { }", pocket);
    }

    // #3 [P0] Native AudioRecord & Pcm16WavWriter ownership handoff on stalled thread
    [Fact]
    public void AudioRecordReleaseUsesAtomicHandoffWhenJoinTimesOut()
    {
        var mic = Read("src", "Flora.Android", "Platform", "AndroidMicSource.cs");
        Assert.Contains("sealed class CaptureSession", mic);
        Assert.Contains("OnThreadExited()", mic);
        Assert.Contains("ReleaseIfThreadExited(joinSucceeded)", mic);
        Assert.Contains("Interlocked.CompareExchange(ref released, 1, 0)", mic);
        Assert.Contains("CleanupCallback(am, cb, cbHandler)", mic);

        // Runtime verification of the atomic handoff protocol when capture thread stalls past join timeout.
        int released = 0, threadExited = 0;
        var releaseCount = 0;
        var gate = new ManualResetEventSlim(false);

        void OnThreadExited()
        {
            Volatile.Write(ref threadExited, 1);
            if (Interlocked.CompareExchange(ref released, 1, 0) == 0)
                Interlocked.Increment(ref releaseCount);
        }

        void ReleaseIfThreadExited(bool joinSucceeded)
        {
            if (!joinSucceeded && Volatile.Read(ref threadExited) == 0) return;
            if (Interlocked.CompareExchange(ref released, 1, 0) == 0)
                Interlocked.Increment(ref releaseCount);
        }

        var stalled = new Thread(() =>
        {
            gate.Wait();
            OnThreadExited();
        });
        stalled.Start();

        var joined = stalled.Join(30);
        Assert.False(joined);
        ReleaseIfThreadExited(joined);
        Assert.Equal(0, Volatile.Read(ref releaseCount));

        gate.Set();
        Assert.True(stalled.Join(2000));
        Assert.Equal(1, Volatile.Read(ref releaseCount));
        ReleaseIfThreadExited(true);
        Assert.Equal(1, Volatile.Read(ref releaseCount));

        var pocket = Read("src", "Flora.Android", "Platform", "PocketRecorder.cs");
        Assert.Contains("lock (outputGate)", pocket);
        Assert.Contains("outputClosed = true;", pocket);
    }

    // #4 [P1] Shared microphone reservation between PocketRecorder and MeetingForegroundService
    [Fact]
    public void PocketRecorderAndMeetingServiceShareAtomicMicReservation()
    {
        var fgs = Read("src", "Flora.Android", "Platform", "MeetingForegroundService.cs");
        Assert.Contains("internal static bool TryReservePocketMic()", fgs);
        Assert.Contains("internal static void ReleasePocketMic()", fgs);
        Assert.Contains("if (pocketMicReserved || PocketRecorder.Active)", fgs);
        Assert.Contains("if (sessionToken == myToken && phase == ServicePhase.StartingRecording)", fgs);

        var pocket = Read("src", "Flora.Android", "Platform", "PocketRecorder.cs");
        Assert.Contains("MeetingForegroundService.TryReservePocketMic()", pocket);
        Assert.Contains("MeetingForegroundService.ReleasePocketMic()", pocket);
        Assert.Contains("private static volatile bool active;", pocket);
        Assert.Contains("private bool ownsMicReservation;", pocket);
        Assert.Contains("if (releaseReservation)", pocket);
    }

    // #5 [P1] PocketRecorder transient silence, WakeLock cleanup, event unsubscribe, and Recover collision handling
    [Fact]
    public void PocketRecorderHandlesSilenceWakeLockAndRecoverSafely()
    {
        var pocket = Read("src", "Flora.Android", "Platform", "PocketRecorder.cs");
        Assert.DoesNotContain("if (silent) main.Post(Fail);", pocket);
        Assert.Contains("wake.SetReferenceCounted(false);", pocket);
        Assert.Contains("w.Dispose();", pocket);
        Assert.Contains("currentMic.Failed -= micFailedHandler;", pocket);
        Assert.Contains("currentMic.SilencedChanged -= micSilencedHandler;", pocket);
        Assert.Contains("currentMic.Samples -= micSamplesHandler;", pocket);
        Assert.Contains("UnauthorizedAccessException", pocket);
        Assert.Contains("-recovered-", pocket);
    }

    // #6 [P1] AndroidUpdateDialog cancels without disposing while download task owns disposal
    [Fact]
    public async Task CancelWithoutEarlyDisposeRaisesOperationCanceledWithoutObjectDisposed()
    {
        var dialog = Read("src", "Flora.Android", "UI", "AndroidUpdateDialog.cs");
        var dismissStart = dialog.IndexOf("dialog.DismissEvent +=", StringComparison.Ordinal);
        Assert.True(dismissStart >= 0);
        var dismissEnd = dialog.IndexOf("};", dismissStart, StringComparison.Ordinal);
        var dismissBody = dialog[dismissStart..dismissEnd];
        Assert.Contains("Cancel()", dismissBody);
        Assert.DoesNotContain("Dispose()", dismissBody);
        Assert.DoesNotContain("downloadCts = null", dismissBody);

        // Behavioral check mirroring DismissEvent calling Cancel() while worker uses CreateLinkedTokenSource.
        using var downloadCts = new CancellationTokenSource();
        var ct = downloadCts.Token;
        var started = new TaskCompletionSource();
        var worker = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), linked.Token);
        });
        await started.Task;
        downloadCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
    }

    // #7 [P1] PocketJobs locking & PocketJobService synchronization
    [Fact]
    public void PocketJobsAndJobServiceAreProperlySynchronized()
    {
        var jobs = Read("src", "Flora.Android", "Platform", "PocketJobs.cs");
        var observeStart = jobs.IndexOf("private static void Observe(", StringComparison.Ordinal);
        var observeBody = jobs.Substring(observeStart, 350);
        Assert.Contains("lock (Gate)", observeBody);
        Assert.Contains("private readonly object jobGate = new();", jobs);
        Assert.Contains("JobFinished(parameters, false);", jobs);
    }

    // #8 [P1] MacAppModel concurrency gates & source disposal on start failure
    [Fact]
    public void MacAppModelUsesEngineAndListenGatesAndDisposesSourceOnFailure()
    {
        var baseModel = Read("src", "Flora.Core", "AppModelBase.cs");
        var baseSettings = Read("src", "Flora.Core", "AppModelBase.Settings.cs");
        var mac = Read("src", "Flora.Mac", "MacAppModel.cs");
        Assert.Contains("protected readonly SemaphoreSlim engineGate = new(1, 1);", baseModel);
        Assert.Contains("private int modelLoadEpoch;", baseSettings);
        Assert.Contains("private readonly SemaphoreSlim listenGate = new(1, 1);", mac);
        Assert.True(Regex.Matches(mac, @"await listenGate\.WaitAsync\(\);").Count >= 3);
        Assert.Contains("await engineGate.WaitAsync();", mac);
        Assert.Contains("source.Dispose();", mac);
    }

    // #9 [P1] MacCapture frees GCHandle on any exception & invokes Failed outside lock
    [Fact]
    public void MacCaptureFreesHandleOnAnyExceptionAndInvokesFailedOutsideLock()
    {
        var capture = Read("src", "Flora.Platform.Mac", "Audio", "MacCapture.cs");
        Assert.Contains("string? failedMessage = null;", capture);
        Assert.Contains("if (failedMessage != null) Failed?.Invoke(failedMessage);", capture);
        Assert.Contains("if (self.IsAllocated) self.Free();", capture);
        Assert.Matches(@"catch \(Exception e\)\s*\{\s*status = -1;", capture);
        Assert.Contains("finally { if (s.IsAllocated) s.Free(); }", capture);
    }

    // #10 [P1] Bounds and overflow checks in MacSpeak, FloraMacMedia, FloraMacSpeak
    [Fact]
    public void MacMediaAndSpeechPathsValidateBoundsAndOverflow()
    {
        var speak = Read("src", "Flora.Platform.Mac", "Speak", "MacSpeak.cs");
        Assert.Contains("if (frames <= 0 || frames > int.MaxValue / 2) return null;", speak);
        Assert.Contains("if (size < 0) throw new InvalidDataException", speak);
        Assert.Contains("if (size < 16 || chunkEnd > s.Length)", speak);
        Assert.Contains("long chunkEnd = (long)body + size;", speak);

        var mediaSwift = Read("src", "Flora.Platform.Mac", "Native", "FloraMacMedia.swift");
        Assert.Contains("var bytes: UInt64 = 0", mediaSwift);
        Assert.Contains("UInt64(UInt32.max) - 36", mediaSwift);
        Assert.DoesNotContain("&+=", mediaSwift);

        var speakSwift = Read("src", "Flora.Platform.Mac", "Native", "FloraMacSpeak.swift");
        Assert.Contains("synth.stopSpeaking(at: .immediate)", speakSwift);
        Assert.Contains("collected.count <= Int(Int32.max)", speakSwift);
        Assert.Contains("multipliedReportingOverflow", speakSwift);
    }

    // #11-#15 [P2] Android UI/Activity/Overlay/MediaDecoder/KeyStore fixes
    [Fact]
    public void AndroidUiOverlayDecoderAndKeyStoreFixesAreInPlace()
    {
        var cam = Read("src", "Flora.Android", "UI", "MeetingCameraActivity.cs");
        Assert.Contains("protected override void OnDestroy()", cam);
        Assert.Contains("CancelTick();", cam);
        Assert.Contains("DeletePartialFile();", cam);
        Assert.Contains("sizes == null || sizes.Length == 0", cam);

        var pocket = Read("src", "Flora.Android", "UI", "PocketActivity.cs");
        Assert.Contains("await Task.Run(PocketRecorder.Recover, lifetimeToken);", pocket);
        Assert.Contains("await Task.Delay(500, lifetimeToken);", pocket);
        Assert.Contains("lifetime.Dispose();", pocket);

        var main = Read("src", "Flora.Android", "MainActivity.cs");
        Assert.Contains("private bool startupUpdateCheckInFlight;", main);
        var checkIdx = main.IndexOf("var hasNew = await Model.Updates.CheckAsync(silent: true);", StringComparison.Ordinal);
        var setCheckedIdx = main.IndexOf("startupUpdateChecked = true;", StringComparison.Ordinal);
        Assert.True(checkIdx > 0 && setCheckedIdx > checkIdx);

        var live = Read("src", "Flora.Android", "UI", "LiveFragment.cs");
        Assert.Contains("private Java.Lang.Runnable? watchdogRunnable;", live);
        Assert.Contains("CancelStartWatchdog();", live);

        var overlay = Read("src", "Flora.Android", "Platform", "FloatingSubtitleOverlay.cs");
        Assert.Contains("private void SyncVisibility() => model.Ui(SyncVisibilityCore);", overlay);
        Assert.Contains("miniBtns.Clear();", overlay);
        Assert.Contains("layoutParams = null;", overlay);
        Assert.Contains("ScaledTouchSlop", overlay);
        Assert.Contains("Math.Clamp(nextX, -maxX, maxX)", overlay);
        Assert.Contains("Math.Clamp(nextY, 0, maxY)", overlay);

        var decoder = Read("src", "Flora.Android", "Platform", "AndroidMediaDecoder.cs");
        Assert.Contains("disposeTransfersToWorker", decoder);
        Assert.Contains("DisposeCtsOnce()", decoder);

        var ks = Read("src", "Flora.Android", "Platform", "AndroidKeyStore.cs");
        Assert.Contains("using var cipher =", ks);
        Assert.Contains("using var keyStore =", ks);
        Assert.Contains("using var generator =", ks);
    }

    // #17 [P2] MacVideoDownload & MacMediaDecoder timeout & filtering
    [Fact]
    public void MacDownloadAndDecoderBoundWaitsAndFilterTempFiles()
    {
        var dl = Read("src", "Flora.Platform.Mac", "Speech", "MacVideoDownload.cs");
        Assert.Contains("dl-{Guid.NewGuid():N}", dl);
        Assert.Contains(".ytdl", dl);
        Assert.Contains(".info.json", dl);
        Assert.Contains("TimeSpan.FromSeconds(5)", dl);
        Assert.DoesNotContain("WaitForExitAsync(CancellationToken.None)", dl);

        var dec = Read("src", "Flora.Platform.Mac", "Audio", "MacMediaDecoder.cs");
        Assert.Contains("ProcessTimeout", dec);
        Assert.Contains("Kill(entireProcessTree: true)", dec);
    }

    // #18 [P2] Scripts hygiene and preserved APK output names / network_security_config.xml
    [Fact]
    public void PackagingAndMacScriptsFollowSecurityAndHygieneRules()
    {
        var pkg = Read("scripts", "package-android.ps1");
        Assert.DoesNotContain("-p:AndroidSigningStorePass=", pkg);
        Assert.DoesNotContain("-p:AndroidSigningKeyPass=", pkg);
        Assert.Contains("$env:AndroidSigningStorePass = $KeystorePass", pkg);
        Assert.Contains("$env:AndroidSigningKeyPass = $resolvedKeyPass", pkg);
        // Output APK filenames must remain unchanged.
        Assert.Contains("Flora-Android-arm64.apk", pkg);
        Assert.Contains("Flora-Android-x64.apk", pkg);

        var cli = Read("scripts", "mac-cli.sh");
        Assert.DoesNotContain("wait \"$opener\" || true", cli);
        Assert.DoesNotContain("codesign --force --deep --sign \"${identity:--}\" \"$app\" 2>/dev/null", cli);
        Assert.Contains("exit \"$status\"", cli);
        Assert.Contains("trap cleanup EXIT", cli);

        var bundle = Read("scripts", "mac-bundle.sh");
        Assert.Contains("trap cleanup EXIT", bundle);
        Assert.Contains("xml_escape()", bundle);
        Assert.Contains("$version_xml", bundle);
        Assert.Contains("$dotnet_root_xml", bundle);

        // network_security_config.xml must keep LAN cleartext HTTP enabled.
        var nsc = Read("src", "Flora.Android", "Resources", "xml", "network_security_config.xml");
        Assert.Contains("cleartextTrafficPermitted=\"true\"", nsc);
    }
}
