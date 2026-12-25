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
    public void InboxWindowSupportsMultiFileDragDropBannerAndEscapeShortcut()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "InboxWindow.xaml"));
        var root = doc.Root!;
        Assert.Equal("True", (string?)root.Attribute("AllowDrop"));
        Assert.Equal("Window_DragEnter", (string?)root.Attribute("DragEnter"));
        Assert.Equal("Window_DragOver", (string?)root.Attribute("DragOver"));
        Assert.Equal("Window_DragLeave", (string?)root.Attribute("DragLeave"));
        Assert.Equal("Window_Drop", (string?)root.Attribute("Drop"));
        Assert.Equal("Window_PreviewKeyDown", (string?)root.Attribute("PreviewKeyDown"));

        var banner = doc.Descendants(Wpf + "Border")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "DropHintBanner");
        Assert.Equal("Collapsed", (string?)banner.Attribute("Visibility"));
        Assert.Equal("False", (string?)banner.Attribute("IsHitTestVisible"));
        Assert.Contains("DynamicResource", (string?)banner.Attribute("Background") ?? "");
        Assert.Contains("DynamicResource", (string?)banner.Attribute("BorderBrush") ?? "");

        var cs = Read("InboxWindow.xaml.cs");
        Assert.Contains("RecordingInbox.Formats", cs);
        Assert.Contains("Directory.Exists(full)", cs);
        Assert.Contains("File.Exists(full)", cs);
        Assert.Contains("FileAttributes.ReparsePoint", cs);
        Assert.Contains("dir = dir.Parent", cs);
        Assert.Contains("(File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0", cs);
        Assert.Contains("await EnqueueFilesAsync(dlg.FileNames);", cs);
        Assert.Contains("await EnqueueFilesAsync(valid, skipped);", cs);
        Assert.Contains("await Task.Run(() => Queue.AddAsync(path));", cs);
        Assert.Contains("DropHintBanner.Visibility", cs);
        Assert.Contains("Window_DragEnter", cs);
        Assert.Contains("Window_DragOver", cs);
        Assert.Contains("Window_DragLeave", cs);
        Assert.Contains("Window_Drop", cs);
        Assert.Contains("Key.Escape", cs);
        Assert.Contains("TextBoxBase", cs);
    }

    [Fact]
    public void MediaImportWindowUsesDynamicResourcesMultiDropAndEscape()
    {
        var cs = Read("MediaImportWindow.cs");

        // Dynamic theme resource binding replaces static FindResource("Ground") snapshot.
        Assert.DoesNotContain("FindResource(\"Ground\")", cs);
        Assert.Contains("SetResourceReference(BackgroundProperty, \"Ground\")", cs);
        Assert.Contains("SetResourceReference(ForegroundProperty, \"Ink\")", cs);
        Assert.Contains("SetResourceReference(Border.BackgroundProperty, \"Surface\")", cs);
        Assert.Contains("SetResourceReference(Border.BorderBrushProperty, \"Line\")", cs);
        Assert.Contains("drop.SetResourceReference(Border.BackgroundProperty, on ? \"PrimarySoft\" : \"Surface\")", cs);
        Assert.Contains("outline.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, on ? \"Primary\" : \"Line\")", cs);

        // Multi-file drop support (no single-file Length: 1 limit), initialFile handoff, and ancestor ReparsePoint check.
        Assert.DoesNotContain("string[] { Length: 1 }", cs);
        Assert.Contains("public MediaImportWindow(AppModel model, string? initialFile = null)", cs);
        Assert.Contains("IsSupportedSingleFile(pendingFile)", cs);
        Assert.Contains("await Run(pendingFile, false);", cs);
        Assert.Contains("FileAttributes.ReparsePoint", cs);
        Assert.Contains("dir = dir.Parent", cs);
        Assert.Contains("(File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0", cs);
        Assert.Contains("if (files.Length == 1) await Run(files[0], false);", cs);
        Assert.Contains("else if (files.Length >= 2) await HandleMultiDropAsync(files);", cs);
        Assert.Contains("if (model.Inbox is { } inbox)", cs);
        Assert.Contains("await Task.Run(() => inbox.Queue.AddAsync(path));", cs);
        Assert.Contains("InboxWindow.ShowFor(targetOwner, model);", cs);
        Assert.Contains("已将 {0} 个文件加入录音收件箱队列", cs);
        Assert.Contains("await Run(first, false);", cs);

        // Escape closes when idle and cancels while importing.
        Assert.Contains("PreviewKeyDown += (_, e) =>", cs);
        Assert.Contains("e.Key != Key.Escape", cs);
        Assert.Contains("if (cancel.IsEnabled) cancellation.Cancel();", cs);
        Assert.Contains("else if (!batching)", cs);
    }

    [Fact]
    public void WeChatWindowHasClearQueryButtonAndSearchShortcuts()
    {
        var doc = XDocument.Load(Path.Combine(FloraDir(), "WeChatWindow.xaml"));
        var clearBtn = doc.Descendants(Wpf + "Button")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "ClearQueryBtn");
        Assert.Equal("×", (string?)clearBtn.Attribute("Content"));
        Assert.Equal("Collapsed", (string?)clearBtn.Attribute("Visibility"));
        Assert.Equal("ClearQuery_Click", (string?)clearBtn.Attribute("Click"));

        var queryBox = doc.Descendants(Wpf + "TextBox")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "Query");
        Assert.Same(queryBox.Parent, clearBtn.Parent);

        var cs = Read("WeChatWindow.xaml.cs");
        Assert.Contains("PreviewKeyDown += Window_PreviewKeyDown;", cs);
        Assert.Contains("ClearQuery_Click", cs);
        Assert.Contains("ClearQueryBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;", cs);
        Assert.Contains("e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control", cs);
        Assert.Contains("Query.Focus();", cs);
        Assert.Contains("Query.SelectAll();", cs);
        Assert.Contains("e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None", cs);
        Assert.Contains("if (Query.Text.Length > 0)", cs);
        Assert.Contains("Query.Clear();", cs);
        Assert.Contains("e.Handled = true;", cs);
    }

    [Fact]
    public void SettingsGlossaryAndTemplateWindowsImplementKeyboardShortcuts()
    {
        var settings = Read("SettingsWindow.xaml.cs");
        Assert.Contains("PreviewKeyDown += Window_PreviewKeyDown;", settings);
        Assert.Contains("e.Key != Key.Escape", settings);
        Assert.Contains("IsAnyDropDownOpen(e.OriginalSource as DependencyObject)", settings);
        Assert.Contains("ComboBox { IsDropDownOpen: true }", settings);
        Assert.Contains("e.Handled = true;", settings);
        Assert.Contains("Close();", settings);

        var glossary = Read("GlossaryWindow.xaml.cs");
        Assert.Contains("PreviewKeyDown += Window_PreviewKeyDown;", glossary);
        Assert.Contains("e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control", glossary);
        Assert.Contains("SearchBox.Focus();", glossary);
        Assert.Contains("SearchBox.SelectAll();", glossary);
        Assert.Contains("e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control", glossary);
        Assert.Contains("if (SaveBtn.IsEnabled && TextBox.Text.Trim().Length > 0)", glossary);
        Assert.Contains("UiWatch.Time(\"glossary save\", Save);", glossary);
        Assert.Contains("if (GroupBox.IsDropDownOpen) return;", glossary);
        Assert.Contains("Keyboard.FocusedElement is TextBoxBase focusedBox && !ReferenceEquals(focusedBox, SearchBox)", glossary);
        Assert.Contains("Keyboard.ClearFocus();", glossary);
        Assert.Contains("if (SearchBox.Text.Length > 0)", glossary);
        Assert.Contains("SearchBox.Clear();", glossary);
        Assert.Contains("if (!ConfirmDiscardUnsaved()) return;", glossary);
        Assert.Contains("if (!dirty) return true;", glossary);

        var template = Read("TemplateWindow.xaml.cs");
        Assert.Contains("PreviewKeyDown += Window_PreviewKeyDown;", template);
        Assert.Contains("e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control", template);
        Assert.Contains("if (SaveBtn.Visibility == Visibility.Visible && SaveBtn.IsEnabled && draft != null)", template);
        Assert.Contains("Save_Click(SaveBtn, new RoutedEventArgs());", template);
        Assert.Contains("e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None", template);
        Assert.Contains("if (HasOpenComboBox(this)) return;", template);
        Assert.Contains("private bool HasUnsavedDraft()", template);
        Assert.Contains("private bool ConfirmLeave()", template);
        Assert.Contains("if (!ConfirmLeave()) return;", template);
        Assert.Contains("Close();", template);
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
