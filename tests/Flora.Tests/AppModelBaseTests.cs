using System.Buffers.Binary;
using System.Text.Json;
using Flora.Audio;
using Flora.Speech;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class AppModelBaseTests : IDisposable
{
    private readonly string origRoaming = Paths.Roaming;
    private readonly string origLocal = Paths.Local;
    private readonly string tempRoot;
    private readonly string roamingDir;
    private readonly string localDir;
    private readonly string recordingsDir;

    public AppModelBaseTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"flora-appmodelbase-{Guid.NewGuid():N}");
        roamingDir = Path.Combine(tempRoot, "roaming");
        localDir = Path.Combine(tempRoot, "local");
        recordingsDir = Path.Combine(localDir, "recordings");
        Directory.CreateDirectory(roamingDir);
        Directory.CreateDirectory(localDir);
        Directory.CreateDirectory(recordingsDir);
        Paths.Roaming = roamingDir;
        Paths.Local = localDir;
    }

    public void Dispose()
    {
        Paths.Roaming = origRoaming;
        Paths.Local = origLocal;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
        catch { }
    }

    private sealed class TestAppModel : AppModelBase
    {
        public string? MockLiveSessionId { get; set; }
        public bool MockIsListening { get; set; }
        public bool MockIsPaused { get; set; }
        public bool? MockModelsReady { get; set; }
        public List<Action> DispatchedActions { get; } = [];
        public bool DispatchInline { get; set; } = true;
        public int StateChangedHooks { get; private set; }
        public int SettingsSavedHooks { get; private set; }
        public List<string> MutatedSessions { get; } = [];

        public TestAppModel(AppModelOptions? options = null) : base(options) { }

        public override bool IsListening => MockIsListening || base.IsListening;
        public override bool IsPaused => MockIsPaused || base.IsPaused;
        public override string? LiveSessionId => MockLiveSessionId ?? base.LiveSessionId;
        public override bool ModelsReady => MockModelsReady ?? base.ModelsReady;

        public override void Ui(Action action)
        {
            DispatchedActions.Add(action);
            if (DispatchInline) action();
        }

        protected override void OnStateChanged() => StateChangedHooks++;
        protected override void OnSettingsSaved() => SettingsSavedHooks++;
        protected override void OnAfterVoiceOrLineMutation(string sessionId) => MutatedSessions.Add(sessionId);

        public void InvokeSaveSettingsNowCore() => SaveSettingsNowCore();
        public bool InvokeTrySaveSettingsNowCore() => TrySaveSettingsNowCore();
        public bool InvokeIsShuttingDown => shuttingDown;
        public CancellationToken ShutdownToken => shutdownCts.Token;

        public Task<bool> InvokeRunModelLoadingAsync(Func<int, bool> loadCore, Action<Exception>? onFailure = null) =>
            RunModelLoadingAsync(loadCore, onFailure);

        public Task InvokeWaitPendingModelLoadingAsync() => WaitPendingModelLoadingAsync();
        public void InvokeClearModelLoadingTask() => ClearModelLoadingTask();
        public void InvokeStartCoachTimer() => StartCoachTimer();
        public void InvokeStopCoachTimer() => StopCoachTimer();
        public void InvokeRunCoach(bool manual, bool prioritizeReply = true) => RunCoach(manual, prioritizeReply);
    }

    private TestAppModel CreateModel(AppSettings? settings = null, AiClient? ai = null)
    {
        var store = new SessionStore(Path.Combine(roamingDir, "Sessions"));
        var models = new ModelStore(Path.Combine(localDir, "models"));
        var glossary = new Glossary(Path.Combine(roamingDir, "glossary.json"));
        var voices = new VoiceLibrary(Path.Combine(roamingDir, "voices.json"));
        return new TestAppModel(new AppModelOptions
        {
            Settings = settings ?? new AppSettings(),
            Store = store,
            Models = models,
            Ai = ai ?? new AiClient(),
            Glossary = glossary,
            Voices = voices,
            MyTemplates = [],
        });
    }

    [Fact]
    public async Task DebouncedSettingsSave_CoalescesAndFlushesToDisk()
    {
        var model = CreateModel();
        try
        {
            model.Settings.SubtitleFontSize = 31;
            model.SaveSettingsDebounced(80);
            model.Settings.OverlayOpacity = 0.72;
            model.SaveSettingsDebounced(80);

            await Task.Delay(350);

            var settingsFile = Path.Combine(roamingDir, "settings.json");
            Assert.True(File.Exists(settingsFile));
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile), Json.Options)!;
            Assert.Equal(31, loaded.SubtitleFontSize);
            Assert.Equal(0.72, loaded.OverlayOpacity);

            // Explicit FlushPendingSettingsSave writes immediately without waiting for timer.
            model.Settings.ReadingScale = 1.45;
            model.SaveSettingsDebounced(10_000);
            model.FlushPendingSettingsSave();

            loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile), Json.Options)!;
            Assert.Equal(1.45, loaded.ReadingScale);

            // SaveSettings triggers OnSettingsSaved and StateChanged.
            var stateEvents = 0;
            var displayEvents = 0;
            model.StateChanged += () => stateEvents++;
            model.DisplaySettingsChanged += () => displayEvents++;
            model.Settings.Target = "ja";
            model.SaveSettings();
            model.NotifyDisplaySettingsChanged();

            Assert.Equal(1, stateEvents);
            Assert.Equal(1, model.StateChangedHooks);
            Assert.Equal(1, model.SettingsSavedHooks);
            Assert.Equal(1, displayEvents);
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void TemplatesAndSpeakerDisplay_LookupSaveAndSyncWork()
    {
        var model = CreateModel();
        try
        {
            var custom = new NoteTemplate
            {
                Id = "my-custom1",
                Name = "自定义周会",
                Focus = "关注延期",
            };
            model.MyTemplates.Add(custom);
            model.Settings.DefaultTemplateId = custom.Id;
            model.SaveTemplates();

            var s1 = new Session { TemplateId = custom.Id, SpeakerDisplay = SpeakerDisplayMode.NameWithNumber };
            var s2 = new Session { TemplateId = "non-existent" };
            var s3 = new Session();

            Assert.Equal(custom.Id, model.TemplateFor(s1).Id);
            Assert.Equal(NoteTemplates.DefaultId, model.TemplateFor(s2).Id);
            Assert.Equal(custom.Id, model.TemplateFor(s3).Id);
            Assert.Equal(SpeakerDisplayMode.NameWithNumber, model.SpeakerDisplayFor(s1));
            Assert.Equal(SpeakerDisplayMode.Name, model.SpeakerDisplayFor(s3));

            // Deleting active default template falls back to NoteTemplates.DefaultId.
            model.MyTemplates.Clear();
            model.SaveTemplates();
            Assert.Equal(NoteTemplates.DefaultId, model.Settings.DefaultTemplateId);

            // ApplySyncedTemplates replaces non-built-in templates and saves.
            var stateCount = 0;
            model.StateChanged += () => stateCount++;
            var synced = new NoteTemplate
            {
                Id = "my-synced1",
                Name = "同步模板",
                BuiltIn = false,
            };
            model.ApplySyncedTemplates([NoteTemplates.BuiltIn[0], synced]);

            Assert.Single(model.MyTemplates);
            Assert.Equal("my-synced1", model.MyTemplates[0].Id);
            Assert.True(stateCount >= 1);
            Assert.True(File.Exists(Path.Combine(roamingDir, "templates.json")));
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void LineEdits_SpeakerVoiceOps_CorrectMeeting_AndSnapshotsWork()
    {
        var model = CreateModel();
        try
        {
            var session = model.Store.Begin();
            model.Store.Mutate(session.Id, s =>
            {
                s.Lines.Add(new TranscriptLine
                {
                    Id = "l1",
                    T = 1.0,
                    Speaker = "them",
                    Voice = 1,
                    Src = "Hello wrld",
                    Dst = "你好世界",
                });
                s.Lines.Add(new TranscriptLine
                {
                    Id = "l2",
                    T = 3.0,
                    Speaker = "them",
                    Voice = 2,
                    Src = "Second line wrld",
                });
                s.VoiceVectors = new Dictionary<string, float[]>
                {
                    ["1"] = [0.6f, 0.8f, 0.0f],
                    ["2"] = [0.0f, 0.6f, 0.8f],
                };
            });
            model.Store.End();

            var lineEvents = new List<string>();
            var notesEvents = 0;
            var toasts = new List<string>();
            model.LineChanged += id => lineEvents.Add(id);
            model.NotesChanged += () => notesEvents++;
            model.Toast += msg => toasts.Add(msg);

            // UpdateLineText
            Assert.True(model.UpdateLineText(session.Id, "l1", "Hello world", "你好世界2"));
            Assert.Contains("l1", lineEvents);
            var afterUpdate = model.Store.Snapshot(session.Id)!;
            Assert.Equal("Hello world", afterUpdate.Lines[0].Src);
            Assert.Equal("你好世界2", afterUpdate.Lines[0].Dst);

            // CorrectMeeting
            var replaced = model.CorrectMeeting(session.Id, "wrld", "world");
            Assert.Equal(1, replaced);
            Assert.Equal("Second line world", model.Store.Snapshot(session.Id)!.Lines[1].Src);

            // ReassignLineSpeaker
            Assert.True(model.ReassignLineSpeaker(session.Id, "l2", "me", null));
            Assert.Equal("me", model.Store.Snapshot(session.Id)!.Lines[1].Speaker);
            Assert.Contains(session.Id, model.MutatedSessions);

            // RenameVoice + twin merge + EnrollVoice
            Assert.True(model.CanEnrollVoice(session.Id, 1));
            Assert.False(model.CanEnrollVoice(session.Id, 99));
            Assert.False(model.EnrollVoice(session.Id, 1, "   "));
            Assert.True(model.EnrollVoice(session.Id, 1, "Alice"));
            Assert.True(model.Voices.HasName("Alice"));

            model.RenameVoice(session.Id, 1, "Alice");
            Assert.True(notesEvents >= 2);
            Assert.Equal("Alice", model.Store.Snapshot(session.Id)!.VoiceNames?["1"]);

            // AttachSnapshot & SnapshotMimeType
            Assert.Equal("image/png", AppModelBase.SnapshotMimeType("shot.png"));
            Assert.Equal("image/jpeg", AppModelBase.SnapshotMimeType("photo.JPG"));
            var snap = model.AttachSnapshot(session.Id, 4.5, [0x89, 0x50, 0x4E, 0x47], ".png");
            Assert.NotNull(snap);
            Assert.NotEmpty(toasts);

            // DeleteLine
            Assert.True(model.DeleteLine(session.Id, "l2"));
            Assert.Single(model.Store.Snapshot(session.Id)!.Lines);
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void LiveCoach_Lifecycle_Timers_Context_AndAutoEnableWork()
    {
        var provider = new AiProvider
        {
            Id = "p1",
            Preset = "openai",
            Name = "OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            Model = "gpt-4o-mini",
        };
        var settings = new AppSettings
        {
            Providers = [provider],
            ActiveProviderId = provider.Id,
        };
        var model = CreateModel(settings: settings);
        try
        {
            AIKey.Save(provider.Id, "sk-test-123456");
            model.Ai.Refresh();

            var coachEvents = 0;
            model.CoachChanged += () => coachEvents++;

            // No live session -> Inactive
            model.SyncCoach();
            Assert.Equal(CoachState.Inactive, model.CoachView.State);

            // Live session starts -> Off by default when LiveFocus is false (ready for manual opt-in)
            var session = model.Store.Begin();
            model.Store.Mutate(session.Id, s =>
            {
                s.Lines.Add(new TranscriptLine { Id = "c1", T = 1.0, Speaker = "them", Voice = 1, Src = "We need delivery by Friday." });
            });
            model.MockLiveSessionId = session.Id;
            model.MockIsListening = true;
            Assert.False(model.Settings.LiveFocus);
            model.BeginCoach(resumeId: null);
            model.SyncCoach();

            Assert.False(model.CoachView.Enabled);
            Assert.Equal(CoachState.Off, model.CoachView.State);
            Assert.NotNull(model.CoachTarget);

            // When LiveFocus is turned on, a new meeting enables coach automatically
            model.Settings.LiveFocus = true;
            model.BeginCoach(resumeId: null);
            model.SyncCoach();
            Assert.True(model.CoachView.Enabled);
            Assert.Equal(CoachState.Pending, model.CoachView.State);
            Assert.NotNull(model.CoachTarget);

            // When LiveFocus is turned back off, a new meeting starts in Off state for manual opt-in
            model.Settings.LiveFocus = false;
            model.BeginCoach(resumeId: null);
            model.SyncCoach();
            Assert.Equal(CoachState.Off, model.CoachView.State);
            Assert.NotNull(model.CoachTarget);

            // EnableCoach activates LiveCoach, observes existing "them" speech -> Pending, and starts timer
            model.EnableCoach(room: false, remember: true);
            Assert.True(model.CoachView.Enabled);
            Assert.Equal(CoachState.Pending, model.CoachView.State);
            Assert.True(model.Settings.AutoCoachCumulative);
            Assert.Equal(model.CoachTarget, model.Settings.AutoCoachTarget);
            Assert.True(coachEvents >= 1);

            // StartCoachTimer / StopCoachTimer are safe and idempotent
            model.InvokeStartCoachTimer();
            model.InvokeStopCoachTimer();

            // Pausing pauses LiveCoach
            model.MockIsPaused = true;
            model.SyncCoach();
            Assert.Equal(CoachState.Paused, model.CoachView.State);

            // Unpausing resumes
            model.MockIsPaused = false;
            model.SyncCoach();
            Assert.Equal(CoachState.Pending, model.CoachView.State);

            // DisableCoach disables and clears AutoCoachTarget
            model.DisableCoach();
            Assert.False(model.CoachView.Enabled);
            Assert.Null(model.Settings.AutoCoachTarget);

            // Auto-coach opt-in on new session with pending background
            Assert.True(model.SaveAutoCoach(model.CoachTarget, room: true));
            var group = model.Store.CreateGroup("Test Group", session.Id);
            var note = new ProjectMemory(roamingDir).Save(group.Id, MemoryKind.Decision, "Budget capped at 50k", "Test");
            model.SetPendingCoachBackground([note]);
            model.BeginCoach(resumeId: null);
            model.SyncCoach();
            Assert.True(model.CoachView.Enabled);
            Assert.Equal(1, model.CoachView.ContextCount);

            // EndCoach clears live context and stops timer
            model.EndCoach();
            Assert.Equal(CoachState.Inactive, model.CoachView.State);
            Assert.False(model.CoachView.Enabled);
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void RecoverOrphanRecordings_RepairsTruncatedWavAndArchives()
    {
        var model = CreateModel(new AppSettings { KeepAudio = true });
        try
        {
            var session = model.Store.Begin();
            model.Store.Mutate(session.Id, s =>
                s.Lines.Add(new TranscriptLine { Id = "r1", T = 0.5, Src = "崩溃恢复" }));
            model.Store.End();

            var wavPath = Path.Combine(recordingsDir, $"{session.Id}.wav");
            using (var w = new Pcm16WavWriter(wavPath, 16000))
                w.Write(Enumerable.Repeat(0.2f, 4000).ToArray());

            // Simulate crash before Dispose()
            using (var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Span<byte> zero = stackalloc byte[4];
                fs.Seek(4, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(zero, 36);
                fs.Write(zero);
                fs.Seek(40, SeekOrigin.Begin);
                fs.Write(new byte[4]);
            }

            var archivedCalled = false;
            var result = model.RecoverOrphanRecordings(
                recordingsDir,
                (id, paths) =>
                {
                    archivedCalled = true;
                    var dest = Path.Combine(model.Store.SessionFolder(id), "audio.wav");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    return AudioArchive.MixWavsToMonoPcm16(paths, dest) ? dest : null;
                });

            Assert.True(archivedCalled);
            Assert.Equal(1, result.RecoveredSessions);
            Assert.Equal(1, result.RepairedFiles);
            Assert.True(model.Store.Get(session.Id)!.HasAudio);
            Assert.False(File.Exists(wavPath));
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public async Task ModelLoadingSynchronization_CoalescesAndRecoversAfterFailure()
    {
        var model = CreateModel();
        model.MockModelsReady = true;
        try
        {
            var callCount = 0;
            using var gate = new ManualResetEventSlim(false);
            var t1 = model.InvokeRunModelLoadingAsync(_ =>
            {
                Interlocked.Increment(ref callCount);
                gate.Wait(TimeSpan.FromSeconds(5));
                return false; // simulate failed load
            });
            var t2 = model.InvokeRunModelLoadingAsync(_ =>
            {
                Interlocked.Increment(ref callCount);
                return true;
            });

            Assert.True(model.IsModelLoading);
            gate.Set();
            Assert.False(await t1);
            Assert.False(await t2);
            Assert.Equal(1, callCount);
            Assert.False(model.IsModelLoading);

            // Subsequent attempt runs fresh after failure
            var retried = await model.InvokeRunModelLoadingAsync(_ =>
            {
                Interlocked.Increment(ref callCount);
                return true;
            });
            Assert.True(retried);
            Assert.Equal(2, callCount);
            await model.InvokeWaitPendingModelLoadingAsync();
            model.InvokeClearModelLoadingTask();
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void ShutdownBase_FlushesPendingSettings_CancelsCts_AndIsIdempotent()
    {
        var model = CreateModel();
        model.Settings.SubtitleFontSize = 33;
        model.SaveSettingsDebounced(60_000);

        model.ShutdownBase();

        Assert.True(model.InvokeIsShuttingDown);
        Assert.True(model.ShutdownToken.IsCancellationRequested);
        var settingsFile = Path.Combine(roamingDir, "settings.json");
        Assert.True(File.Exists(settingsFile));
        var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile), Json.Options)!;
        Assert.Equal(33, saved.SubtitleFontSize);

        // Second call is a safe no-op.
        model.ShutdownBase();
    }
}
