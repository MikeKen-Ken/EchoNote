using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class InboxAutomationTests : IDisposable
{
    private sealed class MemoryKeys : IKeyStore
    {
        public string? Read(string providerId) => null;
        public bool Save(string providerId, string key) => true;
        public void Remove(string providerId) { }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public string? Body;
        public int Count;
        public Func<CancellationToken, Task>? During;
        public HttpStatusCode Response = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Body = await request.Content!.ReadAsStringAsync(ct);
            if (During != null) await During(ct);
            const string content = """
                {"title":"Design","summary":"Finalize design.","conclusions":[{"text":"Approved","evidence":["L1"]}],
                 "todos":[{"text":"Ship","owner":"Alex","due":"Friday","evidence":["L2"]}]}
                """;
            return new HttpResponseMessage(Response)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content }, finish_reason = "stop" } }
                }))
            };
        }
    }

    private readonly string folder = Directory.CreateTempSubdirectory("inbox-automation").FullName;
    private readonly IKeyStore? original = AIKey.Backend;
    private readonly Handler handler = new();
    private readonly AiProvider provider = new() { BaseUrl = "https://service.invalid/v1", Model = "test" };
    private readonly HttpClient http;
    private readonly AiClient ai;
    private readonly SessionStore store;
    private InboxAutomation settings;
    private readonly string id;
    private readonly Session input = new()
    {
        Title = "PRIVATE_FILE", Renamed = false, StartedAt = DateTime.UtcNow.AddHours(-1), EndedAt = DateTime.UtcNow,
        Lines = [new() { Id = "a", T = 0, Src = "Approved", Voice = 1 }, new() { Id = "b", T = 6.25, Src = "Ship by Friday", Voice = 2 }],
        UserNotes = "PRIVATE_SCRATCH", VoiceNames = new() { ["1"] = "PRIVATE_SPEAKER" },
        Snapshots = [new() { Caption = "PRIVATE_SCREEN" }]
    };

    public InboxAutomationTests()
    {
        AIKey.Backend = new MemoryKeys();
        AIKey.Save(provider.Id, "fake");
        http = AiClient.CreateDefaultHttpClient(handler);
        ai = new AiClient(http) { Provider = () => provider };
        store = new SessionStore(Path.Combine(folder, "sessions"));
        id = store.Import(input);
        settings = new InboxAutomation(folder);
    }

    private Task<bool> Run() => settings.RunNextAsync(store, ai, _ => true, () => "English", default);

    private void Enable()
    {
        settings.Authorize(AiClient.TargetId(provider), []);
        settings.Enqueue(id, input);
    }

    [Fact]
    public async Task OptInIsScopedToNewFilesAndRevocationSurvivesRestart()
    {
        Assert.False(settings.Notify);
        Assert.False(settings.Voices);
        settings.Enqueue(id, input);
        Assert.False(await Run());
        settings.Authorize(AiClient.TargetId(provider), [new(id, "", "old", ".wav", input.StartedAt)]);
        settings.Enqueue(id, input);
        Assert.False(await Run());
        Enable();
        settings.SetNotify(true);
        settings.SetVoices(true);
        settings.Authorize(null, []);
        settings = new InboxAutomation(folder);
        Assert.True(settings.Notify);
        Assert.True(settings.Voices);
        Assert.Null(settings.Target);
        Assert.False(await Run());
        Assert.Equal(0, handler.Count);
    }

    [Fact]
    public async Task ReencodingBeforePublicationReplacesStagedDigestButKeepsApprovalScope()
    {
        settings.Authorize(AiClient.TargetId(provider), []);
        var interrupted = new Session { StartedAt = input.StartedAt, Lines = [new() { Id = "stale", Src = "failed" }] };
        settings.Enqueue(id, interrupted);
        settings = new InboxAutomation(folder);
        settings.Enqueue(id, input);
        Assert.True(await Run());
        Assert.Equal(1, handler.Count);
        Assert.True(store.Get(id)!.Notes!.Final);
    }

    [Fact]
    public async Task PreRegisteredImportWaitsForDurableReceiptAcrossRestart()
    {
        Enable();
        Assert.False(await settings.RunNextAsync(store, ai, _ => false, () => "English", default));
        Assert.Equal(0, handler.Count);
        settings = new InboxAutomation(folder);
        Assert.True(await Run());
        Assert.False(await Run());
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task ResumedJobKeepsEvidenceAndNeverSendsPrivateFields()
    {
        Enable();
        settings.Enqueue(id, input);
        settings = new InboxAutomation(folder);
        Assert.True(await Run());
        Assert.False(await Run());
        Assert.Equal(1, handler.Count);
        var body = JsonNode.Parse(handler.Body!)!;
        Assert.Null(body["max_tokens"]);
        Assert.Null(body["max_completion_tokens"]);
        Assert.DoesNotContain("PRIVATE_", handler.Body!);
        Assert.Contains("Ship by Friday", body["messages"]![0]!["content"]!.GetValue<string>());
        var saved = new SessionStore(Path.Combine(folder, "sessions")).Snapshot(id)!;
        Assert.Contains("Design", saved.DisplayTitle);
        Assert.True(saved.Notes!.Final);
        Assert.Equal(0d, saved.Notes.Conclusions.Single().T);
        Assert.Equal(6.25, saved.Notes.Todos.Single().T);
        Assert.Equal("PRIVATE_SCRATCH", saved.UserNotes);
        Assert.DoesNotContain("Ship by Friday", File.ReadAllText(Path.Combine(folder, "automation.json")));
    }

    [Theory]
    [InlineData("target")]
    [InlineData("key")]
    [InlineData("edited")]
    [InlineData("http")]
    public async Task FailureRetainsTranscriptAndLeavesManualGenerationAvailable(string reason)
    {
        Enable();
        if (reason == "target") provider.BaseUrl = "https://other.invalid/v1";
        if (reason == "key") AIKey.Remove(provider.Id);
        if (reason == "edited") store.Mutate(id, s => s.Lines[0].Src = "Private addition");
        if (reason == "http") handler.Response = HttpStatusCode.Forbidden;
        Assert.True(await Run());
        Assert.Equal(reason == "http" ? 1 : 0, handler.Count);
        settings = new InboxAutomation(folder);
        Assert.False(await Run());
        Assert.Equal(InboxAutomation.NotesState.Failed, settings.Status(id));
        Assert.Equal(2, store.LinesOf(id).Count);
        Assert.Null(store.Get(id)!.Notes);
        provider.BaseUrl = "https://service.invalid/v1";
        AIKey.Save(provider.Id, "fake");
        handler.Response = HttpStatusCode.OK;
        var manual = new NotesEngine(ai, store) { Language = () => "English" };
        await manual.Update(id, final: true);
        Assert.True(store.Get(id)!.Notes?.Final);
    }

    [Fact]
    public async Task RevokingInFlightCancelsWithoutSaving()
    {
        Enable();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.During = token => { started.TrySetResult(); return Task.Delay(TimeSpan.FromSeconds(10), token); };
        var work = Run();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        settings.Authorize(null, []);
        await work.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(store.Get(id)!.Notes);
        Assert.Null(settings.Status(id));
    }

    [Fact]
    public async Task RaceWithManualNotesKeepsTheManualEdits()
    {
        Enable();
        handler.During = _ =>
        {
            store.Rename(id, "Custom title");
            store.SetNotes(id, new MeetingNotes { Summary = "Hand edited" });
            return Task.CompletedTask;
        };
        Assert.True(await Run());
        Assert.Equal("Custom title", store.Get(id)!.DisplayTitle);
        Assert.Equal("Hand edited", store.Get(id)!.Notes!.Summary);
    }

    [Fact]
    public void InvalidPreferencesFailClosedAndWriteFailurePreservesGrant()
    {
        var file = Path.Combine(folder, "automation.json");
        File.WriteAllText(file, "{");
        settings = new InboxAutomation(folder);
        Assert.True(settings.InvalidFile);
        Assert.Null(settings.Target);
        Directory.CreateDirectory(file + ".tmp");
        Assert.ThrowsAny<Exception>(() => Enable());
        Assert.Null(settings.Target);
    }

    [Fact]
    public async Task LongRecordingInBacklogPersistsAcrossRestartAndUsesMultipleRequests()
    {
        var longClip = new Session
        {
            StartedAt = DateTime.UtcNow.AddDays(-8), EndedAt = DateTime.UtcNow.AddDays(-8).AddHours(2),
            Lines = Enumerable.Range(0, 600).Select(i => new TranscriptLine
                { Id = i.ToString(), T = 12 * i, Src = new string('x', 60) }).ToList()
        };
        var longId = store.Import(longClip);
        Enable();
        settings.Enqueue(longId, longClip);
        settings = new InboxAutomation(folder);
        Assert.True(await Run());
        Assert.True(await Run());
        Assert.False(await Run());
        Assert.True(handler.Count > 3);
        Assert.Equal(600, store.Get(longId)!.Notes!.Covered);
        Assert.True(store.Get(id)!.Notes!.Final);
    }

    [Fact]
    public async Task BlockedNotesWriteLeavesSavedRecordingAvailable()
    {
        Enable();
        Directory.CreateDirectory(Path.Combine(store.Folder(id), "session.json.notes.tmp"));
        Assert.True(await Run());
        Assert.Equal(InboxAutomation.NotesState.Failed, settings.Status(id));
        Assert.Null(store.Get(id)!.Notes);
        var saved = new SessionStore(Path.Combine(folder, "sessions")).Get(id)!;
        Assert.Null(saved.Notes);
        Assert.Equal(2, saved.Lines.Count);
    }

    [Fact]
    public async Task SettingsChangedAfterDigestCheckAreRecheckedAtTheClient()
    {
        Enable();
        var run = await settings.RunNextAsync(store, ai, _ => true, () =>
        {
            provider.Model = "new-model";
            return "English";
        }, default);
        Assert.True(run);
        Assert.Equal(0, handler.Count);
        Assert.Null(store.Get(id)!.Notes);
    }

    [Fact]
    public void TopicFallbackWithoutAnyEvidenceIsNotAPlaybackTarget()
    {
        var notes = NotesPrompt.Parse("""
            {"topics":[{"title":"Unknown","start":900,"evidence":["L99"]}]}
            """, [0,10], 0)!;
        var topic = notes.Topics.Single();
        Assert.False(topic.CanReplayAt(0));
        topic.PointTimes = [0];
        Assert.True(topic.CanReplayAt(0));
    }

    [Fact]
    public void OutOfRangeModelTimesDoNotCreateSpuriousPlaybackLinks()
    {
        var notes = NotesPrompt.Parse("""
            {"topics":[{"title":"First","start":900,"evidence":["L99"],
                "points":[{"text":"One","evidence":["L2"]}],
                "fishbone":{"question":"X","branches":[{"label":"A","t":999},{"label":"B","t":-5}]}}]}
            """, [0,10], 0)!;
        Assert.Equal(10, notes.Topics.Single().Start);
        Assert.All(notes.Topics.Single().Fishbone!.Branches, b => Assert.Null(b.T));
    }

    [Fact]
    public void NotesEvidenceUsesTranscriptTimeRatherThanUnsupportedModelNumbers()
    {
        const string raw = """
            {"topics":[{"title":"Planning","start":900,"evidence":["L2"],
              "points":[{"text":"Agreed","evidence":["L1"]}],
              "fishbone":{"question":"Why","branches":[{"label":"One","t":1200,"evidence":["L2"]},
                {"label":"Two","evidence":["L1"]}]}}],
             "todos":[{"text":"Unverified","evidence":["L99"]}]}
            """;
        var notes = NotesPrompt.Parse(raw, [0d, 6.25], 0)!;
        Assert.Equal(6.25, notes.Topics.Single().Start);
        Assert.Equal(0d, notes.Topics.Single().PointTime(0));
        Assert.Equal(6.25, notes.Topics.Single().Fishbone!.Branches[0].T);
        Assert.Null(notes.Todos.Single().T);
    }

    public void Dispose()
    {
        AIKey.Backend = original;
        http.Dispose();
        store.Flush();
        Directory.Delete(folder, true);
    }
}
