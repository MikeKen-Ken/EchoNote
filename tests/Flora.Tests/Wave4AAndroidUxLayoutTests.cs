using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave4AAndroidUxLayoutTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    private static string AndroidDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "Flora.Android");
            if (File.Exists(Path.Combine(project, "Flora.Android.csproj"))) return project;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora.Android in the checkout.");
    }

    private static string Read(params string[] rel) => File.ReadAllText(Path.Combine([AndroidDir(), .. rel]));

    [Fact]
    public void MeetingForegroundServiceAndLiveFragment_HandleRecordingVsBackgroundTaskConflict()
    {
        var fgs = Read("Platform", "MeetingForegroundService.cs");
        Assert.Contains("public static bool IsBackgroundTaskRunning", fgs);
        Assert.Contains("public static bool IsRecordingOrStarting", fgs);
        Assert.Contains("public static string? ActiveBackgroundTaskTitle", fgs);
        Assert.Contains("public static void CancelBackgroundTasks(Context context)", fgs);
        Assert.Contains("public static bool RunBackgroundTask(", fgs);
        Assert.Contains("会议录音进行中，无法同时导入音视频，请结束录音后重试", fgs);

        var live = Read("UI", "LiveFragment.cs");
        Assert.Contains("MeetingForegroundService.IsBackgroundTaskRunning", live);
        Assert.Contains("CancelBackgroundAndStart", live);
        Assert.Contains("PocketRecorder.Active", live);
    }

    [Fact]
    public void SessionDetailActivity_AppliesDisplayCutoutImeAndLandscapeHeaderCollapse()
    {
        var xml = Read("Resources", "layout", "activity_session_detail.xml");
        Assert.Contains("android:id=\"@+id/detailCollapseHeaderBtn\"", xml);
        Assert.Contains("android:id=\"@+id/detailActionsRow\"", xml);

        var cs = Read("UI", "SessionDetailActivity.cs");
        Assert.Contains("WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout()", cs);
        Assert.Contains("WindowInsetsCompat.Type.Ime()", cs);
        Assert.Contains("ApplyOrientationDensity", cs);
        Assert.Contains("OnConfigurationChanged", cs);
        Assert.Contains("UpdateHeaderCollapsedUi", cs);
    }

    [Fact]
    public void StandardAndroidActivities_UseEdgeToEdgeHelperAndAdjustResize()
    {
        foreach (var file in new[]
        {
            "AiProvidersActivity.cs",
            "AskMeetingActivity.cs",
            "GlossaryActivity.cs",
            "MeetingCameraActivity.cs",
            "SetupActivity.cs",
            "TemplatesActivity.cs",
            "TodoCenterActivity.cs",
            "CloudSyncActivity.cs",
            "PocketActivity.cs",
        })
        {
            var cs = Read("UI", file);
            Assert.Contains("EdgeToEdgeHelper.Apply(", cs);
            Assert.DoesNotContain("IOnApplyWindowInsetsListener", cs);
        }

        var todo = Read("UI", "TodoCenterActivity.cs");
        Assert.Contains("WindowSoftInputMode = SoftInput.AdjustResize", todo);

        var manifest = XDocument.Load(Path.Combine(AndroidDir(), "AndroidManifest.xml"));
        var pocket = manifest.Descendants("activity")
            .Single(e => (string?)e.Attribute(Android + "name") == "app.echonote.mobile.UI.PocketActivity");
        Assert.Equal("adjustResize", (string?)pocket.Attribute(Android + "windowSoftInputMode"));
    }
}
