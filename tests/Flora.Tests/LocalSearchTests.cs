namespace Flora.Tests;

public sealed class LocalSearchTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("EchoNoteTests-");
    public void Dispose() => root.Delete(recursive: true);

    private string Export(string name, string rows)
    {
        string path = Path.Combine(root.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"chat_name\":\"Alpha\",\"messages\":[" + rows + "]}");
        return path;
    }

    [Fact]
    public void DiscoversAndReconcilesFilesWithoutWritingOrRetainingDeletedRows()
    {
        var empty = WeChatFolder.Scan(root.FullName);
        string first = Export("one/chat_full_parsed.json", """{"content":"hello","server_id":"1234567890123456789"}""");
        var before = File.ReadAllBytes(first);
        Export("one/media/secret_parsed.json", """{"content":"private"}""");
        Export("one/other.json", """{"content":"private"}""");
        var initial = WeChatFolder.Scan(root.FullName, empty);
        Assert.Equal("hello", Assert.Single(initial.Messages).Text);
        Assert.Same(initial, WeChatFolder.Scan(root.FullName, initial));
        string delta = Export("one/delta_12/chat_delta_parsed.json", """
            {"server_id":1234567890123456789,"media":{"transcript":"voice"}},
            {"server_id":1234567890123456788,"content":"new"}
            """);
        var updated = WeChatFolder.Scan(root.FullName, initial);
        Assert.Equal(2, updated.FileCount);
        Assert.Equal(2, updated.Messages.Count);
        Assert.Contains(updated.Messages, m => m.Text == "voice" && m.Matches("ALPHA"));
        Assert.Equal(before, File.ReadAllBytes(first));
        File.Delete(first);
        var replacement = Export("temp.tmp", """{"content":"replacement"}""");
        File.Move(replacement, delta, overwrite: true);
        var replaced = WeChatFolder.Scan(root.FullName, updated);
        Assert.Equal("replacement", Assert.Single(replaced.Messages).Text);
        File.Delete(delta);
        Assert.Empty(WeChatFolder.Scan(root.FullName, replaced).Messages);
    }

    [Fact]
    public void IdentitiesAreScopedAndUnknownIdsDoNotCollapse()
    {
        const string rows = """
            {"server_id":0,"local_id":9,"source_db":"a","sort_seq":7,"content":"old"},
            {"server_id":"0","local_id":"9","_db_rel":"a","sort_seq":"7","transcript":"voice"},
            {"local_id":9,"source_db":"b","sort_seq":7,"content":"other"},
            {"content":"repeat"},{"content":"repeat"},
            {"server_id":{"encoding":"hex","value":"01"},"content":"binary"}
            """;
        Export("one/chat_full_parsed.json", rows);
        Export("two/chat_full_parsed.json", rows);
        Export("one/range_1/chat_range_parsed.json", """{"server_id":{"encoding":"hex","value":"01"},"content":"binary"}""");
        Export("one/full_1/chat_full_parsed.json", """{"server_id":1,"content":"extra"}""");
        var all = WeChatFolder.Scan(root.FullName);
        Assert.Equal(11, all.Messages.Count);
        Assert.Equal(2, all.Messages.Count(x => x.Text == "voice"));
        Assert.Equal(4, all.Messages.Count(x => x.Text == "repeat"));
    }

    [Fact]
    public void BrokenBusyAndOversizedFilesDoNotHideGoodMessages()
    {
        Export("a_parsed.json", """{"content":"good"}""");
        string path = Export("b_parsed.json", "{");
        using (var file = File.Create(Path.Combine(root.FullName, "big_parsed.json")))
            file.SetLength(WeChatSnapshot.MaxBytes + 1);
        var scan = WeChatFolder.Scan(root.FullName);
        Assert.Equal(2, scan.Skipped);
        Assert.Single(scan.Messages);
        Export("b_parsed.json", """{"content":"back"}""");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(2, WeChatFolder.Scan(root.FullName, scan).Skipped);
        var retry = WeChatFolder.Scan(root.FullName, scan);
        Assert.Equal(1, retry.Skipped);
        Assert.Equal(2, retry.Messages.Count);
        Assert.Throws<OperationCanceledException>(() => WeChatFolder.Scan(root.FullName, retry, new CancellationToken(true)));
        Assert.ThrowsAny<IOException>(() => WeChatFolder.Scan(Path.Combine(root.FullName, "missing"), retry));
    }

    [Fact]
    public void OversizedMessageArrayCannotStarveOtherChats()
    {
        var good = Export("a_parsed.json", """{"content":"still here"}""");
        File.SetLastWriteTimeUtc(good, DateTime.UtcNow.AddDays(-1));
        Export("wide_parsed.json", string.Join(',', Enumerable.Repeat("""{"content":"x"}""", 200_001)));
        var scan = WeChatFolder.Scan(root.FullName);
        Assert.True(scan.Limited);
        Assert.Equal("still here", Assert.Single(scan.Messages).Text);
        Assert.Equal(1, scan.Skipped);
    }

    [Fact]
    public void SharedChatNameIsNotCopiedIntoEverySender()
    {
        string name = new('x', 4096);
        WeChatMessage[] rows = [new("10:00", "Kim", "hello") { Chat = name }];
        Assert.Equal("Kim", Assert.Single(LocalSearch.Find(new SessionStore(root.FullName), rows, "xxx")).Sender);
    }

    [Fact]
    public void LocalPreferenceSurvivesRevisitAndForgetAndRemainsProfileScoped()
    {
        string profile = Path.Combine(root.FullName, "profile");
        var p = new WeChatPreference(profile);
        var a = root.CreateSubdirectory("A").FullName;
        var b = root.CreateSubdirectory("B").FullName;
        Assert.Null(p.Load());
        p.Save(a);
        Assert.Equal(a, new WeChatPreference(profile).Load());
        Assert.Null(new WeChatPreference(b).Load());
        p.Save(b);
        Assert.Equal(b, p.Load());
        p.Save(a);
        p.Save(a);
        Assert.Equal(a, p.Load());
        Assert.Equal(a, File.ReadAllText(Assert.Single(Directory.GetFiles(profile))));
        if (OperatingSystem.IsWindows())
        {
            using var guard = File.Open(Directory.GetFiles(profile).Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.True(Record.Exception(() => p.Save(b)) is IOException or UnauthorizedAccessException);
            Assert.True(Record.Exception(() => p.Save(null)) is IOException or UnauthorizedAccessException);
            Assert.Equal(a, p.Load());
        }
        p.Save(null);
        p.Save(null);
        Assert.Null(new WeChatPreference(profile).Load());
    }

    [Fact]
    public void CrossSearchIsReadOnlyAndIncludesArchivedNotesAndTranslations()
    {
        var store = new SessionStore(root.FullName);
        var s = store.Begin();
        s.Title = "Quarterly";
        s.UserNotes = "sentinel";
        s.Lines.Add(new TranscriptLine { Src = "你好", Dst = "Hello" });
        s.Notes = new MeetingNotes { Summary = "tradeoffs" };
        store.End();
        store.SetArchived(s.Id, true);
        int writes = 0;
        store.Changed += () => writes++;
        WeChatMessage[] rows = [new("09:42", "Kim", "Hello")];
        var hits = LocalSearch.Find(store, rows, " hELLo ");
        Assert.Equal(2, hits.Count);
        Assert.Equal(s.Id, hits[0].MeetingId);
        Assert.Null(hits[1].MeetingId);
        foreach (var term in new[] { "sentinel", "你好", "tradeoffs", "quarter", s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd") })
            Assert.Equal(s.Id, Assert.Single(LocalSearch.Find(store, rows, term)).MeetingId);
        Assert.Single(LocalSearch.Find(store, rows, "kim"));
        Assert.Single(LocalSearch.Find(store, rows, ""));
        Assert.Empty(LocalSearch.Find(store, rows, "unmatched"));
        Assert.Throws<OperationCanceledException>(() => LocalSearch.Find(store, rows, "hi", new CancellationToken(true)));
        Assert.Equal(0, writes);
    }
}
