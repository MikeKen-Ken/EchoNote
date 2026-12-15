using Xunit;

namespace Flora.Tests;

/// The floating subtitle's streams: which finished lines stay on screen.
public class SubtitleTests
{
    private static TranscriptLine Line(string id, double t, double end, string speaker = "them") =>
        new() { Id = id, T = t, End = end, Speaker = speaker, Src = id };

    [Fact]
    public void StitchKeepsWordsThePartialDroppedFromItsStart()
    {
        // Real partials from a recording: each re-hears only the last few seconds.
        var shown = HeardText.Stitch("", "我不知道为什么发生了什么可能。");
        shown = HeardText.Stitch(shown, "为什么发生了什么？可能就是一个时间到这一步了。");
        Assert.Equal("我不知道为什么发生了什么？可能就是一个时间到这一步了。", shown);
        shown = HeardText.Stitch(shown, "到这一步了，对，量变完成了质变了。");
        Assert.Equal("我不知道为什么发生了什么？可能就是一个时间到这一步了，对，量变完成了质变了。", shown);
    }

    [Fact]
    public void StitchTakesAGrowingPartialAsItIs()
    {
        Assert.Equal("我告诉你又是一个时机。", HeardText.Stitch("我告诉你又。", "我告诉你又是一个时机。"));
        Assert.Equal("so we will ship it on Monday", HeardText.Stitch("so we will ship", "so we will ship it on Monday"));
    }

    [Fact]
    public void StitchSkipsAMisheardFirstWord()
    {
        Assert.Equal("我从一个这过去的二十多年，三十年",
            HeardText.Stitch("我从一个这过去的", "了这过去的二十多年，三十年"));
    }

    [Fact]
    public void StitchStartsOverWhenNothingOverlaps()
    {
        Assert.Equal("完全不同的一句话。", HeardText.Stitch("我告诉你又是一个时机。", "完全不同的一句话。"));
        Assert.Equal("", HeardText.Stitch("我告诉你", ""));
    }

    [Fact]
    public void StitchWorksOnEnglish()
    {
        Assert.Equal("we looked at the gateway timeout and it was the config",
            HeardText.Stitch("we looked at the gateway timeout", "the gateway timeout and it was the config"));
    }

    [Fact]
    public void KeepsUpToThreeLinesEndingWithTheLastShown()
    {
        var lines = new[] { Line("a", 0, 4), Line("b", 5, 9), Line("c", 10, 14), Line("d", 15, 19) };
        Assert.Equal(["b", "c", "d"], MeetingController.Recent(lines, "d").Select(l => l.Id));
    }

    [Fact]
    public void StartsAfreshAfterAPause()
    {
        var lines = new[] { Line("a", 0, 4), Line("b", 20, 24), Line("c", 25, 28) };
        Assert.Equal(["b", "c"], MeetingController.Recent(lines, "c").Select(l => l.Id));
    }

    [Fact]
    public void LeavesOutWhatISaidIntoTheRoom()
    {
        var lines = new[] { Line("a", 0, 4), Line("me", 5, 6, "me"), Line("c", 7, 9) };
        Assert.Equal(["a", "c"], MeetingController.Recent(lines, "c").Select(l => l.Id));
    }

    [Fact]
    public void EndsAtTheLastShownLineEvenWhenALaterOneWasInsertedAfterIt()
    {
        var lines = new[] { Line("a", 0, 4), Line("b", 5, 9), Line("c", 10, 14) };
        Assert.Equal(["a", "b"], MeetingController.Recent(lines, "b").Select(l => l.Id));
        Assert.Empty(MeetingController.Recent(lines, "gone"));
    }

    [Fact]
    public void APieceHasEndedOnlyWhenMoreFollowsIt()
    {
        // The recognizer ends every partial with a full stop.
        Assert.Equal(0, StableDraft.EndedUpTo("其实在某种。"));
        // People talk in runs joined by commas: a clause is a piece too.
        Assert.Equal("接着加练个胸吧，今天力量训练滑滑水，".Length, StableDraft.EndedUpTo("接着加练个胸吧，今天力量训练滑滑水，主要做有氧。"));
        Assert.Equal("One more. Two more.".Length, StableDraft.EndedUpTo("One more. Two more. Three"));
        // Too short to translate on its own: wait for more.
        Assert.Equal(0, StableDraft.EndedUpTo("嗯，当然他也。"));
    }

    [Fact]
    public void WhatTheDraftLacksIsWhatComesAfterItsWords()
    {
        // The words count, punctuation aside: what is left gets translated and added on.
        Assert.Equal("更丰富了。", StableDraft.Rest("这个地方呈现的它会", "这个地方呈现的，它会更丰富了。"));
        Assert.Equal("", StableDraft.Rest("所以他就有得有失嗯当然他也", "所以他就有得有失。嗯，当然他也。"));
        Assert.Equal("he said.", StableDraft.Rest("so,", "So, he said."));
        Assert.Null(StableDraft.Rest("", "什么"));
    }

    [Fact]
    public void AWordHeardAgainDifferentlyLinesUpAtTheNearestPieceEnd()
    {
        // 大局 became 大吉大利 inside what was kept: carry on after that piece, not from the start.
        Assert.Equal("最近训练。", StableDraft.Rest("等会儿爬坡玩两把大局，", "等会儿爬坡玩两把大吉大利，最近训练。"));
        // 他 became 它 with no piece end near: can't line up.
        Assert.Null(StableDraft.Rest("这个地方呈现的他会", "这个地方呈现的它会更丰富了。"));
    }

    [Fact]
    public void LooselyTheDraftLinesUpOnlyAtAPieceEndAboutAWordAway()
    {
        // A word or so off a piece end: carry on after it, what was read stays.
        Assert.Equal("最近训练。", StableDraft.RestLoosely("等会儿爬坡玩两把大局呀", "等会儿爬坡玩两把大吉大利，最近训练。"));
        // Issue #8: a slow AI's draft was of the line's first half heard differently, and the only piece
        // end is the line's own: it said nothing was missing, and the half translation stayed for good.
        Assert.Null(StableDraft.RestLoosely("The PVC can also entirely run in landmarkll.",
            "The PVC can also entirely run in land mode or even be fed simply via a USB stick."));
        Assert.Null(StableDraft.RestLoosely("It's the same one used on all of the other 256 by 20.",
            "It's the same one used on all of their other 256 by 256 millimeter machines."));
        Assert.Null(StableDraft.RestLoosely("The bed only goes up to 100.", "The bed only goes up to 110 degrees."));
    }

    [Fact]
    public void ALongLiveLineIsCutForGoodOnlyAtAClauseEnd()
    {
        // 我们今天，先聊工作。然后 — each piece and when it starts (s).
        var heard = new Flora.Speech.Recognized("我们今天，先聊工作。然后", "zh-CN",
            ["我", "们", "今", "天", "，", "先", "聊", "工", "作", "。", "然", "后"],
            [0.0f, 0.3f, 0.6f, 0.9f, 1.1f, 1.4f, 1.7f, 2.0f, 2.3f, 2.5f, 3.2f, 3.5f]);
        // The last clause end before 3.3 s: after 。, where 然 starts.
        Assert.Equal((10, 3.2), Flora.Speech.ListenEngine.KeepUpTo(heard, 3.3) is { } a ? (a.Chars, Math.Round(a.Seconds, 1)) : default);
        // Before 3 s only the comma qualifies.
        Assert.Equal((5, 1.4), Flora.Speech.ListenEngine.KeepUpTo(heard, 3.0) is { } b ? (b.Chars, Math.Round(b.Seconds, 1)) : default);
        // No clause end yet: nothing to keep.
        Assert.Null(Flora.Speech.ListenEngine.KeepUpTo(heard, 1.0));
        // Ending the line there: a sentence end first, only then a comma.
        Assert.Equal(10, Flora.Speech.ListenEngine.KeepUpTo(heard, 3.3, sentences: true)?.Chars);
        Assert.Null(Flora.Speech.ListenEngine.KeepUpTo(heard, 3.0, sentences: true));
    }

    [Fact]
    public void ALineBeingSaidEndsOnceItIsASentenceLong()
    {
        // Threshold: 24 Chinese characters, or 10 English words.
        Assert.False(Flora.Speech.ListenEngine.LongLine("我们今天先聊工作，然后再说招聘的事情。"));
        Assert.True(Flora.Speech.ListenEngine.LongLine("我们今天先聊工作，然后再说招聘的事情，最后看看预算够不够。"));
        Assert.False(Flora.Speech.ListenEngine.LongLine("We talked about the plan for next week."));
        Assert.True(Flora.Speech.ListenEngine.LongLine("We talked about the plan for next week and then about the budget."));
    }

    [Fact]
    public void PartialDecodeSkipsWhenAudioQueueIsBacklogged()
    {
        const int rate = Flora.Speech.Recognizer.SampleRate;
        var every = TimeSpan.FromMilliseconds(600);

        // Near live edge (<= 250 ms queued): partial refresh proceeds.
        Assert.True(Flora.Speech.ListenEngine.ShouldDecodePartial(every, every, rate, 0, rate));
        Assert.True(Flora.Speech.ListenEngine.ShouldDecodePartial(every, every, rate, rate / 4, rate));

        // Backlogged (> 250 ms queued): skip partial refresh so worker drains queue to catch up.
        Assert.False(Flora.Speech.ListenEngine.ShouldDecodePartial(every, every, rate, rate / 4 + 1, rate));
        Assert.False(Flora.Speech.ListenEngine.ShouldDecodePartial(TimeSpan.FromSeconds(5), every, rate * 3, rate, rate));

        // Too little speech or interval not elapsed yet: do not refresh.
        Assert.False(Flora.Speech.ListenEngine.ShouldDecodePartial(TimeSpan.FromMilliseconds(599), every, rate, 0, rate));
        Assert.False(Flora.Speech.ListenEngine.ShouldDecodePartial(every, every, rate / 2 - 1, 0, rate));
    }

    [Fact]
    public void ResamplerDownsamples48kHz40msChunksToExact16kHzChunks()
    {
        var resampler = new Flora.Audio.Resampler(48000, 16000);
        var chunk = new float[1920]; // 40 ms at 48 kHz
        for (var i = 0; i < chunk.Length; i++)
            chunk[i] = MathF.Sin(2 * MathF.PI * 440f * i / 48000f) * 0.5f;

        for (var n = 0; n < 25; n++)
        {
            var resampled = resampler.Process(chunk);
            Assert.Equal(640, resampled.Length); // exact 40 ms at 16 kHz, no drift
        }
    }

    [Fact]
    public void ResamplerIsBitExactAcrossChunkSizesAndAttenuatesAliasing()
    {
        const int rate = 44100;
        var signal = new float[rate / 2]; // 0.5 s: 1 kHz speech-band tone + 12 kHz above-Nyquist tone
        for (var i = 0; i < signal.Length; i++)
            signal[i] = 0.5f * MathF.Sin(2 * MathF.PI * 1000f * i / rate);

        var whole = new Flora.Audio.Resampler(rate, 16000).Process(signal);
        var chunkedResampler = new Flora.Audio.Resampler(rate, 16000);
        var chunked = new List<float>(whole.Length);
        for (var pos = 0; pos < signal.Length; pos += 441) // 10 ms chunks like WASAPI
        {
            var len = Math.Min(441, signal.Length - pos);
            var slice = new float[len];
            Array.Copy(signal, pos, slice, 0, len);
            chunked.AddRange(chunkedResampler.Process(slice));
        }

        Assert.Equal(whole.Length, chunked.Count);
        for (var i = 0; i < whole.Length; i++)
            Assert.Equal(whole[i], chunked[i], precision: 6);

        // A 12 kHz tone (above 8 kHz Nyquist at 16 kHz output) must be strongly attenuated (> 40 dB).
        var aliasTone = new float[rate / 2];
        for (var i = 0; i < aliasTone.Length; i++)
            aliasTone[i] = MathF.Sin(2 * MathF.PI * 12000f * i / rate);
        var filtered = new Flora.Audio.Resampler(rate, 16000).Process(aliasTone);
        // Skip initial filter transient (~20 samples)
        double rms = Math.Sqrt(filtered.Skip(32).Select(v => (double)v * v).Average());
        Assert.True(rms < 0.01, $"Expected >40 dB stopband attenuation for 12 kHz tone, got RMS {rms:F4}");
    }

    [Fact]
    public void FindSmartCutPrefersSentenceEndAndIgnoresTrailingEndOfClipPeriod()
    {
        const int rate = 16000;
        // 12 s clip: sentence end at ~6.0s, and a fake end-of-clip period at 11.5s (within trailing 0.8s margin).
        var rec = new Flora.Speech.Recognized(
            "Last year they announced H2C. And it used a vortec. nozzle",
            "en",
            ["Last", "year", "they", "announced", "H2C", ".", "And", "it", "used", "a", "vortec", ".", "nozzle"],
            [0.5f, 1.0f, 1.5f, 2.5f, 5.2f, 5.8f, 6.2f, 7.0f, 8.0f, 9.5f, 11.2f, 11.4f, 11.6f]);

        var cut = Flora.Speech.ListenEngine.FindSmartCut(rec, 12 * rate, rate);
        Assert.NotNull(cut);
        Assert.True(cut!.Value.IsSentence);
        Assert.Equal("Last year they announced H2C.", rec.Text[..cut.Value.Chars]);
        // Midpoint between '.' (5.8s) and 'And' (6.2s) = 6.0s
        Assert.InRange(cut.Value.CutSamples, (int)(5.95 * rate), (int)(6.05 * rate));
    }

    [Fact]
    public void FindEnergyValleyPicksQuietestPauseInTrailingWindow()
    {
        const int rate = 16000;
        var audio = new float[12 * rate];
        for (var i = 0; i < audio.Length; i++)
            audio[i] = 0.3f * MathF.Sin(2 * MathF.PI * 300f * i / rate);
        // Carve a 200 ms quiet pause centered at 10.2 s (inside trailing 3.5 s search window [8.5s..11.65s]).
        for (var i = (int)(10.1 * rate); i < (int)(10.3 * rate); i++)
            audio[i] = 0.001f;

        var cut = Flora.Speech.ListenEngine.FindEnergyValley(audio, rate);
        Assert.InRange(cut, (int)(10.12 * rate), (int)(10.28 * rate));
    }
}
