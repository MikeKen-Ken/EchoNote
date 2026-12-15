using Xunit;

namespace Flora.Tests;

public sealed class SubtitleExportTests
{
    [Fact]
    public void SrtBilingual_FormatsTimestampsAndTwoLines()
    {
        var session = new Session
        {
            Id = "s1",
            Title = "Demo",
            StartedAt = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            Lines =
            [
                new TranscriptLine { Id = "1", T = 1.25, End = 4.5, Src = "Hello world", Dst = "你好世界" },
                new TranscriptLine { Id = "2", T = 3661.005, End = 3665.2, Src = "Next\nline --> ok", Dst = "下一句" },
            ],
        };

        var srt = TranscriptExport.Srt(session, TranscriptExport.SubtitleTrack.Bilingual);

        Assert.Contains("1\n00:00:01,250 --> 00:00:04,500\nHello world\n你好世界\n", srt);
        Assert.Contains("2\n01:01:01,005 --> 01:01:05,200\nNext line -> ok\n下一句\n", srt);
    }

    [Fact]
    public void Vtt_HasHeaderAndDotSeparatorAndNonOverlappingCues()
    {
        var session = new Session
        {
            Id = "s2",
            Title = "Demo",
            StartedAt = DateTime.UtcNow,
            Lines =
            [
                new TranscriptLine { Id = "1", T = 1.0, End = 10.0, Src = "First line", Dst = "第一句" },
                new TranscriptLine { Id = "2", T = 4.0, End = 7.0, Src = "Second line", Dst = "第二句" },
            ],
        };

        var vtt = TranscriptExport.Vtt(session, TranscriptExport.SubtitleTrack.SourceOnly);

        Assert.StartsWith("WEBVTT\n\n", vtt);
        Assert.Contains("00:00:01.000 --> 00:00:04.000\nFirst line\n", vtt);
        Assert.Contains("00:00:04.000 --> 00:00:07.000\nSecond line\n", vtt);
        Assert.DoesNotContain("第一句", vtt);
    }

    [Fact]
    public void SrtTranslationOnly_FallsBackToSourceWhenMissingTranslation()
    {
        var session = new Session
        {
            Id = "s3",
            Title = "Demo",
            StartedAt = DateTime.UtcNow,
            Lines =
            [
                new TranscriptLine { Id = "1", T = 0.0, End = 2.0, Src = "Only source", Dst = null },
                new TranscriptLine { Id = "2", T = 3.0, End = 5.0, Src = "Hello", Dst = "你好" },
            ],
        };

        var srt = TranscriptExport.Srt(session, TranscriptExport.SubtitleTrack.TranslationOnly);

        Assert.Contains("1\n00:00:00,000 --> 00:00:02,000\nOnly source\n", srt);
        Assert.Contains("2\n00:00:03,000 --> 00:00:05,000\n你好\n", srt);
        Assert.DoesNotContain("Hello", srt);
    }
}
