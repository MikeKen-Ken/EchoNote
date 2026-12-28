using Xunit;

namespace Flora.Tests;

[Collection("AI key store")]
public sealed class Wave41ModuleCTests : IDisposable
{
    private readonly string origRoaming = Paths.Roaming;
    private readonly string origLocal = Paths.Local;
    private readonly string tempRoot;

    public Wave41ModuleCTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), $"flora-w41-c-{Guid.NewGuid():N}");
        var roaming = Path.Combine(tempRoot, "roaming");
        var local = Path.Combine(tempRoot, "local");
        Directory.CreateDirectory(roaming);
        Directory.CreateDirectory(local);
        Paths.Roaming = roaming;
        Paths.Local = local;
    }

    public void Dispose()
    {
        Paths.Roaming = origRoaming;
        Paths.Local = origLocal;
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void AppSettings_PrivacyAndKeepAudio_DefaultsAndPersistenceRoundTrip()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.KeepAudio);
        Assert.True(defaults.HideFromCaptures);
        Assert.Equal(30, defaults.AudioRetentionDays);
        Assert.False(defaults.AndroidFloatingSubtitles);

        defaults.KeepAudio = true;
        defaults.HideFromCaptures = false;
        Assert.True(defaults.TrySave());

        var reloaded = AppSettings.Load();
        Assert.True(reloaded.KeepAudio);
        Assert.False(reloaded.HideFromCaptures);
    }

    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(false, true, false, false, true)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, false, false, false, false)]
    public void PrivacyUxPolicies_WindowsTodosPrivacySensitive_CoversAllSubTabsAndFollowup(
        bool isTodosTab,
        bool isFollowupTab,
        bool isConfirmedTab,
        bool followupPrivacyActive,
        bool expected)
    {
        Assert.Equal(expected, PrivacyUxPolicies.IsWindowsTodosPrivacySensitive(
            isTodosTab, isFollowupTab, isConfirmedTab, followupPrivacyActive));
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(false, true, false, false, false, true)]
    [InlineData(false, false, true, false, false, true)]
    [InlineData(false, false, false, true, false, true)]
    [InlineData(false, false, false, false, true, true)]
    [InlineData(true, true, true, true, true, true)]
    public void PrivacyUxPolicies_MacRecordsPrivacySensitive_IdleShareableAndSensitiveHidden(
        bool isListening,
        bool closeoutVisible,
        bool inlineEditOpen,
        bool askWindowOpen,
        bool speakersWindowOpen,
        bool expected)
    {
        Assert.Equal(expected, PrivacyUxPolicies.IsMacRecordsPrivacySensitive(
            isListening, closeoutVisible, inlineEditOpen, askWindowOpen, speakersWindowOpen));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void PrivacyUxPolicies_ShouldInheritCaptureProtection_RespectsFlagAndOwnerState(
        bool hideFromCaptures,
        bool ownerIsFloatingOrSensitive,
        bool expected)
    {
        Assert.Equal(expected, PrivacyUxPolicies.ShouldInheritCaptureProtection(
            hideFromCaptures, ownerIsFloatingOrSensitive));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void PrivacyUxPolicies_ShouldSecureOverlay_MapsAndroidOptInFlag(
        bool blockScreenCapture,
        bool expected)
    {
        Assert.Equal(expected, PrivacyUxPolicies.ShouldSecureOverlay(blockScreenCapture));
    }

    [Theory]
    [InlineData(false, 0.0, false)]
    [InlineData(false, 30.0, false)]
    [InlineData(false, 30.001, false)]
    [InlineData(false, 120.0, false)]
    [InlineData(true, -1.0, false)]
    [InlineData(true, 0.0, false)]
    [InlineData(true, 29.999, false)]
    [InlineData(true, 30.0, false)]
    [InlineData(true, 30.001, true)]
    [InlineData(true, 31.0, true)]
    [InlineData(true, 120.0, true)]
    public void PrivacyUxPolicies_ShouldConfirmStop_EnforcesStrict30SecondBoundary(
        bool isListening,
        double elapsedSeconds,
        bool expected)
    {
        Assert.Equal(30.0, PrivacyUxPolicies.StopConfirmThresholdSeconds);
        Assert.Equal(expected, PrivacyUxPolicies.ShouldConfirmStop(isListening, elapsedSeconds));
    }
}
