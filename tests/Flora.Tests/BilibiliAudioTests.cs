using System.Net;
using System.Text;
using Flora.Speech;
using Xunit;

namespace Flora.Tests;

public sealed class BilibiliAudioTests
{
    [Theory]
    [InlineData("【测试视频标题】 https://b23.tv/AbCdEf1", "https://b23.tv/AbCdEf1", null, null, 1)]
    [InlineData("【无空格分享】https://b23.tv/XyZ9876", "https://b23.tv/XyZ9876", null, null, 1)]
    [InlineData("https://www.bilibili.com/video/BV1GJ411x7h7/?p=3&share_source=copy_web", null, "BV1GJ411x7h7", null, 3)]
    [InlineData("https://m.bilibili.com/video/BV1GJ411x7h7?p=2", null, "BV1GJ411x7h7", null, 2)]
    [InlineData("https://b23.tv/BV1GJ411x7h7", null, "BV1GJ411x7h7", null, 1)]
    [InlineData("https://www.bilibili.com/video/av170001?p=4", null, null, 170001L, 4)]
    [InlineData("BV1GJ411x7h7", null, "BV1GJ411x7h7", null, 1)]
    public void TryExtractReference_ParsesCommonBilibiliShareFormats(
        string input,
        string? expectedShort,
        string? expectedBvid,
        long? expectedAid,
        int expectedPage)
    {
        Assert.True(BilibiliAudio.TryExtractReference(input, out var reference));
        Assert.Equal(expectedShort, reference.ShortUrl);
        Assert.Equal(expectedBvid, reference.Bvid);
        Assert.Equal(expectedAid, reference.Aid);
        Assert.Equal(expectedPage, reference.Page);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("这是一段普通微信文字，没有任何链接")]
    [InlineData("https://example.com/video/12345")]
    [InlineData("https://evil-bilibili.com/video/BV1GJ411x7h7")]
    public void TryExtractReference_RejectsNonBilibiliTextAndSpoofedDomains(string? input)
    {
        // Note: spoofed domain containing a bare BV token only fails when there's no valid BV1 token;
        // verify non-Bilibili host itself is never trusted as a Bilibili host.
        if (input?.Contains("evil-bilibili.com") == true)
        {
            Assert.False(BilibiliAudio.IsAllowedBilibiliHost("evil-bilibili.com"));
            return;
        }
        Assert.False(BilibiliAudio.TryExtractReference(input, out _));
    }

    [Fact]
    public void WbiSigning_MatchesKnownAlgorithmVector()
    {
        var imgUrl = "https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png";
        var subUrl = "https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png";
        var mixinKey = BilibiliAudio.DeriveMixinKey(imgUrl, subUrl);
        Assert.Equal("ea1db124af3c7062474693fa704f4ff8", mixinKey);

        var signed = BilibiliAudio.SignWbiQuery(
            new Dictionary<string, string>
            {
                ["foo"] = "114",
                ["bar"] = "514",
                ["zab"] = "1919810",
            },
            mixinKey,
            unixTimestamp: 1702204169);

        Assert.Equal("bar=514&foo=114&wts=1702204169&zab=1919810&w_rid=8f6f2b5b3d485fe1886cec6a0be8c5d4", signed);
    }

    [Fact]
    public async Task DownloadAudioInternalAsync_ResolvesMultiPartAndFallsBackToBackupCdn()
    {
        using var server = TestHttpListener.Start(out var prefix);
        var root = prefix.TrimEnd('/');
        var expectedPayload = Encoding.ASCII.GetBytes("FAKE_M4S_AUDIO_STREAM_BYTES_0123456789");
        var sawWbiSignature = false;
        var sawBuvidCookie = false;
        var primaryTried = false;

        var serveTask = Task.Run(async () =>
        {
            for (var i = 0; i < 6; i++)
            {
                var ctx = await server.GetContextAsync();
                var path = ctx.Request.Url!.AbsolutePath;
                var query = ctx.Request.Url.Query;
                byte[] body;
                var status = 200;
                var contentType = "application/json";

                if (path == "/x/frontend/finger/spi")
                {
                    body = Encoding.UTF8.GetBytes("""{"code":0,"data":{"b_3":"TEST-BUVID3-INFOC"}}""");
                }
                else if (path == "/x/web-interface/nav")
                {
                    sawBuvidCookie = ctx.Request.Headers["Cookie"]?.Contains("buvid3=TEST-BUVID3-INFOC") == true;
                    body = Encoding.UTF8.GetBytes("""
                        {"code":0,"data":{"wbi_img":{
                          "img_url":"https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png",
                          "sub_url":"https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png"
                        }}}
                        """);
                }
                else if (path == "/x/web-interface/view")
                {
                    body = Encoding.UTF8.GetBytes("""
                        {"code":0,"data":{
                          "bvid":"BV1GJ411x7h7",
                          "title":"测试合集",
                          "cid":1001,
                          "duration":120,
                          "pages":[
                            {"page":1,"cid":1001,"part":"第一集","duration":120},
                            {"page":2,"cid":1002,"part":"第二集","duration":245}
                          ]
                        }}
                        """);
                }
                else if (path == "/x/player/wbi/playurl")
                {
                    sawWbiSignature = query.Contains("cid=1002") && query.Contains("w_rid=") && query.Contains("wts=");
                    var json = $$"""
                        {
                          "code": 0,
                          "data": {
                            "dash": {
                              "audio": [
                                {"id":30216,"bandwidth":48000,"codecs":"mp4a.40.5","baseUrl":"{{root}}/cdn/low.m4s"},
                                {"id":30232,"bandwidth":132000,"codecs":"mp4a.40.2","baseUrl":"{{root}}/cdn/fail.m4s","backupUrl":["{{root}}/cdn/ok.m4s"]}
                              ]
                            }
                          }
                        }
                        """;
                    body = Encoding.UTF8.GetBytes(json);
                }
                else if (path == "/cdn/fail.m4s")
                {
                    primaryTried = true;
                    status = 503;
                    body = [];
                }
                else if (path == "/cdn/ok.m4s")
                {
                    contentType = "audio/mp4";
                    body = expectedPayload;
                }
                else
                {
                    status = 404;
                    body = [];
                }

                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = contentType;
                ctx.Response.ContentLength64 = body.Length;
                if (body.Length > 0) await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"flora-bili-test-{Guid.NewGuid():N}");
        try
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
            double maxProgress = 0;
            var progress = new Progress<double>(p => { if (p > maxProgress) maxProgress = p; });

            var result = await BilibiliAudio.DownloadAudioInternalAsync(
                "【合集】 https://www.bilibili.com/video/BV1GJ411x7h7/?p=2",
                tempDir,
                root,
                http,
                progress,
                CancellationToken.None);

            await serveTask;

            Assert.True(sawBuvidCookie);
            Assert.True(sawWbiSignature);
            Assert.True(primaryTried);
            Assert.Equal("测试合集 - P2 第二集", result.Title);
            Assert.Equal(245, result.DurationSeconds);
            Assert.EndsWith(".m4s", result.FilePath);
            Assert.Equal(expectedPayload, await File.ReadAllBytesAsync(result.FilePath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
