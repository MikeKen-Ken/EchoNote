using System.Text.Json;

namespace Flora.Tests;

public sealed class ConversationTests : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("echo-conversations-");
    public void Dispose() => temp.Delete(true);

    private string Export(string folder, string text = "first", string name = "same", string id = "room")
    {
        var root = temp.CreateSubdirectory(folder);
        File.WriteAllText(Path.Combine(root.FullName, "chat_full_parsed.json"), JsonSerializer.Serialize(new
        {
            chat_name = name, chat_id = id, messages = new[] { new { server_id = 17, time = "2026-12-13 10:00", sender = "demo", content = text } }
        }));
        return root.FullName;
    }

    [Fact]
    public void SameNamesAndIdsInDifferentDirectoriesStaySeparateAcrossRename()
    {
        var one = Export("a");
        Export("b");
        var both = WeChatFolder.Scan(temp.FullName);
        Assert.Equal(2, ChatThread.Build(both.Messages).Count);
        var row = Assert.Single(WeChatFolder.Scan(one).Messages);
        Assert.Contains(both.Messages, x => x.ConversationId == row.ConversationId);
        Assert.Equal(2, both.Messages.Select(x => Evidence.From(x).Key).Distinct().Count());
        Export("a", "new transcription", "renamed");
        var updated = Assert.Single(WeChatFolder.Scan(one).Messages);
        Assert.Equal(row.ConversationId, updated.ConversationId);
        Assert.Equal(Evidence.From(row).Key, Evidence.From(updated).Key);
        Assert.DoesNotContain("renamed", updated.ConversationId);
        Assert.DoesNotContain(temp.Name, updated.ConversationId);
    }

    [Fact]
    public void RecheckBeforeSendDetectsEditsEvenWithinOnePollInterval()
    {
        var source = new WeChatPreference(temp.FullName);
        var folder = Export("a");
        source.Save(folder);
        var file = Path.Combine(folder, "chat_full_parsed.json");
        var stamp = File.GetLastWriteTimeUtc(file);
        var message = Assert.Single(WeChatFolder.Scan(folder).Messages);
        ConversationLine[] selected = [new(Evidence.From(message), message.Sender)];
        bool Valid() => ConversationTimeline.ChatsCurrent(selected, source, default);
        Assert.True(Valid());
        Export("a", "other");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.False(Valid());
        Export("a");
        Assert.True(Valid());
        source.Save(Export("b"));
        Assert.False(Valid());
        source.Save(folder);
        File.Delete(file);
        Assert.False(Valid());
        source.Save(null);
        Assert.False(Valid());
    }

    [Fact]
    public void FavoriteTagsArchiveAndGroupSurviveReloadAndCanBeUndone()
    {
        var id = WeChatFolder.Scan(Export("x")).Messages.Single().ConversationId;
        var key = ConversationShelf.Meeting("local");
        var store = new ConversationShelf(temp.FullName);
        var mark = new ConversationMark(true, " Alpha, alpha，交付 #一期 ", true, "project");
        var saved = store.Save(id, ConversationMark.Empty, mark)[id];
        Assert.Equal("Alpha, 交付, 一期", saved.Tags);
        Assert.True(saved.MatchesTag("ALPHA"));
        Assert.False(saved.MatchesTag("Al"));
        store.Save(key, ConversationMark.Empty, new(true, "One"));
        Assert.Equal(saved, new ConversationShelf(temp.FullName).Read()[id]);
        Assert.True(store.Read()[key].Favorite);
        Assert.Empty(new ConversationShelf(temp.CreateSubdirectory("elsewhere").FullName).Read());
        Assert.Throws<InvalidOperationException>(() => store.Save(id, ConversationMark.Empty, new(true)));
        Assert.Throws<ArgumentException>(() => store.Save(key, new(true, "One"), mark));
        Assert.Equal(saved, store.Save(id, saved, saved)[id]);
        var file = Path.Combine(temp.FullName, "conversation-marks.json");
        var json = File.ReadAllText(file);
        Assert.DoesNotContain("first", json);
        Assert.DoesNotContain("demo", json);
        Assert.DoesNotContain(temp.Name, json);
        Assert.Single(store.Save(id, saved, ConversationMark.Empty));
        Assert.Empty(store.Save(key, new(true, "One"), ConversationMark.Empty));
    }

    [Fact]
    public void LockedOrCorruptMetadataDoesNotLosePreviousChanges()
    {
        var store = new ConversationShelf(temp.FullName);
        var key = ConversationShelf.Meeting("demo");
        var path = Path.Combine(temp.FullName, "conversation-marks.json");
        store.Save(key, new(), new(true));
        using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            Assert.ThrowsAny<IOException>(() => store.Save(key, new(true), new()));
        Assert.True(store.Read()[key].Favorite);
        File.WriteAllText(path, "corrupt");
        Assert.Throws<InvalidDataException>(() => store.Save(key, new(true), new()));
        Assert.Equal("corrupt", File.ReadAllText(path));
        Assert.Throws<ArgumentException>(() => ConversationMark.Normalize(new string('a', 33)));
        Assert.Throws<ArgumentException>(() => ConversationMark.Normalize(string.Join(',', Enumerable.Range(1, 11))));
    }

    [Fact]
    public void LegacyProjectAndTodoOnlyRebindAfterOneExplicitChoice()
    {
        var msg = WeChatFolder.Scan(Export("a")).Messages.Single();
        var other = Evidence.From(WeChatFolder.Scan(Export("b")).Messages.Single());
        var before = Evidence.From(msg with { ConversationId = "" });
        var current = Evidence.From(msg);
        var book = new ResearchBook(temp.FullName);
        book.LinkMessages([before], "team");
        book.Confirm(null, "title", "", "", ActionState.Open, [before.Key], DateTime.UtcNow);
        Assert.DoesNotContain(current.Key, book.Read().ChatProjects.Keys);
        book.Reconnect(current);
        var saved = book.Read();
        Assert.Equal("team", saved.ChatProjects[current.Key]);
        Assert.Equal(current.Key, Assert.Single(Assert.Single(saved.Actions).Sources));
        Assert.DoesNotContain(other.Key, saved.ChatProjects.Keys);
        Assert.Throws<InvalidOperationException>(() => book.Reconnect(current));
        book.LinkMessages([current], null);
        Assert.Equal("", book.Read().ChatProjects[current.Key]);
    }

    [Fact]
    public void TimelineKeepsDatesAndEvidenceAndHidesPrivateFieldsFromPrompt()
    {
        var s = new Session { Id = "private-id", Title = "private-title", UserNotes = "private-notes",
            StartedAt = new DateTime(2026, 12, 13, 11, 0, 0, DateTimeKind.Local).ToUniversalTime(),
            Lines = [new TranscriptLine { Src = "second", T = 2 }] };
        var msg = WeChatFolder.Scan(Export("x")).Messages.Single();
        var unknown = new ConversationLine(Evidence.From(msg with { Time = "11:42", Text = "unknown" }), "demo");
        var quote = Assert.Single(ConversationLine.Meeting(s));
        Assert.Equal(Evidence.From(s).Single().Key, quote.Entry.Key);
        var rows = ConversationTimeline.Arrange([unknown, quote, new(Evidence.From(msg), msg.Sender)]);
        Assert.Equal(["first", "second", "unknown"], rows.Select(x => x.Text));
        Assert.Null(rows.Last().When);
        Assert.Equal(2, ConversationTimeline.Arrange(rows, "demo").Length);
        Assert.Contains(quote, ConversationTimeline.Arrange(rows, "2026-12-13"));
        Assert.True(ConversationTimeline.MeetingsCurrent(rows, _ => s));
        Assert.False(ConversationTimeline.MeetingsCurrent(rows, _ => null));
        s.Lines.Clear();
        Assert.False(ConversationTimeline.MeetingsCurrent(rows, _ => s));
        var prompt = ConversationTimeline.Prompt(rows[..2], "what changed?", "Chinese");
        Assert.DoesNotContain("private-", prompt);
        Assert.DoesNotContain(msg.ConversationId, prompt);
        Assert.DoesNotContain("unknown", prompt);
        Assert.Contains("second", prompt);
        Assert.False(ConversationTimeline.Fits([]));
        Assert.False(ConversationTimeline.Fits(Enumerable.Repeat(unknown, 81).ToArray()));
        Assert.False(ConversationTimeline.Fits([unknown with { Speaker = new string('x', 24001) }]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void RejectsInventedSourceNumbers(int n)
    {
        var json = JsonSerializer.Serialize(new { points = new[] { new { text = "ok", lines = new[] { 1, n } } } });
        Assert.Throws<InvalidDataException>(() => ConversationTimeline.Parse(json, 2));
        Assert.Equal([1, 2], ConversationTimeline.Parse("""{"points":[{"text":"ok","lines":[1,2,2]}]}""", 2).Single().Lines);
    }
}
