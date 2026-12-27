using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Flora.Audio;
using Flora.Speech;

namespace Flora.Tests;

public class Wave2VisualCraftTests
{
    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "Flora.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new DirectoryNotFoundException("Flora.sln not found above " + AppContext.BaseDirectory);
    }

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void AudioLevels_ComputeRms_Normalized_And_StepDamped_AreAccurate()
    {
        Assert.Equal(0f, AudioLevels.ComputeRms(ReadOnlySpan<float>.Empty));
        Assert.Equal(0f, AudioLevels.ComputeRms([0f, 0f, float.NaN]));

        var full = AudioLevels.ComputeRms([1f, -1f, 1f, -1f]);
        Assert.InRange(full, 0.99f, 1f);

        var half = AudioLevels.ComputeRms([0.5f, -0.5f, 0.5f, -0.5f]);
        Assert.InRange(half, 0.49f, 0.51f);

        Assert.Equal(0.0, AudioLevels.ToNormalized(0f));
        Assert.Equal(0.0, AudioLevels.ToNormalized(0.0001f));
        Assert.InRange(AudioLevels.ToNormalized(0.5f), 0.85, 0.95);
        Assert.Equal(1.0, AudioLevels.ToNormalized(1.0f));

        var attacked = AudioLevels.StepDamped(0.0, 0.5f, active: true);
        Assert.True(attacked > 0.4);
        var decayed = AudioLevels.StepDamped(attacked, 0f, active: false);
        Assert.True(decayed < attacked);
        Assert.Equal(0.0, AudioLevels.StepDamped(0.005, 0f, active: false));
    }

    [Fact]
    public void MeetingController_HasLockFreeAudioLevelsSnapshot()
    {
        var mc = Read("src", "Flora.Core", "MeetingController.cs");
        Assert.Contains("public AudioLevels CurrentAudioLevels =>", mc);
        Assert.Contains("Volatile.Read(ref pcRms)", mc);
        Assert.Contains("Volatile.Read(ref micRms)", mc);
        Assert.Contains("Volatile.Write(ref pcRms", mc);
        Assert.Contains("Volatile.Write(ref micRms", mc);
        Assert.DoesNotContain("lock (audioLevel", mc);
    }

    [Fact]
    public void MeetingController_UpdateAudioLevel_PopulatesCurrentAudioLevels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "flora-w2m2-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(Path.Combine(tempDir, "store"));
            var settings = new AppSettings();
            var ai = new AiClient();
            var translator = new TranslationService(ai);
            var notes = new NotesEngine(ai, store);
            using var listen = new ListenEngine(null!, new ModelStore(Path.Combine(tempDir, "models")));
            var controller = new MeetingController(settings, store, translator, notes, listen, () => ["zh-CN"]);

            Assert.Equal(0f, controller.CurrentAudioLevels.PcRms);
            Assert.Equal(0f, controller.CurrentAudioLevels.MicRms);

            controller.UpdateAudioLevel(0, [0.5f, -0.5f, 0.5f, -0.5f]);
            controller.UpdateAudioLevel(1, [0.25f, -0.25f]);

            var levels = controller.CurrentAudioLevels;
            Assert.InRange(levels.PcRms, 0.49f, 0.51f);
            Assert.InRange(levels.MicRms, 0.24f, 0.26f);
            Assert.True(levels.TimestampTicks > 0);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReadingScale_UsesFluidBodyFontSize_And_165LineHeight_WithoutScaleTransform()
    {
        var winScale = Read("src", "Flora", "ReadingScale.cs");
        Assert.Contains("BodyFontSize", winScale);
        Assert.Contains("BodyLineHeight", winScale);
        Assert.Contains("1.65", winScale);
        Assert.Contains("Math.Clamp(Math.Round(14.0 * f, 1), 14.0, 24.0)", winScale);

        var macScale = Read("src", "Flora.Mac", "ReadingScale.cs");
        Assert.Contains("BodyFontSize", macScale);
        Assert.Contains("BodyLineHeight", macScale);
        Assert.Contains("1.65", macScale);
        Assert.Contains("Math.Clamp(Math.Round(14.0 * f, 1), 14.0, 24.0)", macScale);

        Assert.DoesNotContain("ReadingTransform", Read("src", "Flora", "App.xaml"));
        Assert.DoesNotContain("ReadingTransform", Read("src", "Flora", "MainWindow.xaml"));
        Assert.DoesNotContain("ReadingTransform", Read("src", "Flora", "NotesWindow.xaml"));
        Assert.DoesNotContain("LayoutTransformControl", Read("src", "Flora.Mac", "LivePanel.axaml"));
        Assert.DoesNotContain("LayoutTransformControl", Read("src", "Flora.Mac", "RecordsWindow.axaml"));
    }

    [Fact]
    public void SpeakerTimelineView_HasBounded60To96PillButtons_LightTicks_And_Playhead()
    {
        var xaml = Read("src", "Flora", "SpeakerTimelineView.xaml");
        var cs = Read("src", "Flora", "SpeakerTimelineView.xaml.cs");

        Assert.Contains("TickRuler", xaml);
        Assert.Contains("PlayheadLine", xaml);
        Assert.Contains("CornerRadius=\"999\"", xaml);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", xaml);
        Assert.Contains("MinBinCount = 60", cs);
        Assert.Contains("MaxBinCount = 96", cs);
        Assert.Contains("ComputeBinCount", cs);
        Assert.Contains("SetPlayhead", cs);
        Assert.Contains("PillSegmentTemplate", cs);
        Assert.Contains("new CornerRadius(999)", cs);
        Assert.Contains("AutomationProperties.SetName", cs);
    }

    [Fact]
    public void UnifiedIcons_And_TranslucentSubtitleHighlight_FollowSpec()
    {
        var icons = Read("src", "Flora", "FloraIcons.cs");
        Assert.Contains("DefaultStrokeThickness = 1.5", icons);
        Assert.Contains("PenLineCap.Round", icons);

        var macIcons = Read("src", "Flora.Mac", "Icons.cs");
        Assert.Contains("MenuBar(bool live", macIcons);
        Assert.Contains("18", macIcons);

        var winSub = Read("src", "Flora", "SubtitleWindow.xaml");
        Assert.Contains("SubtitleTopHighlight", winSub);
        Assert.DoesNotContain("DWMWA_SYSTEMBACKDROP_TYPE", Read("src", "Flora", "SubtitleWindow.xaml.cs"));

        var macSub = Read("src", "Flora.Mac", "SubtitleWindow.axaml");
        Assert.Contains("SubtitleTopHighlight", macSub);

        var andSub = Read("src", "Flora.Android", "Platform", "FloatingSubtitleOverlay.cs");
        Assert.Contains("flora_subtitle_top_highlight", andSub);

        var tokens = Read("src", "Flora.Core", "Design", "tokens.json");
        Assert.Contains("\"SubtitleTopHighlight\"", tokens);
    }

    [Fact]
    public void Timestamps_UseTabularNumerals_AcrossPlatforms()
    {
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", Read("src", "Flora", "NotesWindow.xaml"));
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", Read("src", "Flora", "MainWindow.xaml"));
        Assert.Contains("FontFeatures=\"tnum\"", Read("src", "Flora.Mac", "LivePanel.axaml"));
        Assert.Contains("FontFeatures=\"tnum\"", Read("src", "Flora.Mac", "RecordsWindow.axaml"));
        Assert.Contains("android:fontFeatureSettings=\"tnum\"", Read("src", "Flora.Android", "Resources", "layout", "item_session_card.xml"));
        Assert.Contains("android:fontFeatureSettings=\"tnum\"", Read("src", "Flora.Android", "Resources", "layout", "item_detail_line.xml"));
    }
}
