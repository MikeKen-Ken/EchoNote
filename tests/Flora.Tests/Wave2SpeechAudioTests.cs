using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Flora.Audio;
using Flora.Speech;
#if WINDOWS
using NAudio.CoreAudioApi;
using NAudio.Wave;
#endif
using Xunit;

namespace Flora.Tests;

public sealed class Wave2SpeechAudioTests : IDisposable
{
    private readonly string tempDir = Directory.CreateTempSubdirectory("flora-w2-speech-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate Flora.sln");
    }

    private sealed class FakeEchoAudioSource : IAudioSource, IAudioEchoContext
    {
        public bool IsHeadphoneOutput { get; set; }
        public double RenderLatencySeconds { get; set; }
#pragma warning disable CS0067
        public event Action<float[]>? Samples;
        public event Action<string>? Failed;
#pragma warning restore CS0067
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class CountingRecognizer(Func<float[], Recognized> decode) : ISpeechRecognizer
    {
        public int Calls { get; private set; }
        public AsrModel Model => AsrModel.SenseVoice;
        public bool IsRemote => false;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

        public Recognized Recognize(float[] samples)
        {
            Calls++;
            return decode(samples);
        }

        public void Dispose() { }
    }

    private sealed class FakeBatchRecognizer(int preferredBatchSize, Func<float[], Recognized> decode) : IBatchSpeechRecognizer
    {
        public int PreferredBatchSize { get; } = preferredBatchSize;
        public List<int[]> BatchLengths { get; } = [];
        public int SingleCalls { get; private set; }
        public AsrModel Model => AsrModel.Qwen3Import;
        public bool IsRemote => false;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }

        public Recognized Recognize(float[] samples)
        {
            SingleCalls++;
            return decode(samples);
        }

        public IReadOnlyList<Recognized> RecognizeBatch(IReadOnlyList<float[]> chunks, string language = "auto", CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            BatchLengths.Add(chunks.Select(c => c.Length).ToArray());
            var results = new Recognized[chunks.Count];
            for (var i = 0; i < chunks.Count; i++)
                results[i] = decode(chunks[i]);
            return results;
        }

        public void Dispose() { }
    }

    // =========================================================================
    // 1. EchoCheck dynamic lag & ListenEngine headphone bypass
    // =========================================================================

    [Fact]
    public void EchoCheck_CalibrateMaxLag_ClampsAndPreservesConstantMaxLag()
    {
        Assert.Equal(0.4, EchoCheck.MaxLag, 6);
        Assert.Equal(0.4, EchoCheck.CalibrateMaxLag(0.0), 6);
        Assert.Equal(0.4, EchoCheck.CalibrateMaxLag(-0.2), 6);
        Assert.Equal(0.4, EchoCheck.CalibrateMaxLag(double.NaN), 6);
        Assert.Equal(0.4, EchoCheck.CalibrateMaxLag(double.PositiveInfinity), 6);
        Assert.Equal(0.65, EchoCheck.CalibrateMaxLag(0.25), 6);
        Assert.Equal(1.2, EchoCheck.CalibrateMaxLag(0.8), 6);
        Assert.Equal(1.2, EchoCheck.CalibrateMaxLag(2.5), 6);
    }

    [Fact]
    public void SteadySource_AndBothEnds_ForwardAudioEchoContext()
    {
        var inner = new FakeEchoAudioSource
        {
            IsHeadphoneOutput = false,
            RenderLatencySeconds = 0.32,
        };
        using var steady = new SteadySource(inner, () => 0.0);
        using var both = new BothEnds(steady, null);

        Assert.False(both.IsHeadphoneOutput);
        Assert.Equal(0.32, both.RenderLatencySeconds, 6);

        inner.IsHeadphoneOutput = true;
        inner.RenderLatencySeconds = 0.0;
        Assert.True(both.IsHeadphoneOutput);
        Assert.Equal(0.0, both.RenderLatencySeconds, 6);
    }

    [Fact]
    public void ListenEngine_HeadphoneEchoContext_BypassesTextEchoAndAvoidsRecognizerLockContention()
    {
        const int rate = Recognizer.SampleRate;
        var pcSource = new FakeEchoAudioSource { IsHeadphoneOutput = false, RenderLatencySeconds = 0.0 };
        var models = new ModelStore(Path.Combine(tempDir, "models-echo"));
        var pcHistory = Enumerable.Repeat(0.2f, 4 * rate).ToArray();

        // Speaker mode: mic hears same words as PC -> suppressed as echo, calling recognizer when cache misses.
        var speakerRec = new CountingRecognizer(_ => new Recognized("Can you confirm the release date?", "en"));
        using var speakerEngine = new ListenEngine(speakerRec, models);
        Assert.True(speakerEngine.IsEchoForTest(
            pcSource, pcHistory, pcFedSamples: 4 * rate,
            micStart: rate, micLength: rate, heard: "Can you confirm the release date?"));
        Assert.Equal(1, speakerRec.Calls);

        // Headphone/headset mode via IAudioEchoContext: zero false drops on backchannels/paraphrases and zero recognizer calls.
        pcSource.IsHeadphoneOutput = true;
        var headphoneRec = new CountingRecognizer(_ => new Recognized("Can you confirm the release date?", "en"));
        using var headphoneEngine = new ListenEngine(headphoneRec, models);
        Assert.False(headphoneEngine.IsEchoForTest(
            pcSource, pcHistory, pcFedSamples: 4 * rate,
            micStart: rate, micLength: rate, heard: "Can you confirm the release date?",
            cachedPcUtterance: (rate, 2 * rate, "Can you confirm the release date?")));
        Assert.Equal(0, headphoneRec.Calls);

        // Explicit BypassTextEcho delegate override also bypasses echo suppression.
        pcSource.IsHeadphoneOutput = false;
        using var overrideEngine = new ListenEngine(headphoneRec, models) { BypassTextEcho = () => true };
        Assert.False(overrideEngine.IsEchoForTest(
            pcSource, pcHistory, pcFedSamples: 4 * rate,
            micStart: rate, micLength: rate, heard: "好的没问题"));
        Assert.Equal(0, headphoneRec.Calls);
    }

    [Fact]
    public void ListenEngine_SpeakerMode_UsesDynamicMaxLagFromRenderLatency()
    {
        const int rate = Recognizer.SampleRate;
        // PC spoke between 0.0 s and 0.6 s; audio is silent after 0.6 s.
        var pcHistory = new float[4 * rate];
        Array.Fill(pcHistory, 0.25f, 0, (int)(0.6 * rate));

        var pcSource = new FakeEchoAudioSource { IsHeadphoneOutput = false, RenderLatencySeconds = 0.0 };
        var models = new ModelStore(Path.Combine(tempDir, "models-lag"));
        var rec = new CountingRecognizer(_ => new Recognized("Let us deploy the payment gateway tomorrow.", "en"));

        using var engine = new ListenEngine(rec, models);

        // With 0.0s render latency (MaxLag = 0.4s), mic at 1.3s only inspects PC [0.9s .. 2.55s], missing [0.0..0.6s].
        Assert.False(engine.IsEchoForTest(
            pcSource, pcHistory, pcFedSamples: 4 * rate,
            micStart: (long)(1.3 * rate), micLength: rate,
            heard: "Let us deploy the payment gateway tomorrow."));
        Assert.Equal(0.4, engine.CurrentMaxLag(), 6);

        // With 0.8s Bluetooth/HDMI render latency (CalibrateMaxLag = 1.2s), mic at 1.3s inspects PC [0.1s .. 2.55s] and catches the echo!
        pcSource.RenderLatencySeconds = 0.8;
        Assert.Equal(1.2, engine.CurrentMaxLag(), 6);
        Assert.True(engine.IsEchoForTest(
            pcSource, pcHistory, pcFedSamples: 4 * rate,
            micStart: (long)(1.3 * rate), micLength: rate,
            heard: "Let us deploy the payment gateway tomorrow.",
            cachedPcUtterance: (0, (long)(0.6 * rate), "Let us deploy the payment gateway tomorrow.")));
    }

    // =========================================================================
    // 2. MediaImport + IBatchSpeechRecognizer micro-batching & fallback
    // =========================================================================

    [Fact]
    public void MediaImport_BuildLengthSortedMicroBatches_SortsByLengthAndBounds8To16()
    {
        var lengths = Enumerable.Range(1, 25).Select(i => (i % 2 == 0 ? i : 30 - i) * 100).ToArray();
        var segments = lengths.Select((len, idx) => new MediaImport.VadSegment(idx, idx + 0.5, false, new float[len])).ToList();

        var batchesDefault = MediaImport.BuildLengthSortedMicroBatches(segments, preferredBatchSize: 12);
        Assert.Equal(3, batchesDefault.Count);
        Assert.Equal([12, 12, 1], batchesDefault.Select(b => b.Count).ToArray());

        // Flattened order is strictly non-decreasing in sample length.
        var flattenedLengths = batchesDefault.SelectMany(b => b).Select(i => segments[i].Samples.Length).ToArray();
        Assert.Equal(lengths.OrderBy(x => x).ToArray(), flattenedLengths);

        // Clamps below 8 up to 8 and above 16 down to 16.
        var batchesMin = MediaImport.BuildLengthSortedMicroBatches(segments, preferredBatchSize: 2);
        Assert.Equal([8, 8, 8, 1], batchesMin.Select(b => b.Count).ToArray());

        var batchesMax = MediaImport.BuildLengthSortedMicroBatches(segments, preferredBatchSize: 64);
        Assert.Equal([16, 9], batchesMax.Select(b => b.Count).ToArray());
    }

    [Fact]
    public async Task MediaImport_RecognizeSegments_BatchesByLengthAndRestoresChronologicalOrder()
    {
        // Alternating long/short segments so length-sorting reorders them across batches,
        // while final Session.Lines MUST remain strictly chronological.
        var segments = new List<MediaImport.VadSegment>();
        for (var i = 0; i < 20; i++)
        {
            var len = (i % 2 == 0 ? 20 - i : i + 1) * 400;
            var samples = new float[len];
            samples[0] = i; // tag original index in sample[0]
            segments.Add(new MediaImport.VadSegment(i * 2.0, i * 2.0 + 1.2, false, samples));
        }

        var batchRec = new FakeBatchRecognizer(preferredBatchSize: 12, samples =>
        {
            var idx = (int)Math.Round(samples[0]);
            return new Recognized($"Line {idx}", "en", Fixes: [new TermFix("foo", "Foo", 0)]);
        });

        var session = await MediaImport.RecognizeSegmentsAsync(
            "Batch Import", estimatedDuration: 40.0, fedSeconds: 42.0,
            segments, batchRec, tagger: null, prints: null, progress: null, CancellationToken.None);

        Assert.Equal(0, batchRec.SingleCalls);
        Assert.Equal(2, batchRec.BatchLengths.Count);
        Assert.Equal(12, batchRec.BatchLengths[0].Length);
        Assert.Equal(8, batchRec.BatchLengths[1].Length);
        // Each micro-batch is sorted ascending by chunk length.
        Assert.Equal(batchRec.BatchLengths[0].OrderBy(x => x).ToArray(), batchRec.BatchLengths[0]);
        Assert.Equal(batchRec.BatchLengths[1].OrderBy(x => x).ToArray(), batchRec.BatchLengths[1]);

        Assert.Equal(20, session.Lines.Count);
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal($"Line {i}", session.Lines[i].Src);
            Assert.Equal(i * 2.0, session.Lines[i].T, 4);
        }
    }

    [Fact]
    public async Task MediaImport_RecognizeSegments_NonBatchRecognizerFallsBackToRecognizePerChunk()
    {
        var segments = Enumerable.Range(0, 5)
            .Select(i => new MediaImport.VadSegment(i * 1.5, i * 1.5 + 0.8, false, [i + 0.1f, 0.2f]))
            .ToList();

        var rec = new CountingRecognizer(samples =>
        {
            var idx = (int)Math.Floor(samples[0]);
            return new Recognized($"Segment {idx}", "en");
        });

        var session = await MediaImport.RecognizeSegmentsAsync(
            "Fallback Import", estimatedDuration: 8.0, fedSeconds: 10.0,
            segments, rec, tagger: null, prints: null, progress: null, CancellationToken.None);

        Assert.Equal(5, rec.Calls);
        Assert.Equal(["Segment 0", "Segment 1", "Segment 2", "Segment 3", "Segment 4"],
            session.Lines.Select(l => l.Src).ToArray());
    }

    // =========================================================================
    // 3. Glossary ContextPrompt & Python syntax check
    // =========================================================================

    [Fact]
    public void Glossary_ContextPrompt_BuildsBoundedSanitizedString()
    {
        var glossary = new Glossary(Path.Combine(tempDir, "glossary.json"));
        glossary.Save(new GlossaryTerm { Text = "Kubernetes", Group = "infra" });
        glossary.Save(new GlossaryTerm { Text = "AI参谋", Group = "product" });
        glossary.Save(new GlossaryTerm { Text = "DisabledTerm", Enabled = false });
        glossary.SetTemplates("infra", ["dev"]);

        glossary.CurrentTemplate = () => "dev";
        var promptDev = glossary.ContextPrompt();
        Assert.Contains("Kubernetes", promptDev);
        Assert.Contains("AI参谋", promptDev);
        Assert.DoesNotContain("DisabledTerm", promptDev);
        Assert.DoesNotContain("\n", promptDev);

        // Out-of-scope group excluded when another template is active.
        glossary.CurrentTemplate = () => "sales";
        var promptSales = glossary.ContextPrompt();
        Assert.DoesNotContain("Kubernetes", promptSales);
        Assert.Contains("AI参谋", promptSales);

        // MaxChars bound is strictly respected.
        var bounded = glossary.ContextPrompt(template: "dev", maxTerms: 40, maxChars: 12);
        Assert.True(bounded.Length <= 12);
    }

    [Fact]
    public void QwenWorkerPy_PassesPythonSyntaxCheck()
    {
        var pyPath = Path.Combine(RepoRoot(), "src", "Flora.Platform.Windows", "Speech", "QwenWorker.py");
        var pycOut = Path.Combine(tempDir, "QwenWorker.pyc");
        var psi = new ProcessStartInfo("python")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-B");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import py_compile, sys; py_compile.compile(sys.argv[1], cfile=sys.argv[2], doraise=True)");
        psi.ArgumentList.Add(pyPath);
        psi.ArgumentList.Add(pycOut);

        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        Assert.True(proc.WaitForExit(15_000), "python syntax check timed out");
        Assert.True(proc.ExitCode == 0, $"py_compile failed: {stderr}");
        Assert.True(File.Exists(pycOut));
    }

#if WINDOWS
    // =========================================================================
    // 4. Windows Endpoint FormFactor, StreamLatency & IMMNotificationClient
    // =========================================================================

    private sealed class FakeWindowsCaptureBackend(
        string? deviceId = null,
        bool isHeadphone = false,
        double renderLatencySec = 0.0) : ICaptureBackend, ICaptureEndpointInfo
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1);
        public string DeviceName => deviceId ?? "fake";
        public string? DeviceId => deviceId;
        public bool IsHeadphoneOutput => isHeadphone;
        public double RenderLatencySeconds => renderLatencySec;
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public int DisposedCount;

        public void StartRecording() { _ = DataAvailable; _ = RecordingStopped; }
        public void StopRecording() { }
        public void Dispose() => Interlocked.Increment(ref DisposedCount);
    }

    private sealed class FakeWatcher : IDisposable
    {
        public Action<DataFlow, Role, string?>? Callback { get; set; }
        public int DisposedCount;
        public void Dispose() => Interlocked.Increment(ref DisposedCount);
    }

    [Fact]
    public void WindowsEndpointProbe_FormFactorAndLatencyMath()
    {
        Assert.True(WindowsEndpointProbe.IsHeadphoneFormFactor(3));  // Headphones
        Assert.True(WindowsEndpointProbe.IsHeadphoneFormFactor(5));  // Headset
        Assert.False(WindowsEndpointProbe.IsHeadphoneFormFactor(1)); // Speakers
        Assert.False(WindowsEndpointProbe.IsHeadphoneFormFactor(9)); // HDMI / DigitalDisplay

        Assert.Equal(0.0, WindowsEndpointProbe.ConvertLatency100nsToSeconds(0), 6);
        Assert.Equal(0.0, WindowsEndpointProbe.ConvertLatency100nsToSeconds(-500), 6);
        Assert.Equal(0.25, WindowsEndpointProbe.ConvertLatency100nsToSeconds(2_500_000), 6);
        Assert.Equal(0.45, WindowsEndpointProbe.ConvertLatency100nsToSeconds(4_500_000), 6);
    }

    [Fact]
    public async Task LoopbackSource_HotSwitchViaNotificationClient_UpdatesEchoContextAndCleansUpWatcher()
    {
        var backends = new List<FakeWindowsCaptureBackend>();
        var step = 0;
        FakeWatcher? watcher = null;

        using var loopback = new LoopbackSource(
            () =>
            {
                var cur = Interlocked.Increment(ref step);
                var b = cur == 1
                    ? new FakeWindowsCaptureBackend("dev-speaker", isHeadphone: false, renderLatencySec: 0.25)
                    : new FakeWindowsCaptureBackend("dev-headset", isHeadphone: true, renderLatencySec: 0.0);
                backends.Add(b);
                return b;
            },
            TimeSpan.FromMilliseconds(35),
            cb =>
            {
                watcher = new FakeWatcher { Callback = cb };
                return watcher;
            });

        loopback.Start();
        Assert.Single(backends);
        Assert.False(loopback.IsHeadphoneOutput);
        Assert.Equal(0.25, loopback.RenderLatencySeconds, 6);
        Assert.NotNull(watcher);

        // Same device notification is ignored (no needless reopen).
        watcher!.Callback!(DataFlow.Render, Role.Multimedia, "dev-speaker");
        await Task.Delay(90);
        Assert.Single(backends);

        // Default render device switches to headset -> proactively reopens and flips IsHeadphoneOutput = true.
        watcher.Callback!(DataFlow.Render, Role.Multimedia, "dev-headset");
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (backends.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        Assert.Equal(2, backends.Count);
        Assert.Equal(1, backends[0].DisposedCount);
        Assert.True(loopback.IsHeadphoneOutput);
        Assert.Equal(0.0, loopback.RenderLatencySeconds, 6);

        // Stop() cancels any pending reopen and cleans up the notification watcher.
        watcher.Callback!(DataFlow.Render, Role.Console, "dev-speaker-2");
        loopback.Stop();
        await Task.Delay(90);
        Assert.Equal(2, backends.Count);
        Assert.Equal(1, watcher.DisposedCount);
    }

    [Fact]
    public async Task MicSource_DefaultDeviceChange_ReopensDynamicAndSkipsPinnedDevice()
    {
        var dynamicBackends = new List<FakeWindowsCaptureBackend>();
        FakeWatcher? dynamicWatcher = null;
        var idx = 0;

        using (var mic = new MicSource(
            () =>
            {
                var n = Interlocked.Increment(ref idx);
                var b = new FakeWindowsCaptureBackend($"mic-{n}");
                dynamicBackends.Add(b);
                return b;
            },
            TimeSpan.FromMilliseconds(35),
            cb =>
            {
                dynamicWatcher = new FakeWatcher { Callback = cb };
                return dynamicWatcher;
            }))
        {
            mic.Start();
            Assert.Single(dynamicBackends);
            dynamicWatcher!.Callback!(DataFlow.Capture, Role.Communications, "mic-2");
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (dynamicBackends.Count < 2 && DateTime.UtcNow < deadline)
                await Task.Delay(15);
            Assert.Equal(2, dynamicBackends.Count);
            Assert.Equal(1, dynamicBackends[0].DisposedCount);
        }
        Assert.Equal(1, dynamicWatcher!.DisposedCount);

        // Pinned mic: pick() still returns "mic-pinned", so default device change to "mic-other" must NOT reopen.
        var pinnedBackends = new List<FakeWindowsCaptureBackend>();
        FakeWatcher? pinnedWatcher = null;
        using (var pinnedMic = new MicSource(
            () =>
            {
                var b = new FakeWindowsCaptureBackend("mic-pinned");
                pinnedBackends.Add(b);
                return b;
            },
            TimeSpan.FromMilliseconds(35),
            cb =>
            {
                pinnedWatcher = new FakeWatcher { Callback = cb };
                return pinnedWatcher;
            },
            pick: () => "mic-pinned"))
        {
            pinnedMic.Start();
            Assert.Single(pinnedBackends);
            pinnedWatcher!.Callback!(DataFlow.Capture, Role.Communications, "mic-other");
            await Task.Delay(90);
            Assert.Single(pinnedBackends);
        }
        Assert.Equal(1, pinnedWatcher!.DisposedCount);
    }

    // =========================================================================
    // 5. QwenWorker mocked stream (Glossary context + Fix + batching) & wiring
    // =========================================================================

    [Fact]
    public void QwenWorker_MockedStream_SendsContextAndBatchJsonAndAppliesFix()
    {
        var glossary = new Glossary(Path.Combine(tempDir, "qwen-glossary.json"));
        glossary.Save(new GlossaryTerm { Text = "Kubernetes", Misheard = ["酷波内提斯"] });
        glossary.Save(new GlossaryTerm { Text = "AI参谋", Misheard = ["爱艾参谋"] });

        var inputCapture = new StringWriter();
        var responses = new StringBuilder();
        responses.AppendLine("""{"id":1,"text":"我们先部署酷波内提斯。","language":"Chinese"}""");
        responses.AppendLine("""{"id":2,"items":[{"text":"启动爱艾参谋功能","language":"Chinese"},{"text":"Check Kubernetes cluster","language":"English"}]}""");

        using var worker = new QwenWorker(inputCapture, new StringReader(responses.ToString()), CancellationToken.None)
        {
            Context = glossary.ContextPrompt(),
            Fix = text => glossary.FixWithDetails(text),
            BatchSize = 12,
        };

        // Single-segment Recognize sends context and applies Fix.
        var single = worker.Recognize([0.1f, 0.2f]);
        Assert.Equal("我们先部署Kubernetes。", single.Text);
        Assert.Equal("zh-CN", single.Lang);
        Assert.NotNull(single.Fixes);
        Assert.Contains(single.Fixes!, f => f.To == "Kubernetes");

        // Batch RecognizeBatch sends audios + context + batch_size and applies Fix to every item.
        var batch = worker.RecognizeBatch([[0.1f], [0.2f]], "auto", CancellationToken.None);
        Assert.Equal(2, batch.Count);
        Assert.Equal("启动AI参谋功能", batch[0].Text);
        Assert.NotNull(batch[0].Fixes);
        Assert.Contains(batch[0].Fixes!, f => f.To == "AI参谋");
        Assert.Equal("Check Kubernetes cluster", batch[1].Text);
        Assert.Equal("en", batch[1].Lang);

        var lines = inputCapture.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        using (var doc1 = JsonDocument.Parse(lines[0]))
        {
            Assert.Equal(1, doc1.RootElement.GetProperty("id").GetInt32());
            Assert.True(doc1.RootElement.TryGetProperty("audio", out _));
            Assert.Contains("Kubernetes", doc1.RootElement.GetProperty("context").GetString());
            Assert.DoesNotContain(tempDir, lines[0]);
        }

        using (var doc2 = JsonDocument.Parse(lines[1]))
        {
            Assert.Equal(2, doc2.RootElement.GetProperty("id").GetInt32());
            Assert.Equal(2, doc2.RootElement.GetProperty("audios").GetArrayLength());
            Assert.Equal(12, doc2.RootElement.GetProperty("batch_size").GetInt32());
            Assert.Contains("AI参谋", doc2.RootElement.GetProperty("context").GetString());
            Assert.DoesNotContain(tempDir, lines[1]);
        }
    }

    [Fact]
    public void QwenWorker_DecodeBatch_ValidatesStructureAndErrorsSafely()
    {
        var items = QwenWorker.DecodeBatch(
            """{"id":4,"items":[{"text":"  你好 ","language":"Chinese"},{"text":"Hello","language":"English"}]}""",
            expectedId: 4, expectedCount: 2);
        Assert.Equal(2, items.Count);
        Assert.Equal("你好", items[0].Text);
        Assert.Equal("zh-CN", items[0].Lang);
        Assert.Equal("Hello", items[1].Text);
        Assert.Equal("en", items[1].Lang);

        Assert.Throws<GpuBusyException>(() => QwenWorker.DecodeBatch("""{"error":"memory"}""", 1, 1));
        var err = Assert.Throws<InvalidOperationException>(() =>
            QwenWorker.DecodeBatch("""{"id":4,"items":[{"text":"only-one"}]}""", 4, 2));
        Assert.Equal(Flora.Localization.L.T("本地 Qwen 转写失败，未切换到其他模型。"), err.Message);
    }

    [Fact]
    public async Task QwenWorkerPool_Lease_ImplementsBatchRecognizerAndClearsContextAndFixOnRelease()
    {
        var install = new QwenInstallation(Path.Combine(tempDir, "py.exe"), Path.Combine(tempDir, "weights"));
        var inputCapture = new StringWriter();
        var worker = new QwenWorker(
            inputCapture,
            new StringReader("""{"id":1,"items":[{"text":"酷波内提斯","language":"Chinese"}]}"""),
            CancellationToken.None);

        var pool = new QwenWorkerPool(TimeSpan.FromMinutes(1), (_, _) => Task.FromResult<IQwenWorker>(worker));
        var glossary = new Glossary(Path.Combine(tempDir, "pool-glossary.json"));
        glossary.Save(new GlossaryTerm { Text = "Kubernetes", Misheard = ["酷波内提斯"] });

        using (var lease = await pool.AcquireAsync(install, CancellationToken.None))
        {
            Assert.IsAssignableFrom<IBatchSpeechRecognizer>(lease);
            lease.Fix = text => glossary.FixWithDetails(text);
            lease.Context = glossary.ContextPrompt();
            var res = lease.RecognizeBatch([[0.1f, 0.2f]], "auto", CancellationToken.None);
            Assert.Single(res);
            Assert.Equal("Kubernetes", res[0].Text);
            lease.MarkReusable();
        }

        // Returned to idle pool with Fix and Context cleared so next session cannot inherit stale glossary state.
        Assert.True(pool.HasIdleWorker);
        Assert.Null(worker.Fix);
        Assert.Null(worker.Context);
        pool.Shutdown();
    }

    [Fact]
    public void MediaImportPanel_AndInboxController_WireGlossaryFixAndContextToQwenImport()
    {
        var root = RepoRoot();
        var importCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "Workspaces", "Sources", "MediaImportPanel.xaml.cs"));
        var inboxCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "InboxController.cs"));

        Assert.Contains("Glossary.FixWithDetails(text)", importCs);
        Assert.Contains("Glossary.ContextPrompt()", importCs);
        Assert.Contains("QwenImport.Recognize(", importCs);

        Assert.Contains("Glossary.FixWithDetails(text)", inboxCs);
        Assert.Contains("Glossary.ContextPrompt()", inboxCs);
        Assert.Contains("QwenImport.Recognize(", inboxCs);
    }
#endif
}
