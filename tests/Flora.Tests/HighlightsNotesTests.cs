using Flora.Sync;
using Xunit;

namespace Flora.Tests;

public sealed class HighlightsNotesTests
{
    [Fact]
    public void NotesPrompt_MarksStarredLinesAndIncludesUserNotes()
    {
        var lines = new List<TranscriptLine>
        {
            new() { Id = "l1", T = 10, Src = "We will launch on Friday.", Starred = true },
            new() { Id = "l2", T = 25, Src = "Budget is 50k." },
        };

        var prompt = NotesPrompt.Build(
            new MeetingNotes(),
            lines,
            from: 0,
            language: "Simplified Chinese",
            final: true,
            userNotes: "重点确认周五上线前是否需要灰度发布");

        Assert.Contains("[L1 ★ 00:10", prompt);
        Assert.Contains("marked with ★", prompt);
        Assert.Contains("重点确认周五上线前是否需要灰度发布", prompt);
    }

    [Fact]
    public void SessionStore_PersistsStarToggleAndUserNotes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flora-p02-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x => x.Lines.Add(new TranscriptLine { Id = "a", T = 1, Src = "Important decision" }));
            store.End();

            Assert.True(store.ToggleLineStar(s.Id, "a"));
            store.SetUserNotes(s.Id, "  Follow up with Alice tomorrow  ");

            var reloaded = new SessionStore(dir);
            var loaded = reloaded.Snapshot(s.Id);
            Assert.NotNull(loaded);
            Assert.True(loaded!.Lines[0].Starred);
            Assert.Equal("Follow up with Alice tomorrow", loaded.UserNotes);

            var md = TranscriptExport.Markdown(loaded);
            Assert.Contains("## 我的笔记", md);
            Assert.Contains("Follow up with Alice tomorrow", md);
            Assert.Contains("★ **", md);

            Assert.False(store.ToggleLineStar(s.Id, "a"));
            Assert.Null(store.Snapshot(s.Id)!.Lines[0].Starred);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SyncMerge_PreservesUserNotesAndStarredHighlights()
    {
        var local = new Session
        {
            Id = "m1",
            StartedAt = DateTime.UtcNow,
            EndedAt = DateTime.UtcNow,
            Lines = [new TranscriptLine { Id = "1", T = 1, Src = "A" }, new TranscriptLine { Id = "2", T = 2, Src = "B", Starred = true }],
        };
        var remote = new Session
        {
            Id = "m1",
            StartedAt = local.StartedAt,
            EndedAt = local.EndedAt,
            UserNotes = "Remote personal note",
            Lines = [new TranscriptLine { Id = "1", T = 1, Src = "A", Starred = true }, new TranscriptLine { Id = "2", T = 2, Src = "B" }],
        };

        var merged = SyncEngine.MergeSessions(local, remote, preferLocal: true);

        Assert.Equal("Remote personal note", merged.UserNotes);
        Assert.True(merged.Lines[0].Starred);
        Assert.True(merged.Lines[1].Starred);
    }
}
