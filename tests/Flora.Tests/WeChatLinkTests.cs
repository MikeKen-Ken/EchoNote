namespace Flora.Tests;

public sealed class WeChatLinkTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("echo-link-");
    public void Dispose() => folder.Delete(true);

    [Fact]
    public void ExportMarkerAndFileClockNeverExtendMessageCoverage()
    {
        var path = Path.Combine(folder.FullName, "sample_parsed.json");
        File.WriteAllText(path, """
            {"chat_name":"Plans","chat_id":"team1","watermark_after":{"updated_at":"2026-11-15 16:39:18"},
             "messages":[{"time":"2026-10-15 13:19:20","content":"alpha"},{"time":"13:17","content":"beta"}]}
            """);
        var stamp = new DateTime(2026,12,1,0,0,0,DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        var first = WeChatFolder.Scan(folder.FullName);
        Assert.Equal(new DateTime(2026,11,15,16,39,18), first.Coverage.Watermark);
        Assert.Equal(stamp, first.Coverage.ModifiedUtc);
        Assert.Equal(new DateTime(2026,10,15,13,19,20), first.Coverage.Last);
        Assert.Equal(1, first.Coverage.Undated);
        Assert.Equal("team1", Assert.Single(first.Messages.Select(m => m.ChatId).Distinct()));
        File.WriteAllText(Path.Combine(folder.FullName, "delta_parsed.json"),
            """{"messages":[{"time":"2026-10-02","content":"delta"}]}""");
        var second = WeChatFolder.Scan(folder.FullName, first);
        Assert.Equal(new DateTime(2026,10,2), second.Coverage.First);
        File.Delete(path);
        var removed = WeChatFolder.Scan(folder.FullName, second);
        Assert.Null(removed.Coverage.Watermark);
        Assert.All(removed.Messages, m => Assert.Empty(m.ChatId));
        Assert.Equal(removed.Coverage.First, removed.Coverage.Last);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DedicatedDeltaVisibleOnceEvenAfterNativeExport(bool direct)
    {
        var chat = folder.CreateSubdirectory("Team");
        var root = direct ? chat.FullName : folder.FullName;
        var baseline = Path.Combine(chat.FullName, "chat_full_parsed.json");
        File.WriteAllText(baseline, """
            {"chat_name":"Team","messages":[{"is_self":true,"sender_username":"me","server_id":"1","content":"existing"}]}
            """);
        var first = WeChatFolder.Scan(root);
        Assert.Single(first.Messages);
        var delta = chat.CreateSubdirectory("echonote_delta_001");
        File.WriteAllText(Path.Combine(delta.FullName, "chat_delta_parsed.json"), """
            {"chat_name":"Team","echonote_anchor":"6E6B131F22C7700F66C6B2A046942BBF897AAE065B6A6F4407DB17AC252DC921","messages":[{"server_id":"2","content":"voice","transcript":"文本"}]}
            """);
        var next = WeChatFolder.Scan(root, first);
        Assert.Equal(2, next.Messages.Count);
        File.WriteAllText(baseline, """
            {"chat_name":"Team","messages":[{"is_self":true,"sender_username":"me","server_id":1,"content":"existing"},{"server_id":2,"content":"voice"}]}
            """);
        var final = WeChatFolder.Scan(root, next);
        Assert.Equal(2, final.Messages.Count);
        Assert.Single(final.Messages, m => m.Transcribed);
        Assert.Equal(0, final.Skipped);
        File.WriteAllText(baseline, """
            {"chat_name":"Team","messages":[{"is_self":true,"sender_username":"new","server_id":"1","content":"replacement"}]}
            """);
        var replacement = WeChatFolder.Scan(root, final);
        Assert.Equal("replacement", Assert.Single(replacement.Messages).Text);
        Assert.Equal(1, replacement.Skipped);
        File.Delete(baseline);
        Assert.Empty(WeChatFolder.Scan(root, replacement).Messages);
    }
}
