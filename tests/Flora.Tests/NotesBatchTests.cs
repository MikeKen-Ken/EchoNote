using Flora;

namespace Flora.Tests;

public class NotesBatchTests
{
    [Fact]
    public async Task LongSingleLineIsCompleteAndRequestsAreBounded()
    {
        var source = string.Concat(Enumerable.Range(0, 10000).Select(i => $"唯一{i:D5}😀"));
        var lines = new List<TranscriptLine> { new() { Id = "a", T = 1234, Src = source } };
        var prompts = new List<string>();
        var active = 0;
        var peak = 0;
        var result = await NotesBatch.Generate(lines, "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow,
            async p =>
            {
                var count = Interlocked.Increment(ref active);
                lock (prompts) { peak = Math.Max(peak, count); prompts.Add(p); }
                await Task.Delay(10);
                Interlocked.Decrement(ref active);
                return "{\"summary\":\"Meeting summary\"}";
            });
        Assert.NotNull(result);
        Assert.Equal(2, peak);
        Assert.All(prompts, p => Assert.True(p.Length <= NotesBatch.MaxPromptChars));
        var extracted = prompts.Where(p => !p.Contains("Ordered partial notes (JSON)")).Select(p =>
        {
            var start = p.IndexOf("[L1 ", StringComparison.Ordinal);
            start = p.IndexOf("] ", start, StringComparison.Ordinal) + 2;
            var end = p.IndexOf("\n\nThis meeting ran", start, StringComparison.Ordinal);
            return p[start..end];
        });
        Assert.Equal(source, string.Concat(extracted.OrderBy(x => source.IndexOf(x, StringComparison.Ordinal))));
    }
    [Fact]
    public async Task HierarchyKeepsOrderEvidenceDateAndEveryTemplateSection()
    {
        var lines = Enumerable.Range(0, 18).Select(i => new TranscriptLine
        {
            Id = i.ToString(), Voice = 4, T = 600 + i * 300, Src = $"marker{i:D2} speaker words " + new string('x', 9000)
        }).ToList();
        var template = NoteTemplates.Find("weekly", []);
        var start = new DateTime(2026, 11, 4, 14, 0, 0, DateTimeKind.Local);
        var merges = 0;
        var result = await NotesBatch.Generate(lines, "English", new Dictionary<int, string> { [1] = "Alice" }, template, start,
            async prompt =>
            {
                Assert.True(prompt.Length <= NotesBatch.MaxPromptChars);
                Assert.Contains("2026年11月4日（周三）14:00", prompt);
                foreach (var section in template.Sections) Assert.Contains($"\"{section.Key}\": [", prompt);
                List<int> ids;
                if (prompt.Contains("Ordered partial notes (JSON)"))
                {
                    Interlocked.Increment(ref merges);
                    ids = System.Text.RegularExpressions.Regex.Matches(prompt, "order-(\\d+(?:,\\d+)*)")
                        .SelectMany(m => m.Groups[1].Value.Split(',').Select(int.Parse)).ToList();
                    Assert.Equal(ids.OrderBy(i => i), ids);
                    Assert.Contains("never rebase times", prompt);
                }
                else
                {
                    Assert.Contains("Alice]", prompt);
                    ids = System.Text.RegularExpressions.Regex.Matches(prompt, "marker(\\d+)")
                        .Select(m => int.Parse(m.Groups[1].Value)).ToList();
                    // Finish earlier chunks later to exercise result ordering independently of completion order.
                    await Task.Delay(ids[0] % 2 == 0 ? 20 : 1);
                }
                return "{\"summary\":\"Meeting order-" + string.Join(",", ids) +
                    "\",\"todos\":[{\"text\":\"Deliver report\",\"owner\":\"Alice\",\"due\":\"11月6日\",\"evidence\":[\"L18\"]}]}";
            });
        Assert.True(merges >= 3);
        Assert.Equal("Meeting order-" + string.Join(",", Enumerable.Range(0, 18)), result.Summary);
        Assert.Equal(lines[17].T, result.Todos[0].T);
        Assert.Equal("Alice", result.Todos[0].Owner);
        Assert.Equal(template.Sections.Select(s => s.Key), result.Sections!.Select(s => s.Key));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("language")]
    [InlineData("timeout")]
    public async Task RetriesUnusableResultsAndTransientFailures(string failure)
    {
        var calls = 0;
        var result = await NotesBatch.Generate([new() { Src = "A decision" }], "English", null,
            NoteTemplates.BuiltIn[0], DateTime.UtcNow, _ =>
            {
                if (++calls == 1)
                {
                    if (failure == "timeout") throw new AiException(AiFailure.Timeout);
                    return Task.FromResult(failure switch
                    {
                        "language" => "{\"summary\":\"这是完全中文的会议纪要内容\"}",
                        "oversized" => "{\"summary\":\"" + new string('x', 7000) + "\"}",
                        _ => "invalid"
                    });
                }
                return Task.FromResult("{\"summary\":\"Valid meeting summary\"}");
            });
        Assert.Equal(2, calls);
        Assert.Equal("Valid meeting summary", result.Summary);
    }

    [Theory]
    [InlineData(AiFailure.InvalidKey)]
    [InlineData(AiFailure.NoKey)]
    [InlineData(AiFailure.RateLimited)]
    public async Task DoesNotMultiplyAuthenticationOrClientRateLimitRetries(AiFailure failure)
    {
        var calls = 0;
        var exception = await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate([new() { Src = "Decision" }],
            "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow, _ =>
            {
                calls++;
                throw new AiException(failure);
            }));
        Assert.Equal(failure, exception.Failure);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OversizedTemplateFailsBeforeSending()
    {
        var template = new NoteTemplate { Focus = new string('x', 25000) };
        var calls = 0;
        await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate([new() { Src = "Decision" }],
            "English", null, template, DateTime.UtcNow, _ => { calls++; return Task.FromResult("{}"); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task NearLimitRepliesRemainBoundedAtEveryMergeLevel()
    {
        var merges = 0;
        await NotesBatch.Generate([new() { Src = new string('x', 350000) }], "English", null,
            NoteTemplates.BuiltIn[0], DateTime.UtcNow, prompt =>
            {
                Assert.True(prompt.Length <= NotesBatch.MaxPromptChars);
                if (prompt.Contains("Ordered partial notes (JSON)")) Interlocked.Increment(ref merges);
                return Task.FromResult("{\"summary\":\"" + new string('x', 5900) + "\"}");
            });
        Assert.True(merges >= 10);
    }

    [Fact]
    public async Task EveryBuiltInTemplateFitsAndRetainsItsSections()
    {
        foreach (var template in NoteTemplates.BuiltIn)
        {
            var result = await NotesBatch.Generate([new() { Src = "A meeting decision" }], "English", null,
                template, DateTime.UtcNow, prompt =>
                {
                    Assert.True(prompt.Length <= NotesBatch.MaxPromptChars);
                    foreach (var section in template.Sections) Assert.Contains($"\"{section.Key}\": [", prompt);
                    return Task.FromResult("{\"summary\":\"Meeting summary\"}");
                });
            Assert.Equal(template.Sections.Select(s => s.Key), result.Sections!.Select(s => s.Key));
        }
    }

    [Fact]
    public async Task OversizedSpeakerNameFailsBeforeSending()
    {
        var lines = Enumerable.Range(0, 2).Select(i => new TranscriptLine
        {
            Id = i.ToString(), Voice = 1, Src = "Speaker says something"
        }).ToList();
        var calls = 0;
        await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate(lines, "English",
            new Dictionary<int, string> { [1] = new string('x', 25000) }, NoteTemplates.BuiltIn[0], DateTime.UtcNow,
            _ => { calls++; return Task.FromResult("{}"); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PartNotesLongerThanAskedAreUsedAsTheyCame()
    {
        // Issue #4: DeepSeek wrote every part's notes 6600–7500 characters long; refused, the whole
        // notes failed. Now each is used at once, and the merge takes both however long they are.
        var attempts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        var rootCalls = 0;
        var result = await NotesBatch.Generate([new() { Src = string.Concat(Enumerable.Range(0, 12000).Select(i => $"{i:D5}")) }], "English", null,
            NoteTemplates.BuiltIn[0], DateTime.UtcNow, prompt =>
            {
                if (!prompt.Contains("Ordered partial notes (JSON)")) Assert.True(prompt.Length <= NotesBatch.MaxPromptChars);
                attempts.AddOrUpdate(prompt, 1, (_, count) => count + 1);
                return Task.FromResult("{\"summary\":\"" + new string('x', 12500) + prompt.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}");
            }, finalChat: prompt =>
            {
                rootCalls++;
                Assert.True(prompt.Length > NotesBatch.MaxPromptChars);
                Assert.Equal(2, prompt.Split(new string('x', 12500)).Length - 1);
                return Task.FromResult("{\"summary\":\"" + new string('x', 16000) + "\"}");
            });
        Assert.Equal(16000, result.Summary.Length);
        Assert.Equal(1, rootCalls);
        Assert.All(attempts.Values, count => Assert.Equal(1, count));
    }

    private static async Task<string> FailWithHandshakeAsync(
        int call, Func<int> nextFirstCall,
        TaskCompletionSource releaseSecond, TaskCompletionSource secondReturning)
    {
        if (call == 2)
        {
            await releaseSecond.Task.ConfigureAwait(false);
            secondReturning.TrySetResult();
            return "invalid";
        }
        if (nextFirstCall() == 3)
        {
            releaseSecond.TrySetResult();
            await secondReturning.Task.ConfigureAwait(false);
        }
        return "invalid";
    }

    [Fact]
    public async Task FailedLeafStopsOtherWorkerIncludingPendingRetries()
    {
        var calls = 0;
        var firstCalls = 0;
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReturning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Assert.ThrowsAsync<AiException>(() => NotesBatch.Generate([new() { Src = new string('x', 300000) }],
            "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow, _ =>
                FailWithHandshakeAsync(
                    Interlocked.Increment(ref calls),
                    () => Interlocked.Increment(ref firstCalls),
                    releaseSecond,
                    secondReturning)));
        // The failing part's three tries and the other part's one: its retry is never sent.
        Assert.Equal(4, calls);
    }

}

[Collection("AI key store")]
public sealed class NotesBatchIntegrationTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "flora-notes-" + Guid.NewGuid().ToString("N"));
    private readonly string roaming = Paths.Roaming;
    private readonly System.Net.HttpListener listener;
    private readonly AiClient client;
    private readonly List<string> prompts = [];
    private Func<string, string> reply = _ => "{\"summary\":\"Meeting summary\"}";
    private readonly List<DateTime> starts = [];
    private readonly List<int?> tokenLimits = [];
    private int active;
    private int peak;
    private int responseDelay;
    private const string Good = "{\"summary\":\"Meeting summary\",\"todos\":[{\"text\":\"Deliver report\",\"evidence\":[\"L2\"]}]}";

    public NotesBatchIntegrationTests()
    {
        Paths.Roaming = Path.Combine(folder, "keys");
        listener = TestHttpListener.Start(out var prefix, host: "localhost");
        var provider = new AiProvider { Preset = "custom", BaseUrl = prefix + "v1", Model = "test" };
        AIKey.Save(provider.Id, "test-key");
        client = new AiClient { Provider = () => provider };
        client.Refresh();
        _ = Serve();
    }

    private async Task Serve()
    {
        while (listener.IsListening)
        {
            System.Net.HttpListenerContext context;
            try { context = await listener.GetContextAsync(); } catch { return; }
            _ = Respond(context);
        }
    }

    private async Task Respond(System.Net.HttpListenerContext context)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse(await new StreamReader(context.Request.InputStream).ReadToEndAsync())!;
        var prompt = body["messages"]![0]!["content"]!.GetValue<string>();
        var current = Interlocked.Increment(ref active);
        lock (prompts)
        {
            prompts.Add(prompt);
            starts.Add(DateTime.UtcNow);
            tokenLimits.Add(body["max_tokens"]?.GetValue<int>());
            peak = Math.Max(peak, current);
        }
        await Task.Delay(responseDelay);
        var content = reply(prompt);
        var response = System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content }, finish_reason = "stop" } }
        });
        var bytes = System.Text.Encoding.UTF8.GetBytes(response);
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(bytes);
        Interlocked.Decrement(ref active);
        context.Response.Close();
    }

    public void Dispose()
    {
        listener.Stop();
        Paths.Roaming = roaming;
        // SessionStore's delayed writer may still be draining, keep its temporary folder isolated.
    }


    [Fact]
    public async Task CumulativeNotesKeepOmittedFactsAndChecksWithoutAnotherRequest()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Src = "first", T = 1 }, new() { Src = "second", T = 2 }];
        var old = new MeetingNotes
        {
            Covered = 1, Summary = "Prior decisions", Topics = [new() { Title = "Scope", Points = ["First"], PointTimes = [1] }],
            Todos = Enumerable.Range(1, 100).Select(i => new NoteItem { Text = $"task {i}", Done = true, T = 1 }).ToList(),
            Terms = [new() { Name = "Alpha", Heard = ["Alfa"] }]
        };
        session.Notes = old;
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = _ => """
            {"summary":"Updated scope","topics":[{"title":"Scope","points":[{"text":"Second","evidence":["L2"]}]}],
             "todos":["task 1","task 101","task 102","task 103","task 104","task 105"]}
            """;
        await engine.Update(session.Id, false);
        await engine.Update(session.Id, false);
        Assert.Single(prompts);
        Assert.Contains("task 100", prompts[0]);
        var n = session.Notes!;
        Assert.Equal(105, n.Todos.Count);
        Assert.Equal(100, n.Todos.Count(t => t.Done == true));
        Assert.Equal(100, old.Todos.Count);
        Assert.Equal(new[] { "First", "Second" }, Assert.Single(n.Topics).Points);
        Assert.Equal(1, n.Topics[0].PointTime(0));
        Assert.Equal(2, n.Topics[0].PointTime(1));
        Assert.Equal("Alpha", Assert.Single(n.Terms).Name);
        var qa = MeetingQa.BuildSingleContext(session, "all tasks", null, SpeakerDisplayMode.Name);
        Assert.Contains("task 100", qa);
        Assert.Contains("Second", qa);
    }

    [Fact]
    public async Task PartialNotesSurviveSummaryOnlyReduction()
    {
        var lines = new List<TranscriptLine> { new() { Src = "start" + new string('a', 50000) + "finish" } };
        var result = await NotesBatch.Generate(lines, "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow,
            p => Task.FromResult(p.Contains("Ordered partial notes (JSON)") ? """{"summary":"Combined notes"}"""
                : p.Contains("startaaa") ? """{"summary":"First","todos":["early"]}"""
                : """{"summary":"Later","todos":["later"]}"""));
        Assert.Equal(new[] { "early", "later" }, result.Todos.Select(x => x.Text));
    }

    [Fact]
    public void KeepsEveryTermAndFastTopicChanges()
    {
        var terms = Enumerable.Range(1, 45).Select(i => new {name = "Term" + i});
        var n = NotesPrompt.Parse(System.Text.Json.JsonSerializer.Serialize(new { summary = "Report", terms }), [0], 0)!;
        Assert.Equal(45, n.Terms.Count);
        foreach (var final in new[] { false, true })
        {
            var prompt = NotesPrompt.Build(n, [new() {Src = "New topic"}], 0, "English", final);
            Assert.DoesNotContain("at most", prompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("under 2 minutes", prompt);
        }
    }

    [Fact]
    public async Task RevisionsRequireFreshEvidenceAndAreKeptApartFromActiveItems()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "first", Src = "old", T = 1 }, new() { Id = "second", Src = "Use Tuesday. Cancel lunch.", T = 12 }];
        session.Notes = new MeetingNotes { Covered = 1, Summary = "Plan", Todos = [
            new() { Text = "Monday" }, new() { Text = "Lunch", Owner = "A", Due = "Monday" }, new() { Text = "Keep" },
            new() { Text = "Same", Owner = "A" }, new() { Text = "Same", Owner = "B" }] };
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = _ => """
            {"summary":"New plan","todos":[{"text":"Tuesday","evidence":["L2"]},"Lunch"],"revisions":[
            {"section":"todos","kind":"replace","before":"Monday","after":"Tuesday","line":"L2","quote":"Use Tuesday"},
            {"section":"todos","kind":"cancel","before":"Lunch","line":"L2","quote":"Cancel lunch"},
            {"section":"todos","kind":"cancel","before":"Keep","line":"L1","quote":"old"},
            {"section":"todos","kind":"cancel","before":"Same","line":"L2","quote":"Cancel lunch"}]}
            """;
        await engine.Update(session.Id, false);
        Assert.Equal(new[] { "Keep", "Same", "Same", "Tuesday" }, engine.Notes.Todos.Select(t => t.Text));
        var history = engine.Notes.Parts().Single(s => s.Key == NoteRetention.History);
        Assert.Equal(2, history.Items.Count);
        Assert.All(history.Items, i => Assert.Equal(12, i.T));
        store.SaveNow(session.Id);
        var loaded = new SessionStore(Path.Combine(folder, "sessions")).Get(session.Id)!.Notes!;
        Assert.Equal(2, loaded.Parts().Single(s => s.Key == NoteRetention.History).Items.Count);
        Assert.DoesNotContain("Monday", NotesPrompt.Compact(loaded, NoteTemplates.BuiltIn[0]));
        Assert.DoesNotContain("Lunch", NotesPrompt.Compact(loaded, NoteTemplates.BuiltIn[0]));
        session.Lines.Add(new() { Src = "last", T = 15 });
        reply = _ => """{"summary":"End of meeting"}""";
        engine.CompleteAutomatically(session.Id);
        await engine.WaitIdleAsync();
        Assert.Equal(2, session.Notes!.Parts().Single(s => s.Key == NoteRetention.History).Items.Count);
        Assert.Equal(4, session.Notes.Todos.Count);
    }

    [Fact]
    public async Task SameScratchpadAndRepeatedFinishDoNotBillTwice()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Src = "New speech" }];
        session.UserNotes = "Remember this";
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        await engine.Update(session.Id, false);
        await engine.Update(session.Id, false);
        engine.CompleteAutomatically(session.Id);
        await engine.WaitIdleAsync();
        Assert.Single(prompts);
        session.UserNotes = "Actually changed";
        await engine.Update(session.Id, false);
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Actually changed", prompts[1]);
    }

    [Theory]
    [InlineData("L1", false)]
    [InlineData("L2", true)]
    public void RevisionsMatchTheLineIdEvenWhenChannelsHaveTheSameTime(string evidence, bool valid)
    {
        var old = new MeetingNotes { Summary = "Plan", Todos = [
            new() { Text = "Send file", Owner = "A", Due = "Monday", Done = true }] };
        var current = NotesPrompt.Parse($$"""
            {"summary":"Changed","todos":[{"text":"Send file","owner":"A","due":"Tuesday","evidence":["{{evidence}}"]}],
             "revisions":[{"section":"todos","kind":"replace","before":"Send file","after":"Send file","line":"L2","quote":"Move to Tuesday"}]}
            """, [1, 1], 1)!;
        Assert.Equal(valid, NoteRetention.Apply(old, current, [new() { T = 1 }, new() { T = 1, Src = "Move to Tuesday" }], [1]));
        if (valid)
        {
            Assert.True(Assert.Single(current.Todos).Done);
            Assert.Contains("Tuesday", current.Parts().Single(s => s.Key == NoteRetention.History).Items.Single().Text);
            Assert.Contains("\"done\":true", NotesPrompt.Compact(current, NoteTemplates.BuiltIn[0]));
        }
        else Assert.Contains(current.Todos, i => i.Due == "Monday" && i.Done == true);
    }

    [Fact]
    public async Task CrossChunkCancellationOverridesAnEarlierTask()
    {
        var lines = new List<TranscriptLine> { new() { Src = "Book lunch" + new string('a', 15000) },
            new() { Src = "Cancel lunch" + new string('b', 15000), T = 15 } };
        var result = await NotesBatch.Generate(lines, "English", null, NoteTemplates.BuiltIn[0], DateTime.UtcNow,
            p => Task.FromResult(p.Contains("Ordered partial notes (JSON)") ? """{"summary":"No lunch"}"""
                : p.Contains("Book lunch") ? """{"summary":"Lunch","todos":[{"text":"Book lunch","owner":"A","evidence":["L1"]}]}"""
                : """{"summary":"No lunch","revisions":[{"section":"todos","kind":"cancel","before":"Book lunch","line":"L2","quote":"Cancel lunch"}]}"""));
        Assert.Empty(result.Todos);
        Assert.Contains("Book lunch", result.Parts().Single(s => s.Key == NoteRetention.History).Items.Single().Text);
    }

    [Fact]
    public async Task CancellationOnlyReplyRetainsOtherFactsAndRejectsFabricatedQuote()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "one", Src = "Plan" }, new() { Id = "two", Src = "Cancel lunch", T = 13 }];
        session.Notes = new MeetingNotes { Summary = "Plan", Covered = 1, Todos = [new() { Text = "Lunch" }, new() { Text = "Dinner" }] };
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        reply = _ => """{"revisions":[{"section":"todos","kind":"cancel","before":"Lunch","line":"L2","quote":"Cancel lunch"}]}""";
        await engine.Update(session.Id, false);
        Assert.Equal("Dinner", Assert.Single(session.Notes.Todos).Text);
        session.Lines.Add(new() { Id = "three", Src = "Anything else?", T = 20 });
        reply = _ => """{"revisions":[{"section":"todos","kind":"cancel","before":"Dinner","line":"L3","quote":"Cancel dinner"}]}""";
        await engine.Update(session.Id, false);
        Assert.Equal(NotesEngine.State.Failed, engine.Status);
        Assert.Equal(2, session.Notes.Covered);
        Assert.Equal("Dinner", Assert.Single(session.Notes.Todos).Text);
    }

    [Fact]
    public void DenseMeetingRetainsTopicsPointsTermsAndDistinctCommitmentsAcrossUpdates()
    {
        var topics = Enumerable.Range(1, 12).Select(i => new
        {
            title = "Topic " + i, start = i, points = Enumerable.Range(1, 11).Select(j => $"Point {i}.{j}"),
            fishbone = new { question = "Why?", branches = new[] { new { label = "Factor", detail = "Reason" } } }
        });
        var old = NotesPrompt.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = "Overview", topics, conclusions = Enumerable.Range(1, 30).Select(i => $"Decision {i}"),
            terms = new[] { new { name = "App", note = "Mobile", heard = new[] { "Ap" } } }
        }), [0, 12], 0)!;
        for (var i = 0; i < 5; i++)
        {
            var update = NotesPrompt.Parse("""
                {"summary":"Minor updates","topics":[{"title":"Topic 12","points":["Point 12.11","New point"]}],
                 "terms":[{"name":"App","note":"Desktop","heard":["Aap"]}]}
                """, [0, 12], 0)!;
            NoteRetention.Apply(old, update, [], []);
            old = update;
        }
        Assert.Equal(12, old.Topics.Count);
        Assert.Equal(133, old.Topics.Sum(t => t.Points.Count));
        Assert.All(old.Topics, t => Assert.Single(t.Fishbone!.Branches));
        Assert.Equal(30, old.Conclusions.Count);
        Assert.Equal("Mobile / Desktop", Assert.Single(old.Terms).Note);
        Assert.Equal(new[] { "Ap", "Aap" }, old.Terms[0].Heard);
        var prompt = NotesPrompt.Build(old, [new() { Src = "Previously covered" }, new() { Src = "new input" }], 1, "English", false);
        Assert.Contains("Decision 30", prompt);
        Assert.Contains("Point 12.11", prompt);
        Assert.DoesNotContain("Previously covered", prompt);
    }

    [Fact]
    public async Task RealClientOverlapsTwoRequestsWhilePreservingStartGate()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = new string('中', 80000) }];
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        responseDelay = 600;
        reply = _ => Good;
        await engine.Update(session.Id, true);
        Assert.Equal(NotesEngine.State.Idle, engine.Status);
        Assert.Equal(2, peak);
        Assert.True(starts.Count >= 5);
        for (var i = 1; i < starts.Count; i++)
            Assert.True((starts[i] - starts[i - 1]).TotalMilliseconds >= 180);
        // No token limit on notes: at 2000 tokens a 4500-character Chinese reply was cut off mid-JSON
        // and every part failed (issue #4). Do not ask the model to cut content either.
        Assert.All(tokenLimits, n => Assert.Null(n));
        Assert.All(prompts, p => Assert.DoesNotContain("4500 characters", p));
    }

    [Fact]
    public async Task OversizedTemplatePreservesOriginalNotesWithoutRequest()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Src = new string('x', 30000) }];
        var old = new MeetingNotes { Summary = "Original summary" };
        session.Notes = old;
        var engine = new NotesEngine(client, store)
        {
            Language = () => "English",
            Template = _ => new NoteTemplate { Focus = new string('x', 25000) }
        };
        engine.Show(session.Id);
        await engine.Update(session.Id, true);
        Assert.Equal(NotesEngine.State.Failed, engine.Status);
        Assert.Same(old, engine.Notes);
        Assert.Same(old, store.Get(session.Id)!.Notes);
        Assert.Empty(prompts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedChunkKeepsStoredAndShownNotes(bool final)
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = new string('x', 25000) },
            new() { Id = "b", T = 60, Src = "FAIL_THIS_CHUNK" + new string('y', 20000) }];
        var old = new MeetingNotes { Summary = "Original summary", Covered = 0 };
        session.Notes = old;
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = p => p.Contains("FAIL_THIS_CHUNK") ? "invalid" : Good;
        await engine.Update(session.Id, final);
        Assert.Equal(NotesEngine.State.Failed, engine.Status);
        Assert.Same(old, engine.Notes);
        Assert.Same(old, store.Get(session.Id)!.Notes);
        Assert.Equal(0, old.Covered);
    }

    [Fact]
    public async Task MergeFailureKeepsPreviousNotesAfterSuccessfulChunks()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = new string('x', 50000) }];
        var old = new MeetingNotes { Summary = "Original summary" };
        session.Notes = old;
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = p => p.Contains("Ordered partial notes (JSON)") ? "invalid" : Good;
        await engine.Update(session.Id, true);
        Assert.Equal(NotesEngine.State.Failed, engine.Status);
        Assert.Same(old, engine.Notes);
        Assert.Same(old, store.Get(session.Id)!.Notes);
        Assert.Contains(prompts, p => p.Contains("Ordered partial notes (JSON)"));
    }

    [Fact]
    public async Task DisabledMeetingDoesNotSendOnFinishOrSpeakerCorrectionButCanGenerateManually()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var settings = new AppSettings { LiveNotes = true };
        var choice = MeetingUpdates.Defaults.WithNotes(0);
        var session = store.Begin(choice.AutomaticNotes(settings));
        session.Lines = [new() { Id = "a", Src = "private discussion", T = 10 }];
        var engine = new NotesEngine(client, store) { Language = () => "English", Live = () => choice.LiveNotes(settings) };
        reply = _ => Good;
        engine.Begin(session.Id);
        engine.UpdateNow();
        await engine.WaitIdleAsync();
        engine.Finish();
        await engine.WaitIdleAsync();
        Assert.Empty(prompts);
        store.End();
        Assert.True(new SessionStore(Path.Combine(folder, "sessions")).Snapshot(session.Id)!.AutomaticNotesDisabled);
        var next = store.Begin(automaticNotes: true);
        session.Lines[0].Voice = 2;
        engine.CompleteAutomatically(session.Id);
        await engine.WaitIdleAsync();
        Assert.Empty(prompts);
        Assert.False(next.AutomaticNotesDisabled);
        engine.Generate(session.Id);
        await engine.WaitIdleAsync();
        Assert.Single(prompts);
    }

    [Fact]
    public async Task AutoFinishAndLiveUseOnlyPriorNotesAndUncoveredLines()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "old-raw-unique", T = 30 },
            new() { Id = "b", Src = "new-raw-unique", T = 90 }];
        session.Notes = new MeetingNotes { Summary = "Previous summary", Covered = 1 };
        var engine = new NotesEngine(client, store) { Language = () => "English", Live = () => false };
        engine.Begin(session.Id);
        reply = _ => Good;
        await engine.Update(session.Id, false);
        await engine.Update(session.Id, false);
        session.Lines.Add(new() { Id = "c", Src = "final-new-unique", T = 120 });
        engine.Finish();
        await engine.WaitIdleAsync();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("Previous summary", prompts[0]);
        Assert.Contains("new-raw-unique", prompts[0]);
        Assert.Contains("final-new-unique", prompts[1]);
        Assert.DoesNotContain("new-raw-unique", prompts[1]);
        Assert.All(prompts, p => Assert.DoesNotContain("old-raw-unique", p));
        Assert.Equal(3, engine.Notes.Covered);
        Assert.True(engine.Notes.Final);
    }

    [Fact]
    public async Task FinishIncludesMergedSpeechAndLateInsertWithoutReplayingUntouchedLines()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "first phrase", T = 10 },
                         new() { Id = "b", Src = "unchanged raw marker", T = 40 }];
        var engine = new NotesEngine(client, store) { Language = () => "English", Live = () => false };
        engine.Begin(session.Id);
        reply = _ => Good;
        var live = engine.Update(session.Id, false);
        store.Mutate(session.Id, s =>
        {
            s.Lines[0].Src += " continued speech";
            s.Lines.Insert(1, new() { Id = "c", Src = "late microphone", T = 30 });
        });
        await live;
        engine.Finish();
        await engine.WaitIdleAsync();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("continued speech", prompts[1]);
        Assert.Contains("late microphone", prompts[1]);
        Assert.DoesNotContain("unchanged raw marker", prompts[1]);
        Assert.True(engine.Notes.Final);
    }

    [Fact]
    public async Task FinishWithoutMoreSpeechReusesLastGoodNotesAndExportsOnce()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "one sentence", T = 10 }];
        var exported = 0;
        var engine = new NotesEngine(client, store) { Language = () => "English", Live = () => false,
            OnFinalNotes = id => { exported++; return Task.CompletedTask; } };
        engine.Begin(session.Id);
        reply = _ => Good;
        await engine.Update(session.Id, false);
        engine.Finish();
        await engine.WaitIdleAsync();
        Assert.Single(prompts);
        Assert.Equal(1, exported);
        Assert.True(engine.Notes.Final);
        engine.Generate(session.Id);
        await engine.WaitIdleAsync();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("one sentence", prompts[1]);
    }

    [Fact]
    public async Task SpeakerCorrectionIncludesOnlyReassignedLines()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "reassigned sentence", T = 10, Voice = 1 },
            new() { Id = "b", Src = "old sentence", T = 12, Voice = 1 }];
        var engine = new NotesEngine(client, store) { Language = () => "English", Live = () => false };
        engine.Begin(session.Id);
        reply = _ => Good;
        engine.Finish();
        await engine.WaitIdleAsync();
        session.Lines[0].Voice = 2;
        engine.CompleteAutomatically(session.Id);
        await engine.WaitIdleAsync();
        Assert.Equal(2, prompts.Count);
        Assert.Contains("reassigned sentence", prompts[1]);
        Assert.DoesNotContain("old sentence", prompts[1]);
    }

    [Fact]
    public async Task OversizedLiveAccumulationCompactsNotesWithoutReplayingCoveredLines()
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "Earlier decision", T = 300 }, new() { Id = "b", Src = "New decision", T = 900 }];
        session.Notes = new MeetingNotes { Summary = new string('x', 40000), Covered = 1 };
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = _ => Good;
        await engine.Update(session.Id, false);
        Assert.Equal(NotesEngine.State.Idle, engine.Status);
        Assert.All(prompts, p => Assert.True(p.Length <= NotesBatch.MaxPromptChars));
        Assert.All(prompts, p => Assert.DoesNotContain("Earlier decision", p));
        Assert.Contains(prompts, p => p.Contains("Earlier meeting notes"));
        Assert.Contains(prompts, p => p.Contains("New decision"));
        Assert.Equal(900, engine.Notes.Todos[0].T);
        Assert.Equal(2, engine.Notes.Covered);
        Assert.False(engine.Notes.Final);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShortMeetingsKeepOriginalSingleRequest(bool final)
    {
        var store = new SessionStore(Path.Combine(folder, "sessions"));
        var session = store.Begin();
        session.Lines = [new() { Id = "a", Src = "Earlier", T = 30 }, new() { Id = "b", Src = "Later", T = 90 }];
        var old = new MeetingNotes { Summary = "Previous summary", Covered = 1 };
        session.Notes = old;
        var expected = NotesPrompt.Build(final ? new MeetingNotes() : old, session.Lines, final ? 0 : 1,
            "English", final, template: NoteTemplates.BuiltIn[0], meetingStart: session.StartedAt);
        var engine = new NotesEngine(client, store) { Language = () => "English" };
        engine.Show(session.Id);
        reply = _ => Good;
        await engine.Update(session.Id, final);
        Assert.Equal(expected, Assert.Single(prompts));
        Assert.Equal(NotesEngine.State.Idle, engine.Status);
        Assert.Equal(final, engine.Notes.Final);
    }
}
