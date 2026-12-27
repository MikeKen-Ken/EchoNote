using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave2BWinUxTests
{
    private static string FloraDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var project = Path.Combine(dir.FullName, "src", "Flora");
            if (File.Exists(Path.Combine(project, "Flora.csproj"))) return project;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora in the checkout.");
    }

    private static string Read(string fileName) => File.ReadAllText(Path.Combine(FloraDir(), fileName));

    [Fact]
    public void MainWindowXaml_IsValidXml_AndContainsAllWave2BControls()
    {
        var xamlPath = Path.Combine(FloraDir(), "MainWindow.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // 1. Root Window drag-and-drop & overlay.
        var root = doc.Root!;
        Assert.Equal("True", (string?)root.Attribute("AllowDrop"));
        Assert.Equal("MainWindow_DragEnter", (string?)root.Attribute("PreviewDragEnter"));
        Assert.Equal("MainWindow_DragOver", (string?)root.Attribute("PreviewDragOver"));
        Assert.Equal("MainWindow_DragLeave", (string?)root.Attribute("PreviewDragLeave"));
        Assert.Equal("MainWindow_Drop", (string?)root.Attribute("PreviewDrop"));
        var dropOverlay = doc.Descendants(wp + "Border").Single(e => (string?)e.Attribute(x + "Name") == "DropOverlay");
        Assert.Equal("False", (string?)dropOverlay.Attribute("IsHitTestVisible"));

        // 2. Bottom-docked AudioReplayBar directly under Detail (not inside DetailHeader).
        var detail = doc.Descendants(wp + "DockPanel").Single(e => (string?)e.Attribute(x + "Name") == "Detail");
        var detailHeader = detail.Descendants(wp + "ScrollViewer").Single(e => (string?)e.Attribute(x + "Name") == "DetailHeader");
        Assert.DoesNotContain(detailHeader.Descendants(), e => (string?)e.Attribute(x + "Name") == "AudioReplayBar");

        var audioBar = detail.Elements(wp + "Border").Single(e => (string?)e.Attribute(x + "Name") == "AudioReplayBar");
        Assert.Equal("Bottom", (string?)audioBar.Attribute("DockPanel.Dock"));

        var audioSlider = audioBar.Descendants(wp + "Slider").Single(e => (string?)e.Attribute(x + "Name") == "AudioSlider");
        Assert.Equal("True", (string?)audioSlider.Attribute("IsMoveToPointEnabled"));

        Assert.Single(audioBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "AudioBackBtn"));
        Assert.Single(audioBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "AudioPlayBtn"));
        Assert.Single(audioBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "AudioFwdBtn"));
        Assert.Single(audioBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "AudioSpeedBtn"));
        var followToggle = audioBar.Descendants(wp + "ToggleButton").Single(e => (string?)e.Attribute(x + "Name") == "AudioFollowToggle");
        Assert.Equal("True", (string?)followToggle.Attribute("IsChecked"));

        // 3. Sidebar search clear button and in-meeting search bar.
        var clearSearchBtn = doc.Descendants(wp + "Button").Single(e => (string?)e.Attribute(x + "Name") == "ClearSearchBtn");
        Assert.Equal("ClearSearch_Click", (string?)clearSearchBtn.Attribute("Click"));
        Assert.Equal("Collapsed", (string?)clearSearchBtn.Attribute("Visibility"));

        var inMeetingBar = detail.Descendants(wp + "Border").Single(e => (string?)e.Attribute(x + "Name") == "InMeetingSearchBar");
        Assert.Equal("Collapsed", (string?)inMeetingBar.Attribute("Visibility"));
        Assert.Single(inMeetingBar.Descendants(wp + "TextBox").Where(e => (string?)e.Attribute(x + "Name") == "InMeetingSearchBox"));
        Assert.Single(inMeetingBar.Descendants(wp + "TextBlock").Where(e => (string?)e.Attribute(x + "Name") == "InMeetingSearchCount"));
        Assert.Single(inMeetingBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "InMeetingPrevBtn"));
        Assert.Single(inMeetingBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "InMeetingNextBtn"));
        Assert.Single(inMeetingBar.Descendants(wp + "Button").Where(e => (string?)e.Attribute(x + "Name") == "InMeetingCloseBtn"));

        // 4. Transcript filter pills, speaker dropdown, and clickable UserNotesStarBadge.
        var filterAll = detail.Descendants(wp + "RadioButton").Single(e => (string?)e.Attribute(x + "Name") == "LineFilterAllBtn");
        Assert.Equal("True", (string?)filterAll.Attribute("IsChecked"));
        Assert.Single(detail.Descendants(wp + "RadioButton").Where(e => (string?)e.Attribute(x + "Name") == "LineFilterStarredBtn"));
        Assert.Single(detail.Descendants(wp + "ComboBox").Where(e => (string?)e.Attribute(x + "Name") == "LineSpeakerFilterBox"));

        var starBadge = detail.Descendants(wp + "Border").Single(e => (string?)e.Attribute(x + "Name") == "UserNotesStarBadge");
        Assert.Equal("Hand", (string?)starBadge.Attribute("Cursor"));
        Assert.Equal("UserNotesStarBadge_Click", (string?)starBadge.Attribute("MouseLeftButtonUp"));

        // 5. Transcript row template: Playing highlight, inline edit switch, and Wave 1 virtualization preserved.
        var linesList = detail.Descendants(wp + "ItemsControl").Single(e => (string?)e.Attribute(x + "Name") == "LinesList");
        Assert.Equal("True", (string?)linesList.Attribute("VirtualizingPanel.IsVirtualizing"));
        Assert.Equal("Recycling", (string?)linesList.Attribute("VirtualizingPanel.VirtualizationMode"));
        Assert.Equal("Pixel", (string?)linesList.Attribute("VirtualizingPanel.ScrollUnit"));
        Assert.Equal("True", (string?)linesList.Attribute("ScrollViewer.CanContentScroll"));

        var rowFrame = linesList.Descendants(wp + "Border").Single(e => (string?)e.Attribute(x + "Name") == "lineRowFrame");
        Assert.Equal("LineRow_MouseLeftButtonDown", (string?)rowFrame.Attribute("MouseLeftButtonDown"));
        Assert.Single(linesList.Descendants(wp + "StackPanel").Where(e => (string?)e.Attribute(x + "Name") == "lineReadPanel"));
        var editPanel = linesList.Descendants(wp + "StackPanel").Single(e => (string?)e.Attribute(x + "Name") == "lineEditPanel");
        Assert.Equal("Collapsed", (string?)editPanel.Attribute("Visibility"));
        var inlineEditor = editPanel.Descendants(wp + "TextBox").Single(e => (string?)e.Attribute(x + "Name") == "lineInlineEditor");
        Assert.Equal("InlineEditor_PreviewKeyDown", (string?)inlineEditor.Attribute("PreviewKeyDown"));
        Assert.Equal("False", (string?)inlineEditor.Attribute("IsUndoEnabled"));
        Assert.Contains("EditDraft", (string?)inlineEditor.Attribute("Text") ?? "");

        var triggers = linesList.Descendants(wp + "DataTrigger").ToList();
        Assert.Contains(triggers, t => (string?)t.Attribute("Binding") == "{Binding Playing}" && (string?)t.Attribute("Value") == "True");
        Assert.Contains(triggers, t => (string?)t.Attribute("Binding") == "{Binding Located}" && (string?)t.Attribute("Value") == "True");
        Assert.Contains(triggers, t => (string?)t.Attribute("Binding") == "{Binding IsEditing}" && (string?)t.Attribute("Value") == "True");
    }

    [Fact]
    public void ViewsCs_DefinesPlayingAndInlineEditPropertiesDistinctFromLocated()
    {
        var views = Read("Views.cs");
        Assert.Contains("public bool Located { get => located; set => Set(ref located, value); }", views);
        Assert.Contains("public bool Playing { get => playing; set => Set(ref playing, value); }", views);
        Assert.Contains("public bool IsEditing { get => isEditing; set => Set(ref isEditing, value); }", views);
        Assert.Contains("public string EditDraft { get => editDraft; set => Set(ref editDraft, value); }", views);
        Assert.Contains("public static int MarkPlaying(IList<LineVM> items, string? id)", views);

        // Locate must only mutate Located; MarkPlaying must only mutate Playing.
        var locateMatch = Regex.Match(views, @"(?s)public static int Locate\(IList<LineVM> items, string\? id\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(locateMatch.Success);
        Assert.DoesNotContain(".Playing", locateMatch.Groups["body"].Value);

        var markPlayingMatch = Regex.Match(views, @"(?s)public static int MarkPlaying\(IList<LineVM> items, string\? id\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(markPlayingMatch.Success);
        Assert.DoesNotContain(".Located", markPlayingMatch.Groups["body"].Value);
    }

    [Fact]
    public void MainWindowCs_WiresAudioSyncFilterInlineEditSearchFixShortcutsAndDrop()
    {
        var main = Read("MainWindow.xaml.cs");
        var textSize = Read("MainWindow.TextSize.cs");

        // 1. Audio sync contract with LocalAudioPlayer.
        Assert.Contains("LocalAudioPlayer.SupportedSpeeds", main);
        Assert.Contains("audioPlayer.PlaybackRate", main);
        Assert.Contains("audioPlayer.Skip(", main);
        Assert.Contains("LocalAudioPlayer.FindLineIndexAtTime(", main);
        Assert.Contains("AudioFollowToggle?.IsChecked == true", main);
        Assert.Contains("ClearPlayingLine();", main);
        Assert.Contains("SetPlayingLine(vm, scrollIfFollowing: false);", main);

        // 2. ICollectionView transcript filtering & automatic reset on hidden jump.
        Assert.Contains("CollectionViewSource.GetDefaultView(lines)", main);
        Assert.Contains("linesView.Filter = FilterTranscriptLine;", main);
        Assert.Contains("LinesList.ItemsSource = linesView;", main);
        Assert.Contains("LinesList.Items.IndexOf(vm)", main);
        Assert.Contains("ResetLineFilter();", main);
        Assert.Contains("ScrollToLineInView(lines[at], resetFilterIfHidden: true);", main);
        Assert.Contains("ScrollToLineInView(vm, resetFilterIfHidden: true);", main);
        Assert.Contains("private void UserNotesStarBadge_Click(", main);

        // 3. Inline editing + AppModel write-through + virtualization hardening + LineEditWindow preserved.
        Assert.True(File.Exists(Path.Combine(FloraDir(), "LineEditWindow.cs")));
        Assert.Contains("private void BeginInlineEdit(LineVM vm)", main);
        Assert.Contains("private bool CancelInlineEdit()", main);
        Assert.Contains("private void CommitInlineEdit(LineVM? vm = null)", main);
        Assert.Contains("model.UpdateLineText(id, vm.Id, trimmed)", main);
        Assert.DoesNotContain("model.Store.UpdateLineText(", main);
        Assert.Contains("editingLineNeedsInitialFocus", main);
        Assert.Contains("ReferenceEquals(tb.DataContext, editingLine)", main);
        Assert.Contains("!tb.IsKeyboardFocusWithin", main);
        Assert.Contains("CancelEditingIfHiddenFromView();", main);
        Assert.Contains("FilteredLinesMembershipChanged()", main);
        Assert.Contains("lines.FirstOrDefault(l => l.Id == editingLine.Id)", main);
        Assert.Contains("e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)", main);

        // 4. Search clear button, #tag skipping in QueueSearch, and non-overlapping in-meeting search bar.
        Assert.Contains("private void ClearSearch_Click(", main);
        Assert.Contains("if (sidebar.StartsWith('#')) return \"\";", main);
        Assert.Contains("EffectiveMeetingSearchQuery()", main);
        Assert.Contains("inMeetingSearchTimer.Stop();", main);
        Assert.Contains("OpenInMeetingSearch();", main);
        Assert.Contains("CloseInMeetingSearch(", main);
        Assert.Contains("SearchNavigation.Visibility = inMeetingOpen ? Visibility.Collapsed : Visibility.Visible;", main);
        Assert.Contains("InMeetingPrevBtn.IsEnabled = InMeetingNextBtn.IsEnabled = hasLocalQuery && searchMatches.Count > 0;", main);

        // 5. SpeakersWindow preview callback & Desktop keyboard shortcuts with fine-grained focus whitelist.
        Assert.Contains("onPreviewStarting:", main);
        Assert.Contains("PreviewKeyDown += MainWindow_PreviewKeyDown;", main);
        Assert.Contains("IsTextOrDropdownFocused(", main);
        Assert.Contains("IsInsideButtonBase(", main);
        Assert.Contains("IsInsideTreeViewOrOtherSlider(", main);
        Assert.Contains("if (cur is TreeViewItem or TreeView) return true;", main);
        Assert.Contains("if (cur is Slider slider && !ReferenceEquals(slider, AudioSlider)) return true;", main);
        Assert.Contains("if (cur is TextBox tb && !tb.IsReadOnly) return true;", main);
        Assert.Contains("if (cur is PasswordBox or ComboBox or ComboBoxItem) return true;", main);
        Assert.Contains("key is Key.OemPlus or Key.Add", main);
        Assert.Contains("key is Key.OemMinus or Key.Subtract", main);
        Assert.Contains("key is Key.D0 or Key.NumPad0", main);
        Assert.Contains("key == Key.F2", main);
        Assert.Contains("TitleBox.SelectAll();", main);
        Assert.Contains("StepReadingScale(0.1);", main);
        Assert.Contains("StepReadingScale(-0.1);", main);
        Assert.Contains("ResetReadingScale();", main);

        // Esc priority order: inline edit -> TagForm -> TitleBox -> UserNotesBox -> in-meeting search -> sidebar search -> merge mode.
        var escMatch = Regex.Match(main, @"(?s)if \(key == Key\.Escape\)\s*\{(?<body>.*?)\r?\n        \}");
        Assert.True(escMatch.Success);
        var escBody = escMatch.Groups["body"].Value;
        var iEdit = escBody.IndexOf("CancelInlineEdit()", StringComparison.Ordinal);
        var iTag = escBody.IndexOf("EndTags()", StringComparison.Ordinal);
        var iTitle = escBody.IndexOf("TitleBox.IsKeyboardFocusWithin", StringComparison.Ordinal);
        var iNotes = escBody.IndexOf("UserNotesBox.IsKeyboardFocusWithin", StringComparison.Ordinal);
        var iLocal = escBody.IndexOf("CloseInMeetingSearch()", StringComparison.Ordinal);
        var iSearch = escBody.IndexOf("SearchBox.Clear()", StringComparison.Ordinal);
        var iMerge = escBody.IndexOf("SetMergeMode(false)", StringComparison.Ordinal);
        Assert.True(iEdit >= 0 && iTag > iEdit && iTitle > iTag && iNotes > iTitle &&
                    iLocal > iNotes && iSearch > iLocal && iMerge > iSearch,
            "Esc priority must be inline edit -> TagForm -> TitleBox -> UserNotesBox -> in-meeting search -> sidebar search -> merge mode.");

        // MainWindow.TextSize.cs keeps debounced SetReadingScale (never Settings.Save()).
        Assert.Contains("private void StepReadingScale(double delta)", textSize);
        Assert.Contains("private void ResetReadingScale()", textSize);
        Assert.Contains("model.SetReadingScale(", textSize);
        Assert.DoesNotContain("Settings.Save()", textSize);

        // 6. Drag-and-drop security (parent ReparsePoint walk, re-entrancy, LiveHost skip, initialFile handoff, JPEG MIME).
        Assert.DoesNotContain("pos.X > 2 && pos.Y > 2", main);
        Assert.Contains("if (dropping || LiveHost.Visibility == Visibility.Visible)", main);
        Assert.Contains("FileAttributes.Directory | FileAttributes.ReparsePoint", main);
        Assert.Contains("while (!string.IsNullOrEmpty(dir))", main);
        Assert.Contains("(dirAttrs & FileAttributes.ReparsePoint) != 0", main);
        foreach (var ext in new[] { ".wav", ".mp3", ".m4a", ".mp4", ".wma", ".aac", ".flac", ".wmv", ".avi", ".mov", ".mkv", ".webm" })
            Assert.Contains($"\"{ext}\"", main);
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
            Assert.Contains($"\"{ext}\"", main);
        Assert.Contains("inbox.Queue.AddAsync(path)", main);
        Assert.Contains("InboxWindow.ShowFor(this, model);", main);
        Assert.Contains("OpenMediaImport(", main);
        Assert.Contains("new MediaImportWindow(model, initialFile: initialFile)", Read("MainWindow.Import.cs"));
        Assert.Contains("model.Store.AddSnapshot(sessionId, t, bytes, ext)", main);
        Assert.Contains("EndedAt: not null", main);
        Assert.Contains("sid != model.LiveSessionId", main);

        var baseModel = File.ReadAllText(Path.Combine(Path.GetDirectoryName(FloraDir())!, "Flora.Core", "AppModelBase.cs"));
        Assert.Contains("SnapshotMimeType(snap?.FileName)", baseModel);
        Assert.Contains("\"image/jpeg\"", baseModel);
        Assert.Contains("Ai.DescribeImageAsync(imageBytes, mime)", baseModel);
    }

    [Fact]
    public void SessionStore_SupportsInlineEditPersistAndDroppedImageSnapshots()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flora-w2b-ux-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var session = store.Begin();
            store.Mutate(session.Id, s =>
            {
                s.Lines.Add(new TranscriptLine
                {
                    Id = "l1",
                    T = 5.0,
                    Speaker = "them",
                    Voice = 1,
                    Src = "原始错字内容",
                    Fixes = [new LineFix { From = "错字", To = "原始" }],
                });
            });
            store.End();

            // Inline edit commit via UpdateLineText persists trimmed text and clears stale fixes.
            Assert.False(store.UpdateLineText(session.Id, "l1", "   "));
            Assert.True(store.UpdateLineText(session.Id, "l1", "  原位校对后的逐字稿  "));
            var afterEdit = store.Snapshot(session.Id)!;
            Assert.Equal("原位校对后的逐字稿", afterEdit.Lines[0].Src);
            Assert.Null(afterEdit.Lines[0].Fixes);

            // Dropping PNG and JPEG images into an ended meeting saves safely under snapshots/.
            byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01];
            byte[] fakeJpg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
            var pngSnap = store.AddSnapshot(session.Id, 5.0, fakePng, ".png");
            var jpgSnap = store.AddSnapshot(session.Id, 5.0, fakeJpg, ".jpg");
            Assert.NotNull(pngSnap);
            Assert.NotNull(jpgSnap);
            Assert.EndsWith(".png", pngSnap!.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".jpg", jpgSnap!.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(store.SessionFolder(session.Id), "snapshots", pngSnap.FileName)));
            Assert.True(File.Exists(Path.Combine(store.SessionFolder(session.Id), "snapshots", jpgSnap.FileName)));

            var reloaded = new SessionStore(dir).Snapshot(session.Id)!;
            Assert.Equal("原位校对后的逐字稿", reloaded.Lines[0].Src);
            Assert.Equal(2, reloaded.Snapshots?.Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
