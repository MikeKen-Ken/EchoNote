using System.Text.Json;

namespace Flora.Tests;

public sealed class CoachFollowupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("followup-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static Session Seed(SessionStore store, string title, int offset = 0)
    {
        var session = store.Begin();
        store.Mutate(session.Id, s =>
        {
            s.StartedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(offset);
            s.Title = title;
            s.Lines.Add(new() { Id = "a", T = 8, End = 10, Src = "周五交付" });
        });
        store.End();
        store.SaveNow(session.Id);
        return session;
    }

    private static CoachBrief Sample(string focus = "交付") => new(focus, "", "", "请确认", "", "周五交付", 8)
    {
        Source = new("a", 8, false, false, null, "周五交付", 10, 0)
    };

    [Fact]
    public void AnchorsUseIdentityAndLegacyQuotesNeverGuessBetweenSpeakers()
    {
        var session = new Session { Lines = [ new() { Id = "other", T = 8, Src = "周五交付" },
            new() { Id = "a", T = 8, Src = "周五交付报告。" } ] };
        var entry = CoachEntry.From(Sample());
        Assert.Equal("a", entry.Resolve(session)?.Id);
        var old = entry with { LineId = null };
        Assert.Null(old.Resolve(session));
        session.Lines[0].T = 8.1;
        Assert.Equal("a", old.Resolve(session)?.Id);
        session.Lines[1].Src = "周四交付报告。";
        Assert.Null(old.Resolve(session));
        Assert.Equal("a", entry.Resolve(session)?.Id);
        session.Lines[0].T = 8;
        session.Lines.RemoveAt(1);
        Assert.Null(entry.Resolve(session));
    }

    [Fact]
    public void FavoritesStayLocalIsolatedAndIdempotentAcrossNavigationReopenUndoAndSync()
    {
        var store = new SessionStore(root);
        var a = Seed(store, "A");
        var b = Seed(store, "B", 20);
        foreach (var s in new[] { a, b }) store.RecordCoach(s.Id, Sample());
        var key = store.GetCoachHistory(a.Id).Entries.Single().Id;
        Assert.True(store.SetCoachFavorite(a.Id, key, true));
        Assert.True(store.SetCoachFavorite(a.Id, key, true));
        Assert.False(store.SetCoachFavorite(b.Id, key, true));
        Assert.Empty(store.GetCoachHistory(b.Id).Favorites);
        Assert.Equal(key, store.GetCoachHistory(a.Id).Favorites.Single());
        Assert.DoesNotContain(key, File.ReadAllText(Path.Combine(store.Folder(a.Id), "session.json")));
        Assert.True(store.UpsertSynced(a));
        var fresh = new SessionStore(root);
        Assert.Equal(key, fresh.GetCoachHistory(a.Id).Favorites.Single());
        Assert.True(fresh.SetCoachFavorite(a.Id, key, false));
        Assert.Empty(new SessionStore(root).GetCoachHistory(a.Id).Favorites);
        fresh.Delete(a.Id);
        Assert.False(fresh.SetCoachFavorite(a.Id, key, true));
        Assert.False(Directory.Exists(fresh.Folder(a.Id)));
    }

    [Fact]
    public void LegacyLinesKeepStableIdsAndFailedFavoriteDoesNotLie()
    {
        var store = new SessionStore(root);
        var s = Seed(store, "A");
        var path = store.Folder(s.Id);
        var line = JsonSerializer.Serialize(new { at = 8, quote = "周五交付", focus = "交付", reply = "请确认" });
        File.WriteAllText(Path.Combine(path, "coach-history.jsonl"), line);
        var key = store.GetCoachHistory(s.Id).Entries.Single().Id;
        Assert.False(string.IsNullOrWhiteSpace(key));
        var conflict = Directory.CreateDirectory(Path.Combine(path, "coach-favorites.json"));
        Assert.False(store.SetCoachFavorite(s.Id, key, true));
        Assert.Empty(store.GetCoachHistory(s.Id).Favorites);
        conflict.Delete();
        Assert.True(store.SetCoachFavorite(s.Id, key, true));
        store.RecordCoach(s.Id, Sample("另一条"));
        Assert.Equal(key, new SessionStore(root).GetCoachHistory(s.Id).Favorites.Single());
    }

    [Fact]
    public void LockedFavoritesOnFirstReadRecoverInPlaceWithoutOverwritingStoredStars()
    {
        var store = new SessionStore(root);
        var s = Seed(store, "A");
        store.RecordCoach(s.Id, Sample());
        store.RecordCoach(s.Id, Sample("后续"));
        var keys = store.GetCoachHistory(s.Id).Entries.Select(e => e.Id).ToArray();
        Assert.True(store.SetCoachFavorite(s.Id, keys[0], true));
        var reopen = new SessionStore(root);
        var path = Path.Combine(store.Folder(s.Id), "coach-favorites.json");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(reopen.GetCoachHistory(s.Id).Partial);
            Assert.False(reopen.SetCoachFavorite(s.Id, keys[1], true));
        }
        reopen.RetryCoachHistory(s.Id);
        Assert.False(reopen.GetCoachHistory(s.Id).Partial);
        Assert.Equal(keys[0], reopen.GetCoachHistory(s.Id).Favorites.Single());
        Assert.True(reopen.SetCoachFavorite(s.Id, keys[1], true));
        Assert.True(new SessionStore(root).GetCoachHistory(s.Id).Favorites.SetEquals(keys));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(31536000)]
    [InlineData(2 * 31536000)]
    public void MergeMovesEntriesStarsAndExactTargetsBeforeRemovingOldFolders(int offset)
    {
        var store = new SessionStore(root);
        var a = Seed(store, "A");
        var b = Seed(store, "B", offset);
        foreach (var s in new[] { a, b }) store.RecordCoach(s.Id, Sample());
        Assert.True(store.SetCoachFavorite(b.Id, store.GetCoachHistory(b.Id).Entries.Single().Id, true));
        var merged = store.MergeSessions([b.Id, a.Id]);
        var history = new SessionStore(root).GetCoachHistory(merged.Id);
        Assert.Equal(2, history.Entries.Count);
        var item = history.Entries.Single(e => history.Favorites.Contains(e.Id));
        Assert.False(history.Partial);
        Assert.Equal(offset + 8, item.At);
        Assert.NotEqual("a", item.LineId);
        Assert.Equal(offset + 8, item.Resolve(merged)!.T);
        Assert.Equal(offset + 8, ConversationLine.Meeting(merged).Single(l => l.LineId == item.LineId).Entry.Seconds);
        Assert.Equal(offset + 8, SpeakerTimeline.Build(merged).SelectMany(t => t.Turns).Single(t => t.Id == item.LineId).Start);
        Assert.False(Directory.Exists(store.Folder(b.Id)));
    }

    [Fact]
    public void CorruptSidecarBlocksDestructiveMergeAndPendingSurvivesSync()
    {
        var store = new SessionStore(root);
        var a = Seed(store, "A");
        var b = Seed(store, "B", 60);
        store.RecordCoach(a.Id, Sample());
        var file = Path.Combine(store.Folder(a.Id), "coach-history.jsonl");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.RecordCoach(a.Id, Sample("后续"));
            Assert.True(store.UpsertSynced(a));
            Assert.True(store.GetCoachHistory(a.Id).Pending);
        }
        store.RetryCoachHistory(a.Id);
        Assert.Equal(2, new SessionStore(root).GetCoachHistory(a.Id).Entries.Count);
        File.AppendAllText(file, "{");
        Assert.ThrowsAny<IOException>(() => store.MergeSessions([a.Id, b.Id]));
        Assert.Equal(2, new SessionStore(root).All.Count);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void AllIncludesUnstarredAndArchivedButNeverDeletedMeetings()
    {
        var store = new SessionStore(root);
        var a = Seed(store, "A");
        var b = Seed(store, "B", 60);
        store.RecordCoach(a.Id, Sample("会中忘记收藏"));
        store.RecordCoach(b.Id, Sample("手动收藏"));
        store.SetArchived(a.Id, true);
        Assert.True(store.SetCoachFavorite(b.Id, store.GetCoachHistory(b.Id).Entries.Single().Id, true));
        var only = Assert.Single(MeetingReview.Highlights(store, false, default, out var incomplete));
        Assert.False(incomplete);
        Assert.True(only.Favorite);
        var all = MeetingReview.Highlights(new SessionStore(root), true, default, out incomplete);
        Assert.Equal(2, all.Count);
        Assert.Contains(all, e => e.Meeting == a.Id && !e.Favorite);
        store.Delete(a.Id);
        Assert.Single(MeetingReview.Highlights(store, true, default, out _));
        Assert.Throws<OperationCanceledException>(() => MeetingReview.Highlights(store, true, new CancellationToken(true), out _));
    }

    [Fact]
    public void RemovingLastLineDoesNotDeleteSavedAnalysisOnStop()
    {
        var store = new SessionStore(root);
        var s = store.Begin();
        store.RecordCoach(s.Id, Sample());
        store.End();
        store.SaveNow(s.Id);
        Assert.Single(new SessionStore(root).GetCoachHistory(s.Id).Entries);
    }
}
