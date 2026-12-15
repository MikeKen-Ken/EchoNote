using System.Buffers.Binary;
using Flora.Audio;
using Flora.Speech;
using NAudio.Wave;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class WindowsPlatformTests : IDisposable
{
    private readonly string originalRoaming = Paths.Roaming;
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    private readonly Func<Dictionary<string, string>> originalMeetingApps = MeetingController.DefaultMeetingApps;
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "flora-win-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Paths.Roaming = originalRoaming;
        AIKey.Backend = originalBackend;
        MeetingController.DefaultMeetingApps = originalMeetingApps;
        if (Directory.Exists(tempDir))
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ModuleInitializerRegistersDpapiKeyStoreAndMicUsers()
    {
        WindowsPlatform.EnsureRegistered();
        Assert.IsType<DpapiKeyStore>(AIKey.Backend);
        Assert.Equal((Func<Dictionary<string, string>>)MicUsers.InCall, MeetingController.DefaultMeetingApps);
    }

    [Fact]
    public void WeComMicUsePromptsOnceAndFollowsHangup()
    {
        var app = MicUsers.Match("D:#Apps#WXWork#WXWork.exe", packaged: false);
        Assert.Equal(("wxwork.exe", "企业微信"), app);
        var active = new Dictionary<string, string> { [app!.Value.Id] = app.Value.Name };
        var idle = new Dictionary<string, string>();
        var start = new MeetingStartWatch();
        var t = DateTime.UnixEpoch;
        Assert.Null(start.Tick(t, active, false, true));
        Assert.Null(start.Tick(t.AddSeconds(4), active, false, true));
        Assert.Equal(("wxwork.exe", "企业微信"), start.Tick(t.AddSeconds(6), active, false, true));
        Assert.Null(start.Tick(t.AddSeconds(12), active, false, true));

        var end = new MeetingEndWatch(new(), t);
        Assert.Null(end.Tick(t, active, said: true));
        Assert.Null(end.Tick(t.AddSeconds(1), idle, said: true));
        Assert.Null(end.Tick(t.AddSeconds(10), active, said: true));
        Assert.Null(end.Waiting);
        Assert.Null(end.Tick(t.AddSeconds(20), idle, said: true));
        Assert.Equal(new MeetingEndWatch.Reason.AppLeft("企业微信"), end.Tick(t.AddSeconds(50), idle, said: true));
    }

    [Fact]
    public void MicUsersDistinguishesDesktopNamesFromPackagePrefixes()
    {
        Assert.Equal(("weixin.exe", "微信"), MicUsers.Match("D:#Weixin#Weixin.exe", false));
        Assert.Equal(("wechat.exe", "微信"), MicUsers.Match("WeChat.exe", false));
        Assert.Equal(("msteams_123", "Teams"), MicUsers.Match("MSTeams_123", true));
        Assert.Null(MicUsers.Match("D:#WXWork.exe#unrelated.exe", false));
        Assert.Null(MicUsers.Match("WXWork.exe.bak", false));
        Assert.Null(MicUsers.Match("WXWork.exe_123", true));
    }

    [Fact]
    public void DpapiKeyStoreRoundTripsEncryptsAndHandlesInvalidFiles()
    {
        Paths.Roaming = tempDir;
        var store = new DpapiKeyStore();
        AIKey.Backend = store;

        Assert.Null(AIKey.Read("deepseek"));
        Assert.True(AIKey.Save("deepseek", "sk-win-dpapi-secret"));
        Assert.Equal("sk-win-dpapi-secret", AIKey.Read("deepseek"));

        var keyFile = Path.Combine(tempDir, "keys", "deepseek.key");
        Assert.True(File.Exists(keyFile));
        Assert.DoesNotContain("sk-win-dpapi-secret", File.ReadAllText(keyFile));

        // Corrupt bytes must not throw through AIKey.Read; returns null safely.
        File.WriteAllBytes(keyFile, [1, 2, 3, 4, 5]);
        AIKey.Backend = store; // clear cache
        Assert.Null(AIKey.Read("deepseek"));

        AIKey.Remove("deepseek");
        Assert.False(File.Exists(keyFile));
        Assert.Null(AIKey.Read("deepseek"));
    }

    [Fact]
    public void ResamplerToMonoFloatConvertsPcm16Pcm32AndFloat32()
    {
        // Stereo 16-bit PCM: (+16384, -8192) => average +4096 / 32768 = 0.125f
        var pcm16 = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(0, 2), 16384);
        BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(2, 2), -8192);
        var m16 = Resampler.ToMonoFloat(pcm16, channels: 2, bitsPerSample: 16, isFloat: false);
        Assert.Single(m16);
        Assert.Equal(4096f / 32768f, m16[0], 5);

        // Mono 32-bit PCM: +0.5f
        var pcm32 = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32, 1 << 30);
        var m32 = Resampler.ToMonoFloat(pcm32, channels: 1, bitsPerSample: 32, isFloat: false);
        Assert.Single(m32);
        Assert.Equal(0.5f, m32[0], 5);

        // Stereo 32-bit IEEE float: (0.25f, 0.75f) => 0.5f
        var flt = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(flt.AsSpan(0, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(flt.AsSpan(4, 4), 0.75f);
        var mf = Resampler.ToMonoFloat(flt, channels: 2, bitsPerSample: 32, isFloat: true);
        Assert.Single(mf);
        Assert.Equal(0.5f, mf[0], 5);

        Assert.Throws<ArgumentOutOfRangeException>(() => Resampler.ToMonoFloat(pcm16, 0, 16, false));
        Assert.Throws<NotSupportedException>(() => Resampler.ToMonoFloat(pcm16, 1, 24, false));
    }

    [Fact]
    public void WaveFormatExtensionsMatchPureConverter()
    {
        var floatFmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        // NAudio's WaveFormatExtensible(rate, 32, ch) uses KSDATAFORMAT_SUBTYPE_IEEE_FLOAT.
        var extFloatFmt = new WaveFormatExtensible(48000, 32, 2);
        var pcm32Fmt = new WaveFormat(48000, 32, 1);
        var pcm16Fmt = new WaveFormat(16000, 16, 1);

        var flt = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(flt.AsSpan(0, 4), -0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(flt.AsSpan(4, 4), 0.5f);
        Assert.Equal([0f], floatFmt.ToMonoFloat(flt, flt.Length));
        Assert.Equal([0f], extFloatFmt.ToMonoFloat(flt, flt.Length));

        var pcm32 = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32, 1 << 30);
        Assert.Equal([0.5f], pcm32Fmt.ToMonoFloat(pcm32, pcm32.Length));

        var pcm16 = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(pcm16, 16384);
        Assert.Equal([0.5f], pcm16Fmt.ToMonoFloat(pcm16, pcm16.Length));
    }

    [Fact]
    public async Task FileSourceDecodesTemporaryWavFileAndSignalsFinished()
    {
        Directory.CreateDirectory(tempDir);
        var wavPath = Path.Combine(tempDir, "sample.wav");
        using (var writer = new Pcm16WavWriter(wavPath, Recognizer.SampleRate))
        {
            writer.Write(Enumerable.Repeat(0.25f, Recognizer.SampleRate / 5).ToArray());
        }

        using var source = new FileSource(wavPath, realTime: false);
        var totalSamples = 0;
        string? error = null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.Samples += chunk => Interlocked.Add(ref totalSamples, chunk.Length);
        source.Failed += m => { error = m; finished.TrySetResult(); };
        source.Finished += () => finished.TrySetResult();

        source.Start();
        var done = await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(finished.Task, done);
        Assert.Null(error);
        Assert.True(totalSamples >= Recognizer.SampleRate / 5);
    }
}
