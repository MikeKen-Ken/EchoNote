namespace Flora.Tests;

[Collection("AI key store")]
public sealed class LiveUpdateSettingsTests
{
    [Fact]
    public void OneMeetingChoicesDoNotChangeDefaultsOrAuthorizeAnotherService()
    {
        var defaults = new AppSettings { LiveNotes = false, FocusIntervalSeconds = 30, NotesIntervalSeconds = 60 };
        var initial = MeetingUpdates.Defaults;
        var draft = initial.WithFocus("A", 5).WithNotes(15);
        Assert.True(draft.LiveNotes(defaults));
        Assert.Equal(15, draft.NotesInterval(defaults));
        Assert.Equal(5, draft.FocusInterval(defaults));
        Assert.Same(draft, draft.ForTarget("A"));
        Assert.Null(draft.ForTarget("B").ForTarget("A").ApprovedTarget);
        Assert.Equal(15, draft.ForTarget(null).NotesInterval(defaults));
        Assert.Null(draft.WithFocus("A", 0).ApprovedTarget);
        Assert.Null(draft.WithFocus(null, 5).ApprovedTarget);
        Assert.False(initial.LiveNotes(defaults));
        Assert.Equal(30, initial.FocusInterval(defaults));
        Assert.Equal(60, initial.NotesInterval(defaults));
        Assert.Null(initial.ApprovedTarget);
        Assert.False(initial.LiveFocus(defaults));
        Assert.True(draft.LiveFocus(defaults));
        Assert.False(draft.WithFocus("A", 0).LiveFocus(defaults));
        Assert.False(draft.WithFocus("A", 0).ForTarget("B").LiveFocus(defaults));
        defaults.LiveFocus = true;
        Assert.True(initial.LiveFocus(defaults));
        Assert.False(draft.WithFocus("A", 0).LiveFocus(defaults));
        Assert.False(draft.WithFocus("A", 0).ForTarget("B").LiveFocus(defaults));
        defaults.LiveFocus = false;
        defaults.LiveNotes = true;
        Assert.False(draft.WithNotes(0).LiveNotes(defaults));
        Assert.True(initial.LiveNotes(defaults));
        Assert.False(draft.WithNotes(0).AutomaticNotes(defaults));
        var after = draft.WithNotes(MeetingUpdates.AfterMeeting);
        Assert.True(after.AutomaticNotes(defaults));
        Assert.False(after.LiveNotes(defaults));
        defaults.LiveNotes = false;
        Assert.False(initial.AutomaticNotes(defaults));
        Assert.True(after.AutomaticNotes(defaults));
        Assert.True(draft.AutomaticNotes(defaults));
        Assert.Equal("A", draft.WithNotes(0).ApprovedTarget);
    }

    [Fact]
    public void OnlyPublishedIntervalsCanOverrideAnIndividualMeeting()
    {
        var settings = new AppSettings();
        foreach (int n in new[] { 5, 10, 30, 60 })
            Assert.Equal(n, MeetingUpdates.Defaults.WithFocus("A", n).FocusSeconds);
        foreach (int n in new[] { 15, 30, 45, 60, 120 })
            Assert.Equal(n, MeetingUpdates.Defaults.WithNotes(n).NotesSeconds);
        var invalid = MeetingUpdates.Defaults.WithFocus("A", -5).WithNotes(5);
        Assert.Null(invalid.ApprovedTarget);
        Assert.Equal(45, invalid.NotesInterval(settings));
        Assert.Equal(10, invalid.FocusInterval(settings));
    }

    [Fact]
    public void IntervalsAreDeviceLocalAndRollBackWhenStorageFails()
    {
        var original = Paths.Roaming;
        var folder = Directory.CreateTempSubdirectory("flora-intervals-");
        try
        {
            Paths.Roaming = folder.FullName;
            var s = AppSettings.Load();
            Assert.False(s.LiveFocus);
            Assert.Equal((true, 10, 45), (s.LiveNotes, s.FocusIntervalSeconds, s.NotesIntervalSeconds));
            Assert.True(s.TrySaveLiveUpdates(true, 5, 15));
            Assert.True(s.TrySaveLiveUpdates(false, 30, 15));
            s = AppSettings.Load();
            Assert.Equal((false, 30, 15), (s.LiveNotes, s.FocusIntervalSeconds, s.NotesIntervalSeconds));
            Assert.True(s.TrySaveLiveUpdates(true, 5, 15));
            Paths.Roaming = Path.Combine(folder.FullName, "settings.json"); // a file, not a directory
            Assert.False(s.TrySaveLiveUpdates(false, 60, 120));
            Assert.Equal((true, 5, 15), (s.LiveNotes, s.FocusIntervalSeconds, s.NotesIntervalSeconds));
            Paths.Roaming = folder.FullName;
            s = AppSettings.Load();
            Assert.Equal((true, 5, 15), (s.LiveNotes, s.FocusIntervalSeconds, s.NotesIntervalSeconds));
            Assert.True(s.TrySaveLiveUpdates(true, -1, 0));
            s = AppSettings.Load();
            Assert.Equal((10, 45), (s.FocusIntervalSeconds, s.NotesIntervalSeconds));
        }
        finally
        {
            Paths.Roaming = original;
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData(15, 14, 0, false)]
    [InlineData(15, 15, 0, true)]
    [InlineData(45, 44, 0, false)]
    [InlineData(120, 119, 0, false)]
    [InlineData(15, 44, 1, false)]
    [InlineData(15, 45, 1, true)]
    [InlineData(15, 89, 2, false)]
    public void NotesRespectChosenIntervalAndProviderBackoff(int interval, int elapsed, int failures, bool due)
    {
        Assert.Equal(due, NotesEngine.LiveUpdateDue(false, 5, TimeSpan.FromSeconds(elapsed),
            TimeSpan.FromSeconds(interval), failures));
    }
}
