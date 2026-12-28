using System.Text;
using Flora.Audio;
using Flora.Speech;
#if WINDOWS
using NAudio;
using NAudio.Wave;
#endif

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave41ModuleAAudioTests : IDisposable
{
    private readonly string origRoaming = Paths.Roaming;
    private readonly string origLocal = Paths.Local;
    private readonly string tempRoot;

    public Wave41ModuleAAudioTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"flora-w41-a-{Guid.NewGuid():N}");
        var roaming = Path.Combine(tempRoot, "roaming");
        var local = Path.Combine(tempRoot, "local");
        Directory.CreateDirectory(roaming);
        Directory.CreateDirectory(local);
        Paths.Roaming = roaming;
        Paths.Local = local;
    }

    public void Dispose()
    {
        Paths.Roaming = origRoaming;
        Paths.Local = origLocal;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
        catch { }
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteToneWav(string path, double seconds = 0.5, float amplitude = 0.35f, int sampleRate = 16000)
    {
        var frames = (int)Math.Round(seconds * sampleRate);
        var samples = new float[frames];
        for (var i = 0; i < frames; i++)
            samples[i] = amplitude * MathF.Sin(2f * MathF.PI * 220f * i / sampleRate);
        using var writer = new Pcm16WavWriter(path, sampleRate);
        writer.Write(samples);
    }

    private sealed class DummyAudioSource : IAudioSource
    {
        public int SampleRate => 16000;
        public int Channels => 1;
        public event Action<float[]>? Samples { add { } remove { } }
        public event Action<string>? Failed { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubRecognizer : ISpeechRecognizer
    {
        public AsrModel Model => AsrModel.SenseVoice;
        public bool IsRemote => false;
        public Func<string, (string Text, IReadOnlyList<TermFix> Fixes)>? Fix { get; set; }
        public Recognized Recognize(float[] samples) => new("stub", "zh-CN");
        public void Dispose() { }
    }

    private sealed class TestAlertAppModel(AppModelOptions options) : AppModelBase(options)
    {
        public override void Ui(Action action) => action();
    }

    [Fact]
    public void AudioArchive_MultiSegmentDiscovery_FallbackPreservation_AndDeleteAll()
    {
        var folder = SubDir("archive-segments");
        var primary = Path.Combine(folder, "audio.m4a");
        var part2 = Path.Combine(folder, "audio.part-002.wav");
        var part10 = Path.Combine(folder, "audio.part-010.m4a");
        var emptyPart = Path.Combine(folder, "audio.part-003.wav");

        File.WriteAllBytes(primary, new byte[256]);
        WriteToneWav(part2, 0.25);
        File.WriteAllBytes(part10, new byte[256]);
        File.WriteAllBytes(emptyPart, new byte[44]); // header-only, ignored

        var files = AudioArchive.FindAudioFiles(folder);
        Assert.Equal([primary, part2, part10], files);
        Assert.Equal(primary, AudioArchive.FindAudioFile(folder));
        Assert.Equal(11, AudioArchive.NextSegmentIndex(folder));

        // SaveSegmentedFallback into existing folder must never overwrite audio.m4a and appends at part-011+.
        var extraSrc1 = Path.Combine(tempRoot, "extra1.wav");
        var extraSrc2 = Path.Combine(tempRoot, "extra2.m4a");
        WriteToneWav(extraSrc1, 0.2);
        File.WriteAllBytes(extraSrc2, Encoding.ASCII.GetBytes(new string('M', 200)));

        var originalPrimaryBytes = File.ReadAllBytes(primary);
        Assert.True(AudioArchive.SaveSegmentedFallback(folder, [extraSrc1, extraSrc2]));
        Assert.Equal(originalPrimaryBytes, File.ReadAllBytes(primary));

        var after = AudioArchive.FindAudioFiles(folder);
        Assert.Equal(5, after.Count);
        Assert.Equal(Path.Combine(folder, "audio.part-011.wav"), after[3]);
        Assert.Equal(Path.Combine(folder, "audio.part-012.m4a"), after[4]);

        // DeleteAudioFiles removes primary + all parts.
        Assert.True(AudioArchive.DeleteAudioFiles(folder));
        Assert.Empty(AudioArchive.FindAudioFiles(folder));
        Assert.Null(AudioArchive.FindAudioFile(folder));
    }

    [Fact]
    public async Task MeetingController_ResumeWithExistingM4a_ConcatenatesOrFallsBackWithoutOverwriting()
    {
        var storeDir = SubDir("resume-m4a-store");
        var store = new SessionStore(storeDir);
        var settings = new AppSettings { SpeakerVoices = false, RedoSpeakers = false, KeepAudio = true, LiveNotes = false };
        var ai = new AiClient { Settings = () => settings };

        // Case 1: ConcatAudio succeeds -> produces merged audio.m4a and removes superseded parts.
        var t0 = DateTime.UtcNow.AddMinutes(-15);
        var s1 = store.Begin();
        store.Mutate(s1.Id, s =>
        {
            s.StartedAt = t0;
            s.Lines.Add(new TranscriptLine { Id = "l1", T = 5, Speaker = "them", Src = "开场" });
        });
        store.End(t0.AddMinutes(3));
        var s1Folder = store.SessionFolder(s1.Id);
        var s1M4a = Path.Combine(s1Folder, "audio.m4a");
        var s1OriginalBytes = Enumerable.Repeat((byte)0x5A, 300).ToArray();
        File.WriteAllBytes(s1M4a, s1OriginalBytes);
        store.SetHasAudio(s1.Id, true);

        var concatInputs = new List<string>();
        var ctrl1 = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            new ListenEngine(new StubRecognizer(), new ModelStore(storeDir)), () => ["zh-CN"])
        {
            ArchiveAudio = (_, _) => throw new InvalidOperationException("ArchiveAudio must not overwrite existing audio.m4a on resume"),
            ConcatAudio = (inputs, outM4a) =>
            {
                concatInputs.AddRange(inputs);
                File.WriteAllBytes(outM4a, Enumerable.Repeat((byte)0x7C, 400).ToArray());
                return true;
            },
        };

        ctrl1.Start(new DummyAudioSource(), resumeSessionId: s1.Id);
        ctrl1.Record(0, Enumerable.Repeat(0.25f, 3200).ToArray());
        ctrl1.Stop();
        await ctrl1.WaitPostProcessAsync();

        Assert.Equal(2, concatInputs.Count);
        Assert.Equal(s1M4a, concatInputs[0]);
        Assert.EndsWith(".tmp.wav", concatInputs[1]);
        var afterFiles1 = AudioArchive.FindAudioFiles(s1Folder);
        Assert.Single(afterFiles1);
        Assert.Equal(s1M4a, afterFiles1[0]);
        Assert.Equal(400, new FileInfo(s1M4a).Length);
        Assert.True(store.Snapshot(s1.Id)!.HasAudio);

        // Case 2: ConcatAudio fails -> preserves original audio.m4a untouched and falls back to audio.part-002.wav!
        var s2 = store.Begin();
        store.Mutate(s2.Id, s =>
        {
            s.StartedAt = t0.AddMinutes(20);
            s.Lines.Add(new TranscriptLine { Id = "l2", T = 5, Speaker = "them", Src = "第二场" });
        });
        store.End(t0.AddMinutes(23));
        var s2Folder = store.SessionFolder(s2.Id);
        var s2M4a = Path.Combine(s2Folder, "audio.m4a");
        var s2OriginalBytes = Encoding.UTF8.GetBytes("ORIGINAL_M4A_BYTES_" + new string('X', 200));
        File.WriteAllBytes(s2M4a, s2OriginalBytes);
        store.SetHasAudio(s2.Id, true);

        var archiveCalledOnFallback = false;
        var ctrl2 = new MeetingController(settings, store, new TranslationService(ai), new NotesEngine(ai, store),
            new ListenEngine(new StubRecognizer(), new ModelStore(storeDir)), () => ["zh-CN"])
        {
            ArchiveAudio = (_, _) => { archiveCalledOnFallback = true; return null; },
            ConcatAudio = (_, _) => false,
        };

        ctrl2.Start(new DummyAudioSource(), resumeSessionId: s2.Id);
        ctrl2.Record(0, Enumerable.Repeat(0.3f, 3200).ToArray());
        ctrl2.Stop();
        await ctrl2.WaitPostProcessAsync();

        Assert.False(archiveCalledOnFallback);
        Assert.Equal(s2OriginalBytes, File.ReadAllBytes(s2M4a));
        var afterFiles2 = AudioArchive.FindAudioFiles(s2Folder);
        Assert.Equal(2, afterFiles2.Count);
        Assert.Equal(s2M4a, afterFiles2[0]);
        Assert.Equal(Path.Combine(s2Folder, "audio.part-002.wav"), afterFiles2[1]);
        Assert.True(store.Snapshot(s2.Id)!.HasAudio);
    }

    [Fact]
    public void SessionMerge_PreservesAudio_WithConcatFallbackAndPartialAudioStartOffset()
    {
        var storeDir = SubDir("merge-audio-store");
        var store = new SessionStore(storeDir);
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        // Case 1: ConcatAudio succeeds -> single audio.m4a
        var a1 = store.Begin();
        store.Mutate(a1.Id, x => { x.StartedAt = t0; x.Lines.Add(new TranscriptLine { Id = "1", T = 5, Src = "A" }); });
        store.End(t0.AddMinutes(2));
        File.WriteAllBytes(Path.Combine(store.SessionFolder(a1.Id), "audio.m4a"), new byte[200]);
        store.SetHasAudio(a1.Id, true);

        var a2 = store.Begin();
        store.Mutate(a2.Id, x => { x.StartedAt = t0.AddMinutes(5); x.Lines.Add(new TranscriptLine { Id = "2", T = 5, Src = "B" }); });
        store.End(t0.AddMinutes(7));
        File.WriteAllBytes(Path.Combine(store.SessionFolder(a2.Id), "audio.m4a"), new byte[220]);
        store.SetHasAudio(a2.Id, true);

        store.ConcatAudio = (inputs, outM4a) =>
        {
            Assert.Equal(2, inputs.Count);
            File.WriteAllBytes(outM4a, new byte[450]);
            return true;
        };

        var merged1 = store.MergeSessions([a1.Id, a2.Id], "合并拼接");
        Assert.True(merged1.HasAudio);
        Assert.Equal(0, merged1.AudioStart);
        var mergedFiles1 = AudioArchive.FindAudioFiles(store.SessionFolder(merged1.Id));
        Assert.Single(mergedFiles1);
        Assert.Equal("audio.m4a", Path.GetFileName(mergedFiles1[0]));

        // Case 2: ConcatAudio fails & first source has NO audio, second source starts +300s later with audio -> segmented fallback + AudioStart=300
        store.ConcatAudio = (_, _) => false;
        var b1 = store.Begin();
        store.Mutate(b1.Id, x => { x.StartedAt = t0; x.Lines.Add(new TranscriptLine { Id = "1", T = 5, Src = "无录音段" }); });
        store.End(t0.AddMinutes(2));

        var b2 = store.Begin();
        store.Mutate(b2.Id, x => { x.StartedAt = t0.AddMinutes(5); x.Lines.Add(new TranscriptLine { Id = "2", T = 10, Src = "有录音段" }); });
        store.End(t0.AddMinutes(7));
        var b2Wav = Path.Combine(store.SessionFolder(b2.Id), "audio.wav");
        WriteToneWav(b2Wav, 0.3);
        store.SetHasAudio(b2.Id, true);

        var b3 = store.Begin();
        store.Mutate(b3.Id, x => { x.StartedAt = t0.AddMinutes(10); x.Lines.Add(new TranscriptLine { Id = "3", T = 10, Src = "第三段" }); });
        store.End(t0.AddMinutes(12));
        File.WriteAllBytes(Path.Combine(store.SessionFolder(b3.Id), "audio.m4a"), new byte[300]);
        store.SetHasAudio(b3.Id, true);

        var merged2 = store.MergeSessions([b1.Id, b2.Id, b3.Id], "分段保底");
        Assert.True(merged2.HasAudio);
        Assert.Equal(300.0, merged2.AudioStart);
        var mergedFiles2 = AudioArchive.FindAudioFiles(store.SessionFolder(merged2.Id));
        Assert.Equal(2, mergedFiles2.Count);
        Assert.Equal("audio.wav", Path.GetFileName(mergedFiles2[0]));
        Assert.Equal("audio.part-002.m4a", Path.GetFileName(mergedFiles2[1]));
    }

    [Fact]
    public void AppModelBase_SaveFailed_ThrottlesAlerts_EscalatesDiskFull_AndClearsOnRecovery()
    {
        var storeDir = SubDir("save-alert-store");
        var store = new SessionStore(storeDir);
        long clockMs = 10_000;
        var model = new TestAlertAppModel(new AppModelOptions
        {
            Store = store,
            Settings = new AppSettings(),
            ProfileDir = tempRoot,
            NowTicksMs = () => clockMs,
        })
        {
            SaveAlertCooldown = TimeSpan.FromSeconds(15),
        };
        try
        {
            var alerts = new List<(string Message, bool IsDiskFull)>();
            var toasts = new List<string>();
            var clearedCount = 0;
            model.SaveAlert += (msg, full) => alerts.Add((msg, full));
            model.Toast += msg => toasts.Add(msg);
            model.SaveAlertCleared += () => clearedCount++;

            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "hello" }));

            var blocker = Path.Combine(store.Folder(s.Id), "session.json.tmp");
            Directory.CreateDirectory(blocker);

            // 1. First general failure emits immediately.
            store.SaveNow(s.Id);
            Assert.Single(alerts);
            Assert.False(alerts[0].IsDiskFull);
            Assert.Single(toasts);
            Assert.NotNull(model.LatestSaveAlert);
            Assert.DoesNotContain(storeDir, alerts[0].Message, StringComparison.OrdinalIgnoreCase);

            // 2. Repeat general failure within 15s is throttled.
            clockMs += 5_000;
            store.SaveNow(s.Id);
            Assert.Single(alerts);
            Assert.Single(toasts);

            // 3. Failure after 15s cooldown emits again.
            clockMs += 16_000;
            store.SaveNow(s.Id);
            Assert.Equal(2, alerts.Count);
            Assert.Equal(2, toasts.Count);

            // 4. Escalation to disk-full via SaveFailed within cooldown emits immediately!
            clockMs += 2_000;
            var saveFailedMethod = typeof(AppModelBase).GetMethod("OnStoreSaveFailed",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            saveFailedMethod.Invoke(model, [s.Id, new IOException("There is not enough space on the disk.", unchecked((int)0x80070070))]);
            Assert.Equal(3, alerts.Count);
            Assert.True(alerts[2].IsDiskFull);
            Assert.Equal(3, toasts.Count);

            // 5. Duplicate disk-full within 15s is throttled.
            clockMs += 3_000;
            saveFailedMethod.Invoke(model, [s.Id, new IOException("No space left on device", 28)]);
            Assert.Equal(3, alerts.Count);

            // 6. Unblock & recover via direct SaveNow (without Store.Changed) -> SaveSucceeded & SaveAlertCleared fire.
            Directory.Delete(blocker, recursive: true);
            var saveSucceededIds = new List<string>();
            store.SaveSucceeded += sid => saveSucceededIds.Add(sid);
            store.SaveNow(s.Id);
            Assert.Equal([s.Id], saveSucceededIds);
            Assert.Equal(0, store.ConsecutiveSaveFailures);
            Assert.Equal(1, clearedCount);
            Assert.Null(model.LatestSaveAlert);

            // 7. WAL checkpoint (needCheckpoint) failure emits SaveFailed & recovery clears alert.
            store.WalCheckpointThreshold = 1;
            Directory.CreateDirectory(blocker);
            Assert.True(store.UpsertLine(s.Id, new TranscriptLine { Id = "l2", T = 2, Src = "checkpoint fail" }));
            Assert.Equal(4, alerts.Count);
            Assert.NotNull(model.LatestSaveAlert);

            Directory.Delete(blocker, recursive: true);
            Assert.True(store.UpsertLine(s.Id, new TranscriptLine { Id = "l3", T = 3, Src = "checkpoint ok" }));
            Assert.Equal(2, saveSucceededIds.Count);
            Assert.Equal(2, clearedCount);
            Assert.Null(model.LatestSaveAlert);
        }
        finally
        {
            model.ShutdownBase();
        }
    }

#if WINDOWS
    private static bool CanOpenWaveOut(string wavPath)
    {
        try
        {
            using var reader = new AudioFileReader(wavPath);
            using var output = new WaveOutEvent();
            output.Init(reader);
            return true;
        }
        catch (MmException ex) when (ex.Result is MmResult.NoDriver or MmResult.BadDeviceId)
        {
            return false;
        }
    }

    [Fact]
    public void WindowsAudioArchive_ConcatToM4a_AndLocalAudioPlayer_CumulativePlaylist()
    {
        var dir = SubDir("win-concat-playlist");
        var seg1 = Path.Combine(dir, "seg1.wav");
        var seg2 = Path.Combine(dir, "seg2.wav");
        var outM4a = Path.Combine(dir, "merged.m4a");
        WriteToneWav(seg1, 1.0, 0.3f);
        WriteToneWav(seg2, 1.0, 0.4f);

        Assert.True(WindowsAudioArchive.ConcatToM4a([seg1, seg2], outM4a));
        Assert.True(File.Exists(outM4a));
        Assert.True(new FileInfo(outM4a).Length > 128);
        using (var reader = new AudioFileReader(outM4a))
            Assert.InRange(reader.TotalTime.TotalSeconds, 1.7, 2.3);

        if (!CanOpenWaveOut(seg1)) return;

        using var player = new LocalAudioPlayer();
        Assert.True(player.LoadPlaylist([seg1, seg2]));
        Assert.True(player.IsLoaded);
        Assert.InRange(player.DurationSeconds, 1.8, 2.2);
        Assert.Equal(seg1, player.LoadedPath);

        player.Seek(1.4);
        Assert.Equal(seg2, player.LoadedPath);
        Assert.InRange(player.PositionSeconds, 1.25, 1.55);

        player.Seek(0.3);
        Assert.Equal(seg1, player.LoadedPath);
        Assert.InRange(player.PositionSeconds, 0.2, 0.45);
    }
#endif
}
