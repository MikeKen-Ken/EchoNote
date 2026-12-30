using System.Text.Json;
using Flora;

namespace Flora.Tests;

public class SettingsTests
{
    public static TheoryData<string> Presets()
    {
        var data = new TheoryData<string>();
        foreach (var p in ProviderPreset.All) data.Add(p.Id);
        return data;
    }

    // Issue #7: a DeepSeek service made settings.json unwritable, so after a restart the services were gone.
    [Theory]
    [MemberData(nameof(Presets))]
    public void ServicesOfEveryPlatformSurviveARestart(string preset)
    {
        var info = ProviderPreset.Find(preset);
        var settings = new AppSettings
        {
            Providers = [new AiProvider { Preset = preset, Name = info.Name, BaseUrl = info.BaseUrl, Model = "m" }],
        };
        settings.ActiveProviderId = settings.Providers[0].Id;

        var json = JsonSerializer.Serialize(settings, Json.Options);
        var back = JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;

        var p = Assert.Single(back.Providers);
        Assert.Equal(settings.ActiveProviderId, back.ActiveProviderId);
        Assert.Equal(preset, p.Preset);
        Assert.Equal(info.BaseUrl, p.BaseUrl);
        Assert.DoesNotContain("\"info\"", json);
    }

    [Fact]
    public void OverlayOpacityDefaultsToOpaqueAndClampsSafely()
    {
        var defaults = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.Equal(1.0, defaults.OverlayOpacity);
        Assert.Equal(0.35, AppSettings.ClampOpacity(0.0));
        Assert.Equal(0.35, AppSettings.ClampOpacity(-0.5));
        Assert.Equal(0.75, AppSettings.ClampOpacity(0.75));
        Assert.Equal(1.0, AppSettings.ClampOpacity(1.5));
        Assert.Equal(1.0, AppSettings.ClampOpacity(double.NaN));
    }

    [Fact]
    public void ThemeDefaultsToSystemAndSurvivesRestart()
    {
        var defaults = JsonSerializer.Deserialize<AppSettings>("{}", Json.Options)!;
        Assert.Equal(ThemeMode.System, defaults.Theme);

        foreach (var mode in new[] { ThemeMode.System, ThemeMode.Light, ThemeMode.Dark })
        {
            var settings = new AppSettings { Theme = mode };
            var json = JsonSerializer.Serialize(settings, Json.Options);
            var back = JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;
            Assert.Equal(mode, back.Theme);
        }

        Assert.Equal(ThemeMode.Light, AppSettings.NextTheme(ThemeMode.System));
        Assert.Equal(ThemeMode.Dark, AppSettings.NextTheme(ThemeMode.Light));
        Assert.Equal(ThemeMode.System, AppSettings.NextTheme(ThemeMode.Dark));

        Assert.Equal(ThemeMode.Light, AppSettings.ParseTheme("light"));
        Assert.Equal(ThemeMode.Dark, AppSettings.ParseTheme("DARK"));
        Assert.Equal(ThemeMode.System, AppSettings.ParseTheme("system"));
        Assert.Equal(ThemeMode.System, AppSettings.ParseTheme(null));
    }

    [Fact]
    public void LiveFocusDefaultsToOnAndSurvivesRestart()
    {
        var defaults = JsonSerializer.Deserialize<AppSettings>("{}", Json.Options)!;
        Assert.True(defaults.LiveFocus);

        var off = new AppSettings { LiveFocus = false };
        var json = JsonSerializer.Serialize(off, Json.Options);
        var back = JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;
        Assert.False(back.LiveFocus);
    }
}
