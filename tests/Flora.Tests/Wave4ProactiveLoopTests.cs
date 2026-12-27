using System.Net;
using System.Text;
using Flora.Search;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave4ProactiveLoopTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), $"flora-w4-proactive-{Guid.NewGuid():N}");
    private readonly string sessionsDir;
    private readonly string profileDir;

    public Wave4ProactiveLoopTests()
    {
        sessionsDir = Path.Combine(tempRoot, "Sessions");
        profileDir = Path.Combine(tempRoot, "profile");
        Directory.CreateDirectory(sessionsDir);
        Directory.CreateDirectory(profileDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
        catch { }
    }

    private sealed class CountingFailHttpHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public List<string> Payloads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (request.Content != null)
                Payloads.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"{\"focus\":\"ok\",\"reply\":\"ok\"}"}}]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TestProactiveAppModel : AppModelBase
    {
        public bool MockIsListening { get; set; }
        public string? MockLiveSessionId { get; set; }

        public TestProactiveAppModel(AppModelOptions options) : base(options) { }
        public override bool IsListening => MockIsListening || base.IsListening;
        public override string? LiveSessionId => MockLiveSessionId ?? base.LiveSessionId;
        public override void Ui(Action action) => action();
        public void InvokeBeginCoach(string? resumeId = null) => BeginCoach(resumeId);
        public void InvokeEndCoach() => EndCoach();
        public void InvokeSyncCoach() => SyncCoach();
        public void InvokeRaiseLineChanged(string lineId) => RaiseLineChanged(lineId);
        public void InvokeOnMeetingEnded(string sessionId) => OnMeetingEnded(sessionId);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flora.sln")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate Flora.sln.");
    }

    private static Session CreateEndedSession(
        SessionStore store,
        string title,
        string? groupId,
        string[] lines,
        string? userNotes = null,
        MeetingNotes? notes = null)
    {
        var s = store.Begin();
        store.Mutate(s.Id, x =>
        {
            x.Title = title;
            x.Renamed = true;
            x.UserNotes = userNotes;
            for (var i = 0; i < lines.Length; i++)
            {
                x.Lines.Add(new TranscriptLine
                {
                    Id = $"{s.Id}-L{i}",
                    T = (i + 1) * 10.0,
                    Speaker = i % 2 == 0 ? "them" : "me",
                    Src = lines[i],
                });
            }
            if (notes != null) x.Notes = notes;
        });
        store.End();
        if (!string.IsNullOrEmpty(groupId))
            store.MoveToGroup(s.Id, groupId);
        return store.Snapshot(s.Id)!;
    }

    [Fact]
    public async Task PreMeetingRecall_IsZeroEgress_GroupScoped_StripsCustomerAndUserNotes_AndFailClosedForLiveCoach()
    {
        var store = new SessionStore(sessionsDir);
        var memory = new ProjectMemory(profileDir);
        var book = new ResearchBook(profileDir);
        var handler = new CountingFailHttpHandler();
        using var http = new HttpClient(handler);
        var ai = new AiClient(http);

        var groupA = store.CreateGroup("Alpha 项目");
        var groupB = store.CreateGroup("Beta 保密客户");

        CreateEndedSession(
            store,
            "Alpha 网关预算评审",
            groupA.Id,
            ["Alpha 网关一期预算上限 50万，3月15日交付"],
            userNotes: "INTERNAL-USER-NOTE-ALPHA-SECRET",
            notes: new MeetingNotes
            {
                Summary = "Alpha 网关预算评审总结",
                Todos = [new NoteItem { Text = "完成 Alpha 压测脚本", Owner = "Alice", Due = "3月12日" }],
            });

        CreateEndedSession(
            store,
            "Beta 跨组机密会议",
            groupB.Id,
            ["Beta 预算 999万 仅限 Beta 组可见"],
            userNotes: "INTERNAL-USER-NOTE-BETA-SECRET",
            notes: new MeetingNotes
            {
                Summary = "Beta 核心机密纪要",
                Todos = [new NoteItem { Text = "Beta 独立待办", Owner = "Bob" }],
            });

        memory.Save(groupA.Id, MemoryKind.Constraint, "Alpha 网关必须离线部署", "Alpha 架构会", customer: "SecretClientA");
        memory.Save(groupB.Id, MemoryKind.Constraint, "Beta 必须云端多活部署", "Beta 架构会", customer: "SecretClientB");

        var settings = new AppSettings
        {
            AutoCoachCumulative = true,
            AutoCoachTarget = "mock-target",
            Providers = [new AiProvider { Id = "p1", Name = "Mock", BaseUrl = "https://127.0.0.1:9/v1", Model = "mock-model" }],
            ActiveProviderId = "p1",
        };

        var model = new TestProactiveAppModel(new AppModelOptions
        {
            Settings = settings,
            Store = store,
            Ai = ai,
            Models = new ModelStore(Path.Combine(tempRoot, "models")),
            Glossary = new Glossary(Path.Combine(profileDir, "glossary.json")),
            Voices = new VoiceLibrary(Path.Combine(profileDir, "voices.json")),
            MyTemplates = [],
            ProfileDir = profileDir,
        });

        try
        {
            // 1. Unselected or unknown group returns 0 candidates (fail-closed)
            Assert.Empty(await model.LoadPreMeetingCandidatesAsync(null, "预算"));
            Assert.Empty(await model.LoadPreMeetingCandidatesAsync("nonexistent-group", "网关"));
            Assert.Equal(0, handler.CallCount);

            // 2. Group A query returns ONLY Group A items; strips Customer & excludes UserNotes; 0 HTTP calls
            var candidates = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "网关 离线 预算 压测");
            Assert.NotEmpty(candidates);
            Assert.Equal(0, handler.CallCount);
            Assert.All(candidates, c =>
            {
                Assert.Equal(groupA.Id, c.GroupId);
                Assert.DoesNotContain("Beta", c.Title);
                Assert.DoesNotContain("Beta", c.Snippet);
                Assert.DoesNotContain("999万", c.Snippet);
                Assert.DoesNotContain("SecretClientA", c.Snippet);
                Assert.DoesNotContain("SecretClientA", c.SourceLabel);
                Assert.DoesNotContain("SecretClientB", c.Snippet);
                Assert.DoesNotContain("INTERNAL-USER-NOTE", c.Snippet);
                if (c.MemoryNote != null)
                    Assert.Equal("", c.MemoryNote.Customer);
            });

            // 3. Searching for Group B keywords while scoped to Group A returns 0 cross-group results
            var crossGroupAttempt = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "Beta 保密客户 云端多活");
            Assert.Empty(crossGroupAttempt);

            // Reload Group A candidates and verify LiveCoach receives 0 candidates until explicit confirmation
            candidates = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "网关 离线 压测");
            Assert.NotEmpty(candidates);
            Assert.Empty(model.ConfirmedPreMeetingCandidates);

            var liveS1 = store.Begin();
            store.MoveToGroup(liveS1.Id, groupA.Id);
            model.MockIsListening = true;
            model.MockLiveSessionId = liveS1.Id;
            model.InvokeBeginCoach();
            model.LiveCoach.Context(liveS1.Id, isPaused: false, targetId: "mock-target", display: "Mock", invalidKey: false);
            model.LiveCoach.Enable();
            Assert.Equal(0, model.LiveCoach.View.ContextCount);
            Assert.Equal(0, handler.CallCount);
            model.LiveCoach.Disable();
            store.End();

            // 4. Reload candidates for next meeting, explicitly check ONE candidate and confirm -> injected into LiveCoach stable prefix without Customer
            candidates = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "网关 离线 压测");
            var memCandidate = candidates.First(c => c.Kind == RecallCandidateKind.Memory);
            var approved = model.ConfirmPreMeetingCandidates(groupA.Id, [memCandidate.Id]);
            Assert.Single(approved);
            Assert.Equal("", approved[0].Customer);

            var liveS2 = store.Begin();
            store.MoveToGroup(liveS2.Id, groupA.Id);
            model.MockLiveSessionId = liveS2.Id;
            model.InvokeBeginCoach();
            model.LiveCoach.Context(liveS2.Id, isPaused: false, targetId: "mock-target", display: "Mock", invalidKey: false);
            model.LiveCoach.Enable(approved);
            Assert.True(model.LiveCoach.View.Enabled);
            Assert.Equal(1, model.LiveCoach.View.ContextCount);

            var prompt = ProjectContext.ForPrompt(approved);
            Assert.Contains("Alpha 网关必须离线部署", prompt);
            Assert.DoesNotContain("SecretClientA", prompt);
            Assert.Equal(0, handler.CallCount);
            store.End();
        }
        finally
        {
            model.ShutdownBase();
        }
    }

    [Fact]
    public void ConsistencyRadar_DetectsAuthorizedScopeConflictsLocally_WithZeroCloudEgressAndZeroCrossGroupLeakage()
    {
        var store = new SessionStore(sessionsDir);
        var memory = new ProjectMemory(profileDir);

        var groupA = store.CreateGroup("支付核心");
        var groupB = store.CreateGroup("保密竞品项目");

        var priorA = CreateEndedSession(
            store,
            "支付架构定稿会",
            groupA.Id,
            [
                "支付网关一期预算上限 50万，不能超支。",
                "一期交付上线日期定在 3月15日，延迟不超过 30s。",
            ],
            userNotes: "个人私有备注：如果真加钱到 99万 也行");

        var priorB = CreateEndedSession(
            store,
            "保密竞品项目会议",
            groupB.Id,
            ["竞品网关预算 800万，交付日期 12月30日，必须全量云端联网。"]);

        var memA = memory.Save(groupA.Id, MemoryKind.Constraint, "支付网关必须保持纯离线部署，禁止连外网。", "安全评审", customer: "机密客户");
        var memB = memory.Save(groupB.Id, MemoryKind.Constraint, "竞品必须走公有云端调度。", "竞品会", customer: "客户B");

        var radar = new ConsistencyRadar();
        var raised = new List<RadarAlert>();
        radar.AlertRaised += a => raised.Add(a);

        // Fail-closed: empty scope produces 0 alerts
        radar.ConfigureScope(null, [], [priorA, priorB]);
        Assert.Empty(radar.EvaluateLine(new TranscriptLine { Id = "empty-1", T = 10, Src = "支付网关预算调整到 80万" }));

        // Scoped to Group A (even if caller accidentally passes priorB & memB, radar filters strictly to Group A)
        radar.ConfigureScope(
            groupA.Id,
            [memA, memB],
            [priorA, priorB],
            sessionGroupLookup: store.GroupOf);

        // 1. Numeric / budget conflict within Group A
        var budgetAlerts = radar.EvaluateLine(new TranscriptLine
        {
            Id = "a-l1",
            T = 15.0,
            Speaker = "them",
            Src = "这次支付网关一期预算我们报 80万",
        });
        Assert.NotEmpty(budgetAlerts);
        Assert.Contains(budgetAlerts, a =>
            a.PriorSessionId == priorA.Id &&
            a.PriorSessionTitle == "支付架构定稿会" &&
            a.PriorAt == 10.0 &&
            a.CurrentAt == 15.0 &&
            a.CurrentQuote.Contains("80万") &&
            a.PriorQuote.Contains("50万") &&
            !string.IsNullOrWhiteSpace(a.ConflictReason));

        // 2. Date / deadline conflict within Group A
        var dateAlerts = radar.EvaluateLine(new TranscriptLine
        {
            Id = "a-l2",
            T = 32.0,
            Speaker = "them",
            Src = "支付网关一期交付上线日期推迟到 4月1日",
        });
        Assert.NotEmpty(dateAlerts);
        Assert.Contains(dateAlerts, a =>
            a.PriorSessionId == priorA.Id &&
            a.CurrentQuote.Contains("4月1日") &&
            a.PriorQuote.Contains("3月15日"));

        // 3. Constraint / polarity conflict against approved ProjectMemory in Group A
        var constraintAlerts = radar.EvaluateLine(new TranscriptLine
        {
            Id = "a-l3",
            T = 48.0,
            Speaker = "them",
            Src = "支付网关需要允许直接联网走云端接口",
        });
        Assert.NotEmpty(constraintAlerts);
        Assert.Contains(constraintAlerts, a =>
            a.PriorSessionId == $"memory:{memA.Id}" &&
            a.PriorAt == null &&
            a.PriorQuote.Contains("离线部署"));

        // 4. Cross-group statement mentioning Group B numbers must NOT match Group B's 800万 or 12月30日
        var crossAlerts = radar.EvaluateLine(new TranscriptLine
        {
            Id = "a-l4",
            T = 60.0,
            Speaker = "them",
            Src = "竞品网关预算 200万 准备 11月1日 发布",
        });
        Assert.DoesNotContain(crossAlerts, a => a.PriorSessionId == priorB.Id || a.PriorSessionId == $"memory:{memB.Id}");

        // 5. UserNotes from priorA (99万) must NEVER be matched
        Assert.DoesNotContain(raised, a => a.PriorQuote.Contains("个人私有备注") || a.PriorQuote.Contains("99万"));
    }

    [Fact]
    public void PostMeetingBundle_IsFailClosedBeforeConfirm_AndCommitsOnlySelectedItems()
    {
        var store = new SessionStore(sessionsDir);
        var glossary = new Glossary(Path.Combine(profileDir, "glossary.json"));
        var memory = new ProjectMemory(profileDir);
        var access = new MeetingAccess(profileDir);
        var book = new ResearchBook(profileDir);

        var group = store.CreateGroup("订单中心");
        var session = CreateEndedSession(
            store,
            "订单重构评审",
            group.Id,
            [
                "我这边周五前完成 Saga 补偿接口压测。",
                "好的，另外确认幂等键必须全局唯一。",
            ],
            userNotes: "SECRET-USER-NOTES-DO-NOT-EXPORT",
            notes: new MeetingNotes
            {
                Summary = "确认订单重构方案与压测排期",
                Conclusions =
                [
                    new NoteItem { Text = "幂等键必须全局唯一且落盘保留 7 天", T = 20.0 },
                    new NoteItem { Text = "核心状态机采用 Saga 补偿模式", T = 30.0 },
                ],
                Todos =
                [
                    new NoteItem { Text = "完成 Saga 压测报告", Owner = "Alice", Due = "周五", T = 10.0 },
                    new NoteItem { Text = "补充异常回滚单测", Owner = "Bob", Due = "下周一", T = 15.0 },
                ],
                Terms =
                [
                    new NoteTerm { Name = "Saga", Note = "分布式事务补偿模式", Heard = ["萨嘎", "沙嘎"] },
                    new NoteTerm { Name = "IdempotencyKey", Note = "幂等键", Heard = ["幂等建"] },
                ],
            });

        // 1. Build bundle: must NOT mutate any target store before explicit user confirm
        var bundle = PostMeetingBundle.Build(store, session, glossary, memory, access, book);
        Assert.True(bundle.Todos.Count >= 2);
        Assert.Equal(2, bundle.Terms.Count);
        Assert.Equal(2, bundle.Memories.Count);
        Assert.True(bundle.CanAuthorizeMcp);
        Assert.False(bundle.AlreadyAuthorizedMcp);
        Assert.Contains(session.Id, bundle.IdeMcpPrompt);
        Assert.Contains("get_dev_spec", bundle.IdeMcpPrompt);
        Assert.DoesNotContain("SECRET-USER-NOTES-DO-NOT-EXPORT", bundle.IdeMcpPrompt);

        // Assert zero disk/store mutations before confirm
        Assert.Empty(book.Read().Actions);
        Assert.Empty(glossary.Terms);
        Assert.Empty(memory.Read(group.Id));
        Assert.Empty(access.Allowed());

        // 2. Confirm only 1 todo, 1 term, 1 memory, and authorize MCP
        var selectedTodo = bundle.Todos.First(t => t.Text.Contains("压测报告"));
        var selectedTerm = bundle.Terms.First(t => t.Name == "Saga");
        var selectedMem = bundle.Memories.First(m => m.Text.Contains("幂等键"));

        var result = PostMeetingBundle.Confirm(
            bundle,
            new PostMeetingConfirmSelection(
                SelectedTodoIds: new HashSet<string> { selectedTodo.Id },
                SelectedTermIds: new HashSet<string> { selectedTerm.Id },
                SelectedMemoryIds: new HashSet<string> { selectedMem.Id },
                AuthorizeMcp: true,
                TargetGroupId: group.Id),
            store,
            glossary,
            memory,
            access,
            book);

        Assert.Equal(1, result.AddedTodos);
        Assert.Equal(1, result.AddedTerms);
        Assert.Equal(1, result.AddedMemories);
        Assert.True(result.AuthorizedMcp);

        // Verify only selected items landed in target stores
        var confirmedActions = book.Read().Actions;
        Assert.Single(confirmedActions);
        Assert.Equal("完成 Saga 压测报告", confirmedActions[0].Title);
        var unifiedTodos = TodoCenter.CollectUnified(store, book);
        Assert.Contains(unifiedTodos, t => t.SourceKind == TodoSourceKind.ConfirmedCommitment && t.Text == "完成 Saga 压测报告");

        Assert.Single(glossary.Terms);
        Assert.Equal("Saga", glossary.Terms[0].Text);

        var savedMemories = memory.Read(group.Id);
        Assert.Single(savedMemories);
        Assert.Equal(MemoryKind.Constraint, savedMemories[0].Kind);
        Assert.Equal("", savedMemories[0].Customer);

        Assert.Equal([session.Id], access.Allowed());
    }

    [Fact]
    public void TierAPrivacyWiring_ExistsAcrossWindowsAndMacProactiveSurfaces()
    {
        var root = RepoRoot();

        // Windows: RecordsLiveViewModel + MainWindow + LiveMeetingPanel proactive privacy hooks
        var vmCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "ViewModels", "RecordsLiveViewModel.cs"));
        Assert.Contains("PreMeetingMemoryCardVisible", vmCs);
        Assert.Contains("ConsistencyRadarVisible", vmCs);
        Assert.Contains("|| preMeetingMemoryCardVisible", vmCs);
        Assert.Contains("|| consistencyRadarVisible", vmCs);

        var mainCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "MainWindow.xaml.cs"));
        Assert.Contains("IsPrivacySensitiveView", mainCs);
        Assert.Contains("nameof(RecordsLiveViewModel.PreMeetingMemoryCardVisible)", mainCs);
        Assert.Contains("nameof(RecordsLiveViewModel.ConsistencyRadarVisible)", mainCs);
        Assert.Contains("RefreshCapture();", mainCs);

        var notesProactiveCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.Proactive.cs"));
        Assert.Contains("PreMeetingMemoryCardVisible = readyCardVisible", notesProactiveCs);
        Assert.Contains("ConsistencyRadarVisible = radarVisible", notesProactiveCs);
        Assert.Contains("ApplyCapturable();", notesProactiveCs);
        Assert.Contains("host.RefreshCapture();", notesProactiveCs);

        var notesCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.xaml.cs"));
        Assert.Contains("PreMeetingCard.ConfirmedNotes", notesCs);

        // macOS: LivePanel inherits FloatingWindow and calls ApplyCapturable() synchronously when proactive cards toggle
        var macLiveCoachCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.Coach.cs"));
        Assert.Contains("ApplyCapturable();", macLiveCoachCs);
        Assert.Contains("Model.ConfirmPreMeetingCandidates", macLiveCoachCs);
        Assert.Contains("confirmedPreMeetingNotes", macLiveCoachCs);

        var macLiveAxaml = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.axaml"));
        Assert.Contains("x:Name=\"PreMeetingCard\"", macLiveAxaml);
        Assert.Contains("x:Name=\"LiveRadarCard\"", macLiveAxaml);
        Assert.Contains("x:Name=\"LiveCloseoutHost\"", macLiveAxaml);

        var macRecordsProactive = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "RecordsWindow.Proactive.cs"));
        Assert.Contains("BuildMacCloseoutCard", macRecordsProactive);
        Assert.Contains("ConfirmPostMeetingBundle", macRecordsProactive);
    }

    [Fact]
    public async Task ConfirmedVirtualTodoAndSessionCandidates_PassContextValidation_AndNeverLeakAcrossEntriesOrMeetings()
    {
        var store = new SessionStore(sessionsDir);
        var memory = new ProjectMemory(profileDir);
        var handler = new CountingFailHttpHandler();
        using var http = new HttpClient(handler);
        var ai = new AiClient(http);

        var groupA = store.CreateGroup("Alpha 组");
        CreateEndedSession(
            store,
            "Alpha 需求讨论",
            groupA.Id,
            ["Alpha 接口必须本周交付"],
            notes: new MeetingNotes
            {
                Summary = "Alpha 核心架构纪要",
                Todos = [new NoteItem { Text = "提交 Alpha 接口文档", Owner = "Alice", Due = "周五" }],
            });
        memory.Save(groupA.Id, MemoryKind.Decision, "Alpha 服务采用 gRPC", "Alpha 评审");

        var provider = new AiProvider
        {
            Id = $"w4p-{Guid.NewGuid():N}",
            Preset = "openai",
            Name = "Mock",
            BaseUrl = "https://127.0.0.1:9/v1",
            Model = "mock-model",
        };
        var settings = new AppSettings
        {
            AutoCoachCumulative = true,
            AutoCoachTarget = AiClient.TargetId(provider),
            Providers = [provider],
            ActiveProviderId = provider.Id,
        };

        var model = new TestProactiveAppModel(new AppModelOptions
        {
            Settings = settings,
            Store = store,
            Ai = ai,
            Models = new ModelStore(Path.Combine(tempRoot, "models")),
            Glossary = new Glossary(Path.Combine(profileDir, "glossary.json")),
            Voices = new VoiceLibrary(Path.Combine(profileDir, "voices.json")),
            MyTemplates = [],
            ProfileDir = profileDir,
        });

        try
        {
            AIKey.Save(provider.Id, "sk-test-w4p");
            model.Ai.Refresh();

            // 1. User confirms Group A virtual Todo/Session + Memory candidates in ReadyPanel
            var cands = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "Alpha 接口 gRPC");
            Assert.Contains(cands, c => c.Kind is RecallCandidateKind.Todo or RecallCandidateKind.Session);
            var approved = model.ConfirmPreMeetingCandidates(groupA.Id, cands.Select(c => c.Id));
            Assert.True(approved.Length >= 2);
            Assert.True(model.IsCurrentCoachContext(approved));

            // 2. If user abandons ReadyPanel and starts an unrelated meeting via MainWindow/Tray/MenuBar
            //    (BeginCoach without ArmPreMeetingLaunch), stale Group A confirmed recall MUST NOT leak!
            var stray = store.Begin();
            model.MockIsListening = true;
            model.MockLiveSessionId = stray.Id;
            model.InvokeBeginCoach(resumeId: null);
            model.InvokeSyncCoach();
            Assert.Equal(0, model.LiveCoach.View.ContextCount);
            Assert.Equal(0, model.ConsistencyRadar.ScopeFactCount);
            Assert.Empty(model.ConfirmedPreMeetingCandidates);
            model.InvokeEndCoach();
            model.MockIsListening = false;
            store.End();

            // 3. Re-confirm Group A and arm ReadyPanel launch -> Meeting 1 receives confirmed virtual+memory notes
            cands = await model.LoadPreMeetingCandidatesAsync(groupA.Id, "Alpha 接口 gRPC");
            approved = model.ConfirmPreMeetingCandidates(groupA.Id, cands.Select(c => c.Id));
            Assert.True(model.IsCurrentCoachContext(approved));

            var m1 = store.Begin();
            store.MoveToGroup(m1.Id, groupA.Id);
            model.ArmPreMeetingLaunch(groupA.Id, approved);
            model.MockIsListening = true;
            model.MockLiveSessionId = m1.Id;
            model.InvokeBeginCoach(resumeId: null);
            model.InvokeSyncCoach();
            Assert.True(model.LiveCoach.View.Enabled);
            Assert.Equal(approved.Length, model.LiveCoach.View.ContextCount);
            Assert.True(model.ConsistencyRadar.ScopeFactCount > 0);
            Assert.True(model.IsCurrentCoachContext(approved));

            // Manual EnableCoach path (AutoCoachCumulative = false) also accepts confirmed virtual Todo/Session notes
            model.Settings.AutoCoachCumulative = false;
            model.DisableCoach();
            model.EnableCoach(room: false, background: approved);
            Assert.True(model.LiveCoach.View.Enabled);
            Assert.Equal(approved.Length, model.LiveCoach.View.ContextCount);
            model.Settings.AutoCoachCumulative = true;

            // Meeting 1 ends -> EndCoach clears scope & virtual whitelist
            model.InvokeEndCoach();
            model.MockIsListening = false;
            store.End();

            // 4. Meeting 2 starts without new confirmation -> 0 leakage into LiveCoach or ConsistencyRadar
            var m2 = store.Begin();
            model.MockIsListening = true;
            model.MockLiveSessionId = m2.Id;
            model.InvokeBeginCoach(resumeId: null);
            model.InvokeSyncCoach();
            Assert.Equal(0, model.LiveCoach.View.ContextCount);
            Assert.Equal(0, model.ConsistencyRadar.ScopeFactCount);
            model.InvokeEndCoach();
            model.MockIsListening = false;
            store.End();

            // 5. Verify Windows & Mac UI lifecycle hooks preserve post-start SetBackground and reset across meetings
            var root = RepoRoot();
            var winNotesCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.xaml.cs"));
            var toggleIdx = winNotesCs.IndexOf("await ((App)Application.Current).ToggleListening();", StringComparison.Ordinal);
            var setBgAfterIdx = winNotesCs.IndexOf("SetBackground(bgNotes);", toggleIdx, StringComparison.Ordinal);
            Assert.True(toggleIdx > 0 && setBgAfterIdx > toggleIdx);

            var winCoachCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "NotesWindow.Coach.cs"));
            Assert.Contains("model.IsCurrentCoachContext(notes)", winCoachCs);

            var macLiveCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.axaml.cs"));
            Assert.Contains("OnLiveSessionTransitioned(sessionId);", macLiveCs);
            Assert.Contains("ResetPreMeetingStateOnStop();", macLiveCs);

            var macCoachCs = File.ReadAllText(Path.Combine(root, "src", "Flora.Mac", "LivePanel.Coach.cs"));
            Assert.Contains("confirmedForSessionId != Model.LiveSessionId", macCoachCs);
            Assert.Contains("Model.ArmPreMeetingLaunch(", macCoachCs);
        }
        finally
        {
            AIKey.Remove(provider.Id);
            model.ShutdownBase();
        }
    }
}
