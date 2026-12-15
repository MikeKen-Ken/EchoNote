using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public class AndroidThemeTests
{
    private static string AndroidProject()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "Flora.Android");
            if (File.Exists(Path.Combine(project, "Flora.Android.csproj"))) return project;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora.Android in the checkout.");
    }

    [Fact]
    public void DynamicSurfacesAvoidFixedWhiteBackgrounds()
    {
        // White foregrounds on photos and filled primary buttons are intentional.
        var whiteBackground = new Regex(
            @"\b(?:SetBackgroundColor|SetCardBackgroundColor|SetColor|SetStroke|MakeRounded|BackgroundTintList)\b[^;]*?\bColor\s*\.\s*White\b");
        var ui = Path.Combine(AndroidProject(), "UI");
        var offenders = Directory.EnumerateFiles(ui, "*.cs", SearchOption.AllDirectories)
            .SelectMany(path => whiteBackground.Matches(File.ReadAllText(path))
                .Select(match => $"{Path.GetFileName(path)}: {match.Value}"));
        Assert.Empty(offenders);
    }

    [Fact]
    public void DynamicSurfaceColorsHaveDayAndNightVariants()
    {
        var resources = Path.Combine(AndroidProject(), "Resources");
        Dictionary<string, string> Colors(string folder) =>
            XDocument.Load(Path.Combine(resources, folder, "colors.xml")).Root!.Elements("color")
                .ToDictionary(c => c.Attribute("name")!.Value, c => c.Value);

        var day = Colors("values");
        var night = Colors("values-night");
        foreach (var name in new[] { "flora_surface", "flora_ground", "flora_line_strong", "flora_ink",
                     "flora_primary_soft", "flora_primary_soft_border", "flora_on_air_soft", "flora_on_air_border" })
            Assert.NotEqual(day[name], night[name]);
    }
}
