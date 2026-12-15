using Flora.Audio;
using Flora.Speak;

namespace Flora.Tests;

/// The macOS platform (built and run only on a Mac). Capture itself needs the user's permission
/// and real devices, so it is checked by hand with flora-cli, not here.
[Collection("AI key store")]
public sealed class MacPlatformTests : IDisposable
{
    private readonly string originalRoaming = Paths.Roaming;
    private readonly string originalLocal = Paths.Local;
    private readonly IKeyStore? originalBackend = AIKey.Backend;
    // A Keychain service of its own, so the app's real keys are never touched.
    private readonly KeychainKeyStore keychain = new("app.echonote.desktop.tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Paths.Roaming = originalRoaming;
        Paths.Local = originalLocal;
        AIKey.Backend = originalBackend;
        keychain.Remove("a");
        keychain.Remove("b");
    }

    [Fact]
    public void MeetingAppsAreKnownByBundleIdIncludingTheirHelpers()
    {
        Assert.Equal(("us.zoom", "Zoom"), MacMicUsers.Match("us.zoom.xos"));
        Assert.Equal(("com.tencent.meeting", "腾讯会议"), MacMicUsers.Match("com.tencent.meeting"));
        Assert.Equal(("com.electron.lark", "Lark"), MacMicUsers.Match("com.electron.lark.helper"));
        Assert.Equal(("com.alibaba.dingtalkmac", "钉钉"), MacMicUsers.Match("com.alibaba.DingTalkMac"));
        Assert.Equal(("com.microsoft.teams", "Teams"), MacMicUsers.Match("com.microsoft.teams2"));
        Assert.Null(MacMicUsers.Match("com.google.Chrome"));
        Assert.Null(MacMicUsers.Match("com.tencent.qq"));
        // The live list: no permission needed, and only meeting apps in it.
        Assert.All(MacMicUsers.InCall().Values, name => Assert.Contains(name, MacMicUsers.MeetingApps.Values));
    }

    [Fact]
    public void ImportedMediaDecodesTo16kMonoWav()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flora-decode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var aiff = Path.Combine(dir, "s.aiff");
            var m4a = Path.Combine(dir, "s.m4a");
            System.Diagnostics.Process.Start("/usr/bin/say", ["-o", aiff, "testing the import"])!.WaitForExit();
            System.Diagnostics.Process.Start("/usr/bin/afconvert", ["-f", "m4af", "-d", "aac", aiff, m4a])!.WaitForExit();
            foreach (var file in new[] { aiff, m4a })
            {
                var wav = Audio.MacMediaDecoder.ToWav16k(file);
                try
                {
                    var bytes = File.ReadAllBytes(wav);
                    Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                    Assert.Equal(1, BitConverter.ToInt16(bytes, 22));
                    Assert.Equal(16000, BitConverter.ToInt32(bytes, 24));
                    Assert.InRange(Audio.MacMediaDecoder.Seconds(wav), 0.5, 5);
                }
                finally { File.Delete(wav); }
            }
            File.WriteAllText(Path.Combine(dir, "x.mp3"), "not audio");
            Assert.ThrowsAny<InvalidDataException>(() => Audio.MacMediaDecoder.ToWav16k(Path.Combine(dir, "x.mp3")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task VideoLinksMustBeWebAddresses()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Flora.Speech.MacVideoDownload.Download("file:///etc/passwd", Path.GetTempPath(), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Flora.Speech.MacVideoDownload.Download("--exec x", Path.GetTempPath(), CancellationToken.None));
        Assert.True(Flora.Speech.VideoLinkErrors.ShouldRetryDirect(new Uri("https://b23.tv/x"), "HTTP Error 412"));
        Assert.DoesNotContain("secret", Flora.Speech.VideoLinkErrors.FailureMessage("https://a.example/?k=secret HTTP Error 403"));
    }

    [Fact]
    public void LoginItemOpensTheAppInTheBackground()
    {
        var plist = Path.Combine(Path.GetTempPath(), "flora-login-" + Guid.NewGuid().ToString("N") + ".plist");
        try
        {
            File.WriteAllText(plist, MacLoginItem.Plist("/Applications/A & B/Flora.app"));
            var lint = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/plutil", ["-lint", plist]) { RedirectStandardOutput = true })!;
            lint.WaitForExit();
            Assert.Equal(0, lint.ExitCode);
            var text = File.ReadAllText(plist);
            Assert.Contains("<string>/Applications/A &amp; B/Flora.app</string>", text);
            Assert.Contains("<string>--background</string>", text);
            Assert.Contains("<string>app.echonote.desktop</string>", text);
        }
        finally { File.Delete(plist); }
        // The test host isn't an app bundle: nothing to start at login.
        Assert.Null(MacLoginItem.AppPath());
    }

    [Fact]
    public void MeetingsFollowTheMeetingAppsInACall()
    {
        var before = MeetingController.DefaultMeetingApps;
        try
        {
            MeetingController.DefaultMeetingApps = () => new();
            MacPlatform.Apply();
            Assert.Equal((Func<Dictionary<string, string>>)MacMicUsers.InCall, MeetingController.DefaultMeetingApps);
        }
        finally { MeetingController.DefaultMeetingApps = before; }
    }

    [Fact]
    public void FilesGoToApplicationSupportWithLocalApart()
    {
        Paths.Roaming = MacPlatform.DefaultRoaming;
        Paths.Local = MacPlatform.DefaultLocal;
        AIKey.Backend = null;
        MacPlatform.Apply();
        var support = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        Assert.Equal(Path.Combine(support, "Flora"), Paths.Roaming);
        Assert.Equal(Path.Combine(support, "Flora", "Local"), Paths.Local);
        Assert.NotEqual(Paths.Roaming, Paths.Local);
        var store = Assert.IsType<KeychainKeyStore>(AIKey.Backend);
        Assert.Equal(KeychainKeyStore.DefaultService, store.Service);
    }

    [Fact]
    public void AHostsOwnPathsAndKeyStoreAreKept()
    {
        var mine = new FolderKeyStore();
        Paths.Roaming = "/tmp/flora-host-roaming";
        Paths.Local = "/tmp/flora-host-local";
        AIKey.Backend = mine;
        MacPlatform.Apply();
        Assert.Equal("/tmp/flora-host-roaming", Paths.Roaming);
        Assert.Equal("/tmp/flora-host-local", Paths.Local);
        Assert.Same(mine, AIKey.Backend);
    }

    [Fact]
    public void KeychainKeepsOneKeyPerServiceAndForgetsIt()
    {
        Assert.Null(keychain.Read("a"));
        Assert.True(keychain.Save("a", "sk-aaa"));
        Assert.True(keychain.Save("b", "sk-bbb"));
        Assert.Equal("sk-aaa", keychain.Read("a"));
        Assert.Equal("sk-bbb", keychain.Read("b"));
        Assert.True(keychain.Save("a", " sk-new "));
        Assert.Equal("sk-new", keychain.Read("a"));
        keychain.Remove("a");
        keychain.Remove("a");
        Assert.Null(keychain.Read("a"));
        Assert.Equal("sk-bbb", keychain.Read("b"));
    }

    [Fact]
    public void ListsMicrophonesWithAtMostOneDefault()
    {
        // A CI machine may have none; whatever is listed must be usable as ListenMicId.
        var inputs = MacAudioDevices.Inputs();
        Assert.All(inputs, d => Assert.False(string.IsNullOrWhiteSpace(d.Id)));
        Assert.True(inputs.Count(d => d.IsDefault) <= 1);
    }

    [Fact]
    public void CaptureIsResampledTo16kAndFollowsARateChange()
    {
        using var source = new MacLoopbackSource();
        var got = new List<float[]>();
        source.Samples += got.Add;
        source.Deliver(new float[4800], 48000);   // 100 ms at 48 kHz
        source.Deliver(new float[4410], 44100);   // headphones at 44.1 kHz: 100 ms again
        Assert.Equal(44100, source.DeviceRate);
        Assert.Equal(4800 + 4410, source.FramesIn);
        Assert.InRange(got.Sum(c => c.Length), 3100, 3300);
    }

    [Fact]
    public void StartFailuresSayWhatTheUserCanDo()
    {
        Assert.Equal(MacCaptureFailure.None, MacNativeSource.FailureOf(0));
        Assert.Equal(MacCaptureFailure.PermissionDenied, MacNativeSource.FailureOf(0x7065726d));   // 'perm'
        Assert.Equal(MacCaptureFailure.DeviceStuck, MacNativeSource.FailureOf(0x67687374));        // 'ghst'
        Assert.Equal(MacCaptureFailure.Other, MacNativeSource.FailureOf(0x73746f70));              // 'stop'
    }

    [Fact]
    public void AStuckCheckOnAMissingMicrophoneSaysSo()
    {
        Assert.Null(MacAudioDevices.IsStuck("no-such-device-" + Guid.NewGuid().ToString("N")));
        // The default microphone (if any) is answered without starting it, so without permission.
        foreach (var d in MacAudioDevices.Inputs()) Assert.NotNull(MacAudioDevices.IsStuck(d.Id));
    }

    [Fact]
    public void StatusCodesReadLikeMacOSPrintsThem()
    {
        Assert.Equal("'!dev' (560227702)", MacNative.Status(0x21646576));
        Assert.Equal("-50", MacNative.Status(-50));
    }

    [Fact]
    public void ThePlayerLoadsARecordingSeeksAndRefusesAMissingFile()
    {
        var wav = Path.Combine(Path.GetTempPath(), $"flora-player-{Guid.NewGuid():N}.wav");
        try
        {
            // One second of silence, 16 kHz mono 16-bit, as the archive writes when it can't compress.
            using (var w = new BinaryWriter(File.Create(wav)))
            {
                const int rate = 16000, bytes = rate * 2;
                w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
                w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
                w.Write("data"u8); w.Write(bytes); w.Write(new byte[bytes]);
            }
            using var player = new MacAudioPlayer();
            var changes = 0;
            player.StateChanged += () => changes++;
            Assert.False(player.Load(wav + ".missing"));
            Assert.True(player.Load(wav));
            Assert.Equal(wav, player.LoadedPath);
            Assert.InRange(player.DurationSeconds, 0.95, 1.05);
            player.Seek(0.5);
            Assert.InRange(player.PositionSeconds, 0.45, 0.55);
            player.Seek(9);
            Assert.True(player.PositionSeconds < 1);
            Assert.False(player.IsPlaying);
            player.Unload();
            Assert.False(player.IsLoaded);
            Assert.True(changes >= 1);
        }
        finally { File.Delete(wav); }
    }

    // 同声传译

    [Fact]
    public void AWavReadsBackAsItWasWrittenAndStereoBecomesItsFirstChannel()
    {
        byte[] pcm = [1, 0, 2, 0, 0xFF, 0x7F];
        var (back, rate) = Wav.Read(Wav.Build(pcm, 24000));
        Assert.Equal(24000, rate);
        Assert.Equal(pcm, back);

        var stereo = Wav.Build([1, 0, 9, 9, 2, 0, 9, 9], 22050);
        stereo[22] = 2; // channels
        var (left, _) = Wav.Read(stereo);
        Assert.Equal(new byte[] { 1, 0, 2, 0 }, left);
        Assert.Throws<InvalidDataException>(() => Wav.Read([1, 2, 3]));
    }

    [Fact]
    public void TheMacHasAVoiceForChineseAndEnglishAndTheyFitTheirLanguage()
    {
        MacVoices.Refresh();
        var zh = MacVoices.For("zh-CN", null);
        var en = MacVoices.For("en", null);
        Assert.NotNull(zh);
        Assert.NotNull(en);
        Assert.StartsWith("zh-CN", zh!.Language);
        Assert.StartsWith("en-", en!.Language);
        Assert.DoesNotContain(MacVoices.All, v => v.Id.StartsWith("com.apple.speech.synthesis.voice.", StringComparison.Ordinal));
    }

    // AVSpeechSynthesizer hands its audio over on the main thread's run loop, which a test host never
    // runs: checked in the app instead (设置 › 同声传译 › ▶ 试听).
    [Fact(Skip = "needs the app's main run loop")]
    public async Task ASystemVoiceSpeaksA24kWav()
    {
        var platform = new MacSpeakPlatform();
        var wav = await platform.Synthesize("Hello, this is a test.", "en", null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(wav);
        var (pcm, rate) = Wav.Read(wav!);
        Assert.Equal(24000, rate);
        Assert.True(pcm.Length > 24000, $"only {pcm.Length} bytes"); // more than half a second
        Assert.Null(await platform.Synthesize("x", "xx-none", null));
    }

    [Theory]
    [InlineData(SpeakKey.RightCtrl, 61)]
    [InlineData(SpeakKey.RightAlt, 61)]
    [InlineData(SpeakKey.RightCommand, 54)]
    public void TheHoldKeyIsARightHandModifier(SpeakKey key, int keycode) => Assert.Equal(keycode, MacKeyWatch.For(key).Keycode);
}
