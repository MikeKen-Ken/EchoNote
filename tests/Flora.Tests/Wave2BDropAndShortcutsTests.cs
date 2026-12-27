using System.Xml.Linq;

namespace Flora.Tests;

public class Wave2BDropAndShortcutsTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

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
    public void InboxPanelSupportsMultiFileDragDropBannerAndSafePaths()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "Workspaces", "Sources", "InboxPanel.xaml"));
        var root = doc.Root!;
        Assert.Equal("True", (string?)root.Attribute("AllowDrop"));
        Assert.Equal("Panel_DragEnter", (string?)root.Attribute("DragEnter"));
        Assert.Equal("Panel_DragOver", (string?)root.Attribute("DragOver"));
        Assert.Equal("Panel_DragLeave", (string?)root.Attribute("DragLeave"));
        Assert.Equal("Panel_Drop", (string?)root.Attribute("Drop"));

        var banner = doc.Descendants(Wpf + "Border")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "DropHintBanner");
        Assert.Equal("Collapsed", (string?)banner.Attribute("Visibility"));
        Assert.Equal("False", (string?)banner.Attribute("IsHitTestVisible"));
        Assert.Contains("DynamicResource", (string?)banner.Attribute("Background") ?? "");
        Assert.Contains("DynamicResource", (string?)banner.Attribute("BorderBrush") ?? "");

        var cs = Read(Path.Combine("Workspaces", "Sources", "InboxPanel.xaml.cs"));
        Assert.Contains("RecordingInbox.Formats", cs);
        Assert.Contains("MainWindow.IsSafeDropFile(", cs);
        Assert.Contains("EnqueueFilesAsync(dlg.FileNames)", cs);
        Assert.Contains("EnqueueFilesAsync(valid, skipped)", cs);
        Assert.Contains("await Task.Run(() => controller.Queue.AddAsync(path));", cs);
        Assert.Contains("DropHintBanner.Visibility", cs);
        Assert.Contains("Panel_DragEnter", cs);
        Assert.Contains("Panel_DragOver", cs);
        Assert.Contains("Panel_DragLeave", cs);
        Assert.Contains("Panel_Drop", cs);
    }

    [Fact]
    public void MediaImportPanelUsesThemeBrushesMultiDropAndSafetyGuards()
    {
        var cs = Read(Path.Combine("Workspaces", "Sources", "MediaImportPanel.xaml.cs"));

        // Theme brushes instead of static FindResource("Ground") snapshot.
        Assert.DoesNotContain("FindResource(\"Ground\")", cs);
        Assert.Contains("DropZone.Background = on ? Theme.PrimarySoft : Theme.Surface;", cs);
        Assert.Contains("DropZone.BorderBrush = on ? Theme.Primary : Theme.Line;", cs);

        // Multi-file drop support (no single-file Length: 1 limit), TryStartFile handoff, and safe drop path validation.
        Assert.DoesNotContain("string[] { Length: 1 }", cs);
        Assert.Contains("public bool TryStartFile(string filePath)", cs);
        Assert.Contains("IsSupportedSingleFile(filePath)", cs);
        Assert.Contains("MainWindow.IsSafeDropFile(", cs);
        Assert.Contains("if (files.Length == 1)", cs);
        Assert.Contains("else if (files.Length >= 2)", cs);
        Assert.Contains("if (model?.Inbox is { } inbox)", cs);
        Assert.Contains("await Task.Run(() => inbox.Queue.AddAsync(", cs);
        Assert.Contains("已将 {0} 个文件加入录音收件箱队列", cs);
        Assert.Contains("onMultiDrop?.Invoke(files);", cs);
        Assert.Contains("await RunImportAsync(files[0], remote: false);", cs);
        Assert.Contains("cancellation?.Cancel()", cs);
    }

    [Fact]
    public void WeChatSourcePanelHasClearQueryButtonAndSafeSearchState()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "Workspaces", "Sources", "WeChatSourcePanel.xaml"));
        var clearBtn = doc.Descendants(Wpf + "Button")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "ClearQueryBtn");
        Assert.Equal("×", (string?)clearBtn.Attribute("Content"));
        Assert.Equal("Collapsed", (string?)clearBtn.Attribute("Visibility"));
        Assert.Equal("ClearQuery_Click", (string?)clearBtn.Attribute("Click"));

        var queryBox = doc.Descendants(Wpf + "TextBox")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "QueryBox");
        Assert.Same(queryBox.Parent, clearBtn.Parent);

        var cs = Read(Path.Combine("Workspaces", "Sources", "WeChatSourcePanel.xaml.cs"));
        Assert.Contains("ClearQuery_Click", cs);
        Assert.Contains("ClearQueryBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;", cs);
        Assert.Contains("QueryBox.Clear();", cs);
        Assert.Contains("QueryBox.Focus();", cs);
    }

    [Fact]
    public void SettingsAndGlossaryPanelsImplementKeyboardShortcuts()
    {
        var settings = Read("SettingsWindow.xaml.cs");
        Assert.Contains("PreviewKeyDown += Window_PreviewKeyDown;", settings);
        Assert.Contains("e.Key != Key.Escape", settings);
        Assert.Contains("IsAnyDropDownOpen(e.OriginalSource as DependencyObject)", settings);
        Assert.Contains("ComboBox { IsDropDownOpen: true }", settings);
        Assert.Contains("e.Handled = true;", settings);
        Assert.Contains("Close();", settings);

        var glossary = Read(Path.Combine("Workspaces", "Knowledge", "GlossaryPanel.xaml.cs"));
        Assert.Contains("Panel_PreviewKeyDown", glossary);
        Assert.Contains("e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control", glossary);
        Assert.Contains("SearchBox.Focus();", glossary);
        Assert.Contains("SearchBox.SelectAll();", glossary);
        Assert.Contains("e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control", glossary);
        Assert.Contains("SaveBtn.IsEnabled", glossary);
        Assert.Contains("UiWatch.Time(\"glossary save\", Save);", glossary);
        Assert.Contains("ScopePopup.IsOpen", glossary);
        Assert.Contains("CandidatesPopup.IsOpen", glossary);
        Assert.Contains("if (SearchBox.Text.Length > 0)", glossary);
        Assert.Contains("SearchBox.Clear();", glossary);

        var templates = Read(Path.Combine("Workspaces", "Knowledge", "TemplatesPanel.xaml.cs"));
        Assert.Contains("model.SaveTemplates();", templates);
    }

    [Fact]
    public async Task RecordingInboxMultiFileEnqueueAcceptsSupportedFormatsAndRejectsInvalidOnes()
    {
        var root = Path.Combine(Path.GetTempPath(), "flora-wave2b-inbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var queueDir = Path.Combine(root, "queue");
            var dropDir = Directory.CreateDirectory(Path.Combine(root, "drop")).FullName;
            var inbox = new RecordingInbox(queueDir);

            var wav = Path.Combine(dropDir, "clip1.wav");
            var mp3 = Path.Combine(dropDir, "clip2.mp3");
            var txt = Path.Combine(dropDir, "notes.txt");
            var empty = Path.Combine(dropDir, "empty.wav");
            await File.WriteAllBytesAsync(wav, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(mp3, [5, 6, 7, 8]);
            await File.WriteAllTextAsync(txt, "not audio");
            await File.WriteAllBytesAsync(empty, []);

            var first = await inbox.AddAsync(wav);
            var second = await inbox.AddAsync(mp3);
            Assert.Equal(InboxState.Queued, first.State);
            Assert.Equal(InboxState.Queued, second.State);
            Assert.Equal(2, inbox.Items.Length);

            await Assert.ThrowsAsync<InvalidDataException>(() => inbox.AddAsync(txt));
            await Assert.ThrowsAsync<InvalidDataException>(() => inbox.AddAsync(empty));
            Assert.Equal(2, inbox.Items.Length);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
