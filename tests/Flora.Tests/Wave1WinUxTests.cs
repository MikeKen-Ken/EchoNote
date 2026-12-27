using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Flora.Audio;

namespace Flora.Tests;

public sealed class Wave1WinUxTests
{
    private static readonly XNamespace Wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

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
    public void TieredCaptureProtection_CoversMainSensitiveViews_SurvivingSecondaryWindows_AndDialogOwnerInheritance()
    {
        var main = Read("MainWindow.xaml.cs");
        Assert.Contains("internal bool IsPrivacySensitiveView =>", main);
        Assert.Contains("model.IsListening", main);
        Assert.Contains("RecordsWorkspace.ViewModel.IsPrivacySensitive", main);
        Assert.Contains("ActionsWorkspace.ViewModel.IsPrivacySensitive", main);
        Assert.Contains("KnowledgeWorkspace.ViewModel.IsPrivacySensitive", main);
        Assert.Contains("SourcesWorkspace.ViewModel.IsPrivacySensitive", main);
        Assert.Contains("model.ApplyCaptureSetting(this, inScope: IsPrivacySensitiveView);", main);
        Assert.DoesNotContain("model.ApplyCaptureSetting(this, inScope: model.IsListening);", main);

        var recAudio = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs"));
        Assert.Contains("host.RefreshCapture();", recAudio);

        foreach (var file in new[]
        {
            "DetachedHostWindow.xaml.cs",
            "MeetingPromptWindow.cs",
            "ProjectContextPicker.xaml.cs",
            "ScreenSnipWindow.cs",
            "SnapshotLightboxWindow.cs",
            "SubtitleWindow.xaml.cs",
        })
        {
            var src = Read(file);
            Assert.Contains("FollowCaptureSetting(", src);
        }

        var dialog = Read("Dialog.cs");
        Assert.Contains("GetWindowDisplayAffinity(", dialog);
        Assert.Contains("SetWindowDisplayAffinity(", dialog);
        Assert.Contains("InheritCaptureAffinity(dialog, owner)", dialog);
        Assert.Contains("WDA_EXCLUDEFROMCAPTURE", dialog);
        Assert.Contains("WDA_MONITOR", dialog);
    }

    [Fact]
    public void VisibleDuringShareBadges_UseAmberWarningStyle_AndOneClickHide()
    {
        var notesXaml = Read("NotesWindow.xaml");
        var notesCs = Read("NotesWindow.xaml.cs");
        var subXaml = Read("SubtitleWindow.xaml");
        var subCs = Read("SubtitleWindow.xaml.cs");

        Assert.Contains("MouseLeftButtonUp=\"Shared_Click\"", notesXaml);
        Assert.Contains("MouseLeftButtonUp=\"Shared_Click\"", subXaml);

        foreach (var cs in new[] { notesCs, subCs })
        {
            Assert.Contains("private void Shared_Click(object sender, MouseButtonEventArgs e)", cs);
            Assert.Contains("if (!hide)", cs);
            Assert.Contains("Shared.Background = Theme.WarnBg;", cs);
            Assert.Contains("Shared.BorderBrush = Theme.WarnBorder;", cs);
            Assert.Contains("SharedText.Foreground = Theme.WarnText;", cs);
            Assert.Contains("model.Settings.HideFromCaptures = true;", cs);
            Assert.Contains("app.SwitchDisplay();", cs);
            Assert.Contains("当前窗口在截图和屏幕共享中可见 · 点击立即开启隐藏", cs);
        }
    }

    [Fact]
    public void StopMeetingGuard_SeparatesButtons_StylesDanger_ConfirmsAfter30Seconds()
    {
        var notesDoc = XDocument.Load(Path.Combine(FloraDir(), "NotesWindow.xaml"));
        var stopBtn = notesDoc.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "StopBtn");
        var backBtn = notesDoc.Descendants(Wp + "Button").Single(e => (string?)e.Attribute(X + "Name") == "BackToLibrary");

        Assert.Equal("{StaticResource DangerBtn}", (string?)stopBtn.Attribute("Style"));
        var marginParts = ((string?)backBtn.Attribute("Margin") ?? "0").Split(',');
        Assert.True(double.TryParse(marginParts[0].Trim(), out var leftMargin) && leftMargin >= 16,
            $"BackToLibrary left margin should be >= 16px, got '{backBtn.Attribute("Margin")}'.");

        var main = Read("MainWindow.xaml.cs");
        Assert.Contains("internal static bool ConfirmStopMeeting(Window? owner, AppModel model)", main);
        Assert.Contains("if (elapsed <= 30) return true;", main);
        Assert.Contains("danger: true,", main);
        Assert.Contains("defaultCancel: true", main);
        Assert.Contains("if (model.IsListening && !ConfirmStopMeeting(this, model)) return;", main);

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("if (!MainWindow.ConfirmStopMeeting(host, model)) return;", notesCs);
        Assert.Contains("private async void ForceStop_Click(", notesCs);
    }

    [Fact]
    public void DuplicateTranslateSwitchRemoved_SettingsHintUpdated_CoachDrawerCollapsible()
    {
        var notesXaml = Read("NotesWindow.xaml");
        Assert.DoesNotContain("x:Name=\"TranslateSwitch\"", notesXaml);
        Assert.Contains("x:Name=\"CoachToggleBtn\"", notesXaml);
        Assert.Contains("x:Name=\"CoachCollapseBtn\"", notesXaml);

        var mainXaml = Read("MainWindow.xaml");
        Assert.Contains("x:Name=\"TranslateOn\"", mainXaml);

        var settingsXaml = Read("SettingsWindow.xaml");
        Assert.DoesNotContain("实时面板右上角", settingsXaml);
        Assert.Contains("左侧栏底部或托盘菜单", settingsXaml);

        var coachCs = Read("NotesWindow.Coach.cs");
        Assert.Contains("private bool coachDrawerOpen;", coachCs);
        Assert.Contains("private void SyncCoachDrawerVisibility()", coachCs);
        Assert.Contains("private void CoachToggle_Click(", coachCs);
        Assert.Contains("private void CoachCollapse_Click(", coachCs);
        Assert.Contains("CoachPanel.Visibility = liveActive && coachDrawerOpen ? Visibility.Visible : Visibility.Collapsed;", coachCs);
        Assert.Contains("CoachUnreadDot", coachCs);

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("coachDrawerOpen = false;", notesCs);
        Assert.DoesNotContain("TranslateSwitch", notesCs);
    }

    [Fact]
    public void OnboardingSandbox_CancelAndMirror_InlineAiFields_AndKeepAudioButton()
    {
        var setupXaml = XDocument.Load(Path.Combine(FloraDir(), "SetupWindow.xaml"));
        Assert.DoesNotContain(setupXaml.Descendants(Wp + "Button"), e => (string?)e.Attribute(X + "Name") == "InboxBtn");
        Assert.DoesNotContain(setupXaml.Descendants(Wp + "Button"), e => (string?)e.Attribute(X + "Name") == "WeChatBtn");
        Assert.Single(setupXaml.Descendants(Wp + "Button").Where(e => (string?)e.Attribute(X + "Name") == "ModelCancelBtn"));
        Assert.Single(setupXaml.Descendants(Wp + "CheckBox").Where(e => (string?)e.Attribute(X + "Name") == "SetupChinaMirrorCheck"));
        Assert.Single(setupXaml.Descendants(Wp + "TextBox").Where(e => (string?)e.Attribute(X + "Name") == "SetupBaseUrlBox"));
        Assert.Single(setupXaml.Descendants(Wp + "ComboBox").Where(e => (string?)e.Attribute(X + "Name") == "SetupModelBox"));

        var setupCs = Read("SetupWindow.xaml.cs");
        Assert.DoesNotContain("ToggleListening()", setupCs);
        Assert.Contains("new ListenEngine(model.Recognizer, model.Models)", setupCs);
        Assert.Contains("new SteadySource(new LoopbackSource())", setupCs);
        Assert.Contains("MachineTranslators.All", setupCs);
        Assert.Contains("ModelCancel_Click", setupCs);
        Assert.Contains("ChinaMirror_Changed", setupCs);
        Assert.Contains("model.Models.PreferChinaMirror = prefer;", setupCs);
        Assert.Contains("SetupBaseUrlBox.Text", setupCs);
        Assert.Contains("SetupModelBox.Text.Trim()", setupCs);
        Assert.DoesNotContain("（译文稍后出现）", setupCs);

        var recordsXaml = XDocument.Load(Path.Combine(FloraDir(), "Workspaces", "RecordsLiveWorkspace.xaml"));
        var missingPanel = recordsXaml.Descendants(Wp + "WrapPanel").Single(e => (string?)e.Attribute(X + "Name") == "AudioFileMissing");
        Assert.Single(missingPanel.Descendants(Wp + "Button").Where(e => (string?)e.Attribute(X + "Name") == "EnableKeepAudioBtn"));

        var recordsCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("private void EnableKeepAudio_Click(", recordsCs);
        Assert.Contains("model.Settings.KeepAudio = true;", recordsCs);
    }

    [Fact]
    public void OrphanRecordingRecovery_NeverDeletesRecordings_AndPatchesCorruptedWavHeaders()
    {
        var modelCs = Read("AppModel.cs");
        var baseCs = File.ReadAllText(Path.Combine(Path.GetDirectoryName(FloraDir())!, "Flora.Core", "AppModelBase.cs"));
        Assert.DoesNotContain("Directory.Delete(Paths.Recordings", modelCs);
        Assert.DoesNotContain("File.Move(wavPath, destPath);", modelCs);
        Assert.Contains("RecoverOrphanRecordings(", modelCs);
        Assert.Contains("WindowsAudioArchive.CompressToLocalArchive", modelCs);
        Assert.Contains("RecoveredRecordingCount = count;", modelCs);
        Assert.Contains("Pcm16WavWriter.RecoverOrphanRecordings(", baseCs);
        Assert.Contains("Settings.KeepAudio", baseCs);

        // Create a real unfinalized PCM16 WAV (header RIFF=36, data=0) and verify Pcm16WavWriter.RecoverOrphanRecordings
        // repairs the header, archives into the session folder, and marks HasAudio = true.
        var rootDir = Path.Combine(Path.GetTempPath(), $"flora-wav-recover-{Guid.NewGuid():N}");
        try
        {
            var storeDir = Path.Combine(rootDir, "store");
            var recDir = Path.Combine(rootDir, "recordings");
            Directory.CreateDirectory(recDir);
            var store = new SessionStore(storeDir);
            var session = store.Begin();
            store.Mutate(session.Id, x => x.Lines.Add(new TranscriptLine { Id = "l1", T = 1, Src = "崩溃恢复测试" }));
            store.End();

            var wavPath = Path.Combine(recDir, $"{session.Id}.wav");
            var pcmBytes = new byte[1600]; // 800 samples at 16kHz PCM16
            using (var writer = new Pcm16WavWriter(wavPath, 16000))
            {
                var samples = new float[800];
                for (var i = 0; i < samples.Length; i++) samples[i] = 0.25f;
                writer.Write(samples);
            }
            // Corrupt header sizes back to 36 / 0 to simulate hard crash before Dispose().
            using (var fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Span<byte> buf = stackalloc byte[4];
                fs.Seek(4, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(buf, 36);
                fs.Write(buf);
                fs.Seek(40, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(buf, 0);
                fs.Write(buf);
                Assert.True(fs.Length == 44 + pcmBytes.Length);
            }

            var archivedCalled = false;
            var result = Pcm16WavWriter.RecoverOrphanRecordings(
                recDir,
                store,
                (id, paths) =>
                {
                    archivedCalled = true;
                    var dest = Path.Combine(store.SessionFolder(id), "audio.wav");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    return AudioArchive.MixWavsToMonoPcm16(paths, dest) ? dest : null;
                },
                keepAudio: true);

            Assert.True(archivedCalled);
            Assert.Equal(1, result.RecoveredSessions);
            Assert.Equal(1, result.RepairedFiles);
            Assert.True(store.Get(session.Id)!.HasAudio);
            Assert.False(File.Exists(wavPath));

            var recoveredWav = Path.Combine(store.SessionFolder(session.Id), "audio.wav");
            Assert.True(File.Exists(recoveredWav));
            using (var check = new FileStream(recoveredWav, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Span<byte> header = stackalloc byte[44];
                check.ReadExactly(header);
                Assert.Equal((uint)(36 + pcmBytes.Length), BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]));
                Assert.Equal((uint)pcmBytes.Length, BinaryPrimitives.ReadUInt32LittleEndian(header[40..44]));
            }
            using var reader = new RecordingReader(recoveredWav);
            Assert.Equal(0.05, reader.Seconds, 3);
        }
        finally
        {
            if (Directory.Exists(rootDir)) Directory.Delete(rootDir, true);
        }
    }

    [Fact]
    public void WindowsPerfFixes_AsyncSearch_AsyncExportAndAudio_BatchedLineVM_NotesPreKey_AndLeanSelectableText()
    {
        var main = Read("MainWindow.xaml.cs");
        var recordsAudio = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Audio.cs"));
        var recordsLines = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.Lines.cs"));
        var recordsCs = Read(Path.Combine("Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("TimeSpan.FromMilliseconds(150)", main);
        Assert.Contains("private readonly LineVMCollection lines = [];", recordsCs);
        Assert.Contains("StartAsyncConversationSearch(query)", Read("MainWindow.Library.cs"));
        Assert.Contains("private async Task ExportToAsync(string format)", recordsAudio);
        Assert.Contains("private async Task LoadAudioSectionAsync(", recordsAudio);
        Assert.Contains("audioPlayer.Load(path);", recordsAudio);
        Assert.Contains("Task.Run(() =>", main);
        Assert.Contains("WordExport.Create(", main);
        Assert.NotEmpty(recordsLines);

        var conv = Read("MainWindow.Conversations.cs");
        Assert.Contains("private void StartAsyncConversationSearch(string q)", conv);
        Assert.Contains("CancellationTokenSource", conv);
        Assert.Contains("Task.Run(() =>", conv);
        Assert.Contains("HasCachedAsyncSearch(q)", conv);

        var views = Read("Views.cs");
        Assert.Contains("public sealed class LineVMCollection : ObservableCollection<LineVM>", views);
        Assert.Contains("NotifyCollectionChangedAction.Reset", views);
        Assert.Contains("batch.ReplaceAll(next);", views);

        var notesCs = Read("NotesWindow.xaml.cs");
        Assert.Contains("private readonly LineVMCollection lines = [];", notesCs);
        var renderNotesMatch = Regex.Match(notesCs, @"(?s)private void RenderNotes\(\)\s*\{(?<body>.*?)\r?\n    \}");
        Assert.True(renderNotesMatch.Success);
        var renderBody = renderNotesMatch.Groups["body"].Value;
        var keyCheckIdx = renderBody.IndexOf("if (key == lastNotesKey && NotesHost.Content != null) return;", StringComparison.Ordinal);
        var snapIdx = renderBody.IndexOf("model.Store.Snapshot(sid)", StringComparison.Ordinal);
        var namesIdx = renderBody.IndexOf("SpeakerLabels.Names(session)", StringComparison.Ordinal);
        Assert.True(keyCheckIdx > 0 && snapIdx > keyCheckIdx && namesIdx > keyCheckIdx,
            "RenderNotes must compare lastNotesKey BEFORE calling Snapshot or SpeakerLabels.Names.");

        var renderer = Read("NotesRenderer.cs");
        Assert.Contains("public double MinTranscriptTime = double.NaN;", renderer);
        Assert.Contains("var minTranscriptTime = transcriptTimes is { Count: > 0 } ? transcriptTimes.Min() : double.NaN;", renderer);
        Assert.DoesNotContain("k.TranscriptTimes!.Min()", renderer);

        var selectable = Read("SelectableText.cs");
        Assert.Contains("if (element is System.Windows.Controls.Primitives.ButtonBase) return element;", selectable);
        Assert.Contains("if (text.TextWrapping == TextWrapping.NoWrap) return element;", selectable);
    }
}
