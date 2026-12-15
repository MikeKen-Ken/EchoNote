using System.Text;
using System.Text.Json;
using Flora.Localization;

namespace Flora.Tests;

public sealed class WeChatSnapshotTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}_parsed.json");
    public void Dispose() => File.Delete(path);

    [Fact]
    public void DoesNotLockOrChangeExportAndIgnoresAttachmentPaths()
    {
        File.WriteAllText(path, """
            {"messages":[
              {"sender":"Kim","time":"2026-12-13","content":"Review"},
              {"sender":"李","content":"[语音]","transcript":"版本一","media":{"transcript":"旧转写","path":"forbidden.wav"}},
              {"transcript":" ","media":{"transcript":"版本二"}},
              {"content":"原文","transcript":"原文"},
              null,{"media":{"path":"秘密附件.txt"}}
            ]}
            """, new UTF8Encoding(true));
        var bytes = File.ReadAllBytes(path);
        using (var writer = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var rows = WeChatSnapshot.Read(path);
            Assert.Equal(4, rows.Count);
            Assert.True(rows[0].Matches("kiM"));
            Assert.True(rows[0].Matches("12-13"));
            Assert.True(rows[0].Matches("REVIEW"));
            Assert.Equal("[语音]\n版本一", rows[1].Text);
            Assert.Equal("版本二", rows[2].Text);
            Assert.Equal("原文", rows[3].Text);
            Assert.DoesNotContain(rows, m => m.Matches("forbidden") || m.Matches("秘密附件"));
        }
        Assert.Equal(bytes, File.ReadAllBytes(path));
        File.WriteAllText(path, """{"messages":[]}""");
        Assert.Empty(WeChatSnapshot.Read(path));
    }

    [Theory]
    [InlineData("""{"messages":[{"content":"\uD800"}]}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"messages\":null}")]
    [InlineData("{\"messages\":[")]
    public void RejectsWrongOrIncompleteExports(string json)
    {
        File.WriteAllText(path, json);
        Assert.ThrowsAny<JsonException>(() => WeChatSnapshot.Read(path));
    }

    [Fact]
    public void RejectsTooLargeOrCancelledReads()
    {
        using (var file = File.Create(path)) file.SetLength(WeChatSnapshot.MaxBytes + 1);
        Assert.Throws<InvalidDataException>(() => WeChatSnapshot.Read(path));
        Assert.Throws<OperationCanceledException>(() => WeChatSnapshot.Read(path, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("zh-CN", "拾声 · EchoNote")]
    [InlineData("zh-TW", "拾聲 · EchoNote")]
    [InlineData("en", "EchoNote")]
    [InlineData("ja", "EchoNote")]
    [InlineData("ko", "EchoNote")]
    public void PersonalEditionBrand(string language, string expected)
    {
        Assert.Equal(expected, L.For(language, "拾声 · EchoNote"));
        Assert.False(ReleaseCheck.OnlineUpdatesEnabled);
    }
}
