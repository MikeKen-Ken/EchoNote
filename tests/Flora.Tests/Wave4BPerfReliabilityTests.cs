using Flora.Sync;

namespace Flora.Tests;

public sealed class Wave4BPerfReliabilityTests
{
    [Fact]
    public void SessionStore_GetSummaryAndStreamingSave_PreserveDataWithoutCloningLines()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"flora-w4b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var store = new SessionStore(temp);
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine
            {
                Id = "l0",
                T = 0.5,
                Speaker = "them",
                Src = "   ",
                SrcLang = "zh-CN",
                DstLang = "en",
            }));
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine
            {
                Id = "l1",
                T = 1.0,
                Speaker = "them",
                Src = "你好团队",
                SrcLang = "zh-CN",
                DstLang = "en",
            }));
            store.End();

            var summary = store.GetSummary(s.Id);
            Assert.NotNull(summary);
            Assert.Equal(s.Id, summary!.Id);
            Assert.Equal(2, summary.LineCount);
            Assert.Equal("你好团队", summary.Preview);
            Assert.Contains(store.GetSummaries(), x => x.Id == s.Id);

            // Second SaveNow with identical version should remain readable and valid.
            store.SaveNow(s.Id);
            var rawJson = File.ReadAllText(Path.Combine(store.Folder(s.Id), "session.json"));
            Assert.Contains("你好团队", rawJson);
            Assert.DoesNotContain(@"\u4F60", rawJson, StringComparison.OrdinalIgnoreCase);

            var reloaded = new SessionStore(temp);
            var loaded = reloaded.Get(s.Id);
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Lines.Count);
            Assert.Equal("你好团队", loaded.Lines[1].Src);

            string? deletedId = null;
            reloaded.SessionDeleted += id => deletedId = id;
            reloaded.Delete(s.Id);
            Assert.Equal(s.Id, deletedId);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SyncEngine_MergeSessions_PreservesPrimaryManualEditsWhenSecondaryHasMoreLines()
    {
        var start = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        var primary = new Session
        {
            Id = "20261225-100000-wxyz",
            StartedAt = start,
            EndedAt = start.AddMinutes(5),
            Lines =
            [
                new TranscriptLine { Id = "a", T = 1, Speaker = "them", Voice = 5, Src = "primary edited a", Dst = "主端精修 a", ManualText = true, ManualSpeaker = true, Starred = true, SrcLang = "en", DstLang = "zh-CN" },
            ],
        };
        var secondary = new Session
        {
            Id = "20261225-100000-wxyz",
            StartedAt = start,
            EndedAt = start.AddMinutes(5),
            Lines =
            [
                new TranscriptLine { Id = "a", T = 1, Speaker = "them", Voice = 1, Src = "old a", Dst = "旧译 a", SrcLang = "en", DstLang = "zh-CN" },
                new TranscriptLine { Id = "b", T = 2, Speaker = "them", Voice = 2, Src = "extra line b", SrcLang = "en", DstLang = "zh-CN" },
            ],
        };

        var merged = SyncEngine.MergeSessions(primary, secondary, preferLocal: true);
        Assert.Equal(2, merged.Lines.Count);
        var lineA = merged.Lines.Single(l => l.Id == "a");
        Assert.True(lineA.ManualText);
        Assert.Equal("primary edited a", lineA.Src);
        Assert.Equal("主端精修 a", lineA.Dst);
        Assert.True(lineA.ManualSpeaker);
        Assert.Equal(5, lineA.Voice);
        Assert.True(lineA.Starred);
    }

    [Fact]
    public void SyncEngine_MergeSessions_PreservesPerLineManualEditsFromSecondary()
    {
        var start = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        var local = new Session
        {
            Id = "20261225-100000-abcd",
            StartedAt = start,
            EndedAt = start.AddMinutes(5),
            Lines =
            [
                new TranscriptLine { Id = "a", T = 1, Speaker = "them", Voice = 1, Src = "raw a", Dst = "原译 a", SrcLang = "en", DstLang = "zh-CN" },
                new TranscriptLine { Id = "b", T = 2, Speaker = "them", Voice = 2, Src = "local edited b", ManualText = true, SrcLang = "en", DstLang = "zh-CN" },
            ],
        };
        var remote = new Session
        {
            Id = "20261225-100000-abcd",
            StartedAt = start,
            EndedAt = start.AddMinutes(5),
            Lines =
            [
                new TranscriptLine { Id = "a", T = 1, Speaker = "them", Voice = 3, Src = "remote edited a", Dst = "精修译 a", ManualText = true, ManualSpeaker = true, Starred = true, SrcLang = "en", DstLang = "zh-CN" },
                new TranscriptLine { Id = "b", T = 2, Speaker = "them", Voice = 2, Src = "raw b", SrcLang = "en", DstLang = "zh-CN" },
            ],
        };

        var merged = SyncEngine.MergeSessions(local, remote, preferLocal: true);
        var lineA = merged.Lines.Single(l => l.Id == "a");
        var lineB = merged.Lines.Single(l => l.Id == "b");

        Assert.True(lineA.ManualText);
        Assert.Equal("remote edited a", lineA.Src);
        Assert.Equal("精修译 a", lineA.Dst);
        Assert.True(lineA.ManualSpeaker);
        Assert.Equal(3, lineA.Voice);
        Assert.True(lineA.Starred);

        Assert.True(lineB.ManualText);
        Assert.Equal("local edited b", lineB.Src);
    }

    [Fact]
    public void Wave4B_KeyHooksPresentInCoreAndPlatforms()
    {
        string RepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Flora.sln"))) return dir.FullName;
            throw new DirectoryNotFoundException("Cannot locate repo root");
        }
        var root = RepoRoot();

        var listen = File.ReadAllText(Path.Combine(root, "src", "Flora.Core", "Speech", "ListenEngine.cs"));
        Assert.Contains("RecordPcUtterance(", listen);
        Assert.Contains("TryGetRecentPcText(", listen);

        var mc = File.ReadAllText(Path.Combine(root, "src", "Flora.Core", "MeetingController.cs"));
        Assert.Contains("CancelSessionWork(", mc);
        Assert.Contains("deferredRedos", mc);
        Assert.Contains("delayForRefine", mc);
        Assert.DoesNotContain("while (IsListening) Thread.Sleep(1000);", mc);

        var main = File.ReadAllText(Path.Combine(root, "src", "Flora", "MainWindow.xaml.cs"));
        var recCs = File.ReadAllText(Path.Combine(root, "src", "Flora", "Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("todoBadgeVersion", main);
        Assert.Contains("lastLiveDetailVersion", recCs);

        var rec = File.ReadAllText(Path.Combine(root, "src", "Flora.Android", "UI", "RecordsFragment.cs"));
        Assert.Contains("Model.Store.GetSummary(raw.Id)", rec);
    }
}
