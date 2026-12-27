using System.Text;
using System.Xml.Linq;

namespace Flora.Tests;

public sealed class Wave2AGroupExportTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Flora-wave2a-export-" + Guid.NewGuid().ToString("N"));

    private static Session Meeting(string id, string title) => new()
    {
        Id = id,
        Title = title,
        StartedAt = new DateTime(2026, 8, 1, 14, 30, 0, DateTimeKind.Local),
        EndedAt = new DateTime(2026, 8, 1, 15, 0, 0, DateTimeKind.Local),
        TemplateId = "requirements",
        Notes = new MeetingNotes { Final = true, Summary = "Initial summary", TemplateId = "requirements" },
        Lines =
        [
            new() { Id = "l1", T = 5, Speaker = "them", Voice = 1, Src = "今天我们评审一下新的自动导出方案" },
            new() { Id = "l2", T = 12, Speaker = "them", Voice = 1, Src = "需要兼容原有的文件所有权标记" },
            new() { Id = "l3", T = 20, Speaker = "me", Src = "好的，我来补充前端按钮和单元测试" },
        ],
        VoiceNames = new() { ["1"] = "张三" },
    };

    [Fact]
    public void FrontmatterIncludesAllFieldsAndSafelyEscapesYamlStrings()
    {
        var session = Meeting("sess-\"01\"", "需求评审: \"v2\"\n---\nevil: true\t\\path");
        session.VoiceNames!["1"] = "李\"总\": A\\B";
        var options = new GroupExportOptions(
            IncludeFrontmatter: true,
            GroupName: "项目: \"EchoNote\"\r\nnext: bad",
            Tags: [" 架构 ", "Q3: 重点", "架构", "", "   ", "tag\"quote"]);

        var yaml = SessionGroupExport.FormatFrontmatter(session, options, SpeakerDisplayMode.Name);
        var lines = yaml.Replace("\r\n", "\n").Split('\n');

        Assert.Equal("---", lines[0]);
        Assert.Equal("---", lines[^1]);
        // Escaping newlines must guarantee no injected YAML frontmatter delimiter breaks out.
        Assert.Equal(2, lines.Count(l => l == "---"));

        Assert.Contains("id: \"sess-\\\"01\\\"\"", lines);
        Assert.Contains("title: \"需求评审: \\\"v2\\\"\\n---\\nevil: true\\t\\\\path\"", lines);
        Assert.Contains("date: \"2026-08-01\"", lines);
        Assert.Contains("group: \"项目: \\\"EchoNote\\\"\\r\\nnext: bad\"", lines);
        Assert.Contains("template: \"requirements\"", lines);
        Assert.Contains("speakers:", lines);
        Assert.Contains("  - \"李\\\"总\\\": A\\\\B\"", lines);
        Assert.Contains("  - \"我\"", lines);
        Assert.Contains("tags:", lines);
        Assert.Contains("  - \"架构\"", lines);
        Assert.Contains("  - \"Q3: 重点\"", lines);
        Assert.Contains("  - \"tag\\\"quote\"", lines);
        // Case-insensitive deduplication preserves first occurrence only.
        Assert.Equal(1, lines.Count(l => l == "  - \"架构\""));
    }

    [Fact]
    public void FrontmatterHandlesEmptySpeakersTagsGroupAndTemplateFallback()
    {
        var session = new Session
        {
            Id = "plain-1",
            Title = "Empty Meeting",
            StartedAt = new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Local),
            EndedAt = new DateTime(2026, 8, 2, 9, 10, 0, DateTimeKind.Local),
        };

        var yaml = SessionGroupExport.FormatFrontmatter(session, new GroupExportOptions(), SpeakerDisplayMode.Name);
        var lines = yaml.Replace("\r\n", "\n").Split('\n');

        Assert.Contains("id: \"plain-1\"", lines);
        Assert.Contains("title: \"Empty Meeting\"", lines);
        Assert.Contains("date: \"2026-08-02\"", lines);
        Assert.Contains("group: \"\"", lines);
        Assert.Contains($"template: \"{NoteTemplates.DefaultId}\"", lines);
        Assert.Contains("speakers: []", lines);
        Assert.Contains("tags: []", lines);
    }

    [Fact]
    public void TryWriteWithFrontmatterSupportsInPlaceUpdateAndProtectsUserFiles()
    {
        var session = Meeting("fm-1", "架构评审");
        var meetingFolder = Directory.CreateDirectory(Path.Combine(root, session.Id)).FullName;
        var exportFolder = Directory.CreateDirectory(Path.Combine(root, "obsidian")).FullName;
        var marker = $"<!-- Flora meeting {Convert.ToBase64String(Encoding.UTF8.GetBytes(session.Id))} -->";
        var opts = new GroupExportOptions(IncludeFrontmatter: true, GroupName: "EchoNote", Tags: ["架构", "评审"]);

        // First export with frontmatter: starts on line 1 with --- for Obsidian/Dataview, marker immediately after closing ---.
        Assert.True(SessionGroupExport.TryWrite(session, meetingFolder, exportFolder, SpeakerDisplayMode.Name, opts));
        var filePath = Path.Combine(exportFolder, SessionGroupExport.FileName(session));
        Assert.True(File.Exists(filePath));
        var firstContent = File.ReadAllText(filePath);
        var firstLines = firstContent.Replace("\r\n", "\n").Split('\n');
        Assert.Equal("---", firstLines[0]);
        var closingIdx = Array.IndexOf(firstLines, "---", 1);
        Assert.True(closingIdx > 1);
        Assert.Equal(marker, firstLines[closingIdx + 1]);
        Assert.Contains("  - \"张三\"", firstContent);
        Assert.Contains(TranscriptExport.Markdown(session, SpeakerDisplayMode.Name), firstContent);

        // Speaker rename + notes update -> replaces same owned file in place.
        session.VoiceNames!["1"] = "王总";
        session.Notes!.Summary = "Updated after rename";
        Assert.True(SessionGroupExport.TryWrite(session, meetingFolder, exportFolder, SpeakerDisplayMode.Name, opts));
        Assert.Single(Directory.GetFiles(exportFolder));
        var updatedContent = File.ReadAllText(filePath);
        Assert.Contains("  - \"王总\"", updatedContent);
        Assert.DoesNotContain("  - \"张三\"", updatedContent);
        Assert.Contains("Updated after rename", updatedContent);

        // User overwrites file with custom Obsidian frontmatter (without Flora marker) -> preserved!
        var userCustomDoc = "---\ntitle: \"My Manual Note\"\n---\nDo not overwrite me.\n";
        File.WriteAllText(filePath, userCustomDoc);
        Assert.True(SessionGroupExport.TryWrite(session, meetingFolder, exportFolder, SpeakerDisplayMode.Name, opts));
        Assert.Equal(userCustomDoc, File.ReadAllText(filePath));
        var numberedPath = Path.Combine(exportFolder, "2026-08-01 架构评审 (2).md");
        Assert.True(File.Exists(numberedPath));
        Assert.Equal(2, Directory.GetFiles(exportFolder).Length);
        Assert.Contains("Updated after rename", File.ReadAllText(numberedPath));
    }

    [Fact]
    public void LegacyFourArgExportUpgradesInPlaceToFrontmatterAndKeepsLegacyFormatByDefault()
    {
        var session = Meeting("compat-1", "周会");
        var meetingFolder = Directory.CreateDirectory(Path.Combine(root, session.Id)).FullName;
        var exportFolder = Directory.CreateDirectory(Path.Combine(root, "compat")).FullName;
        var marker = $"<!-- Flora meeting {Convert.ToBase64String(Encoding.UTF8.GetBytes(session.Id))} -->";

        // 4-arg legacy call must keep marker on line 1 with no YAML frontmatter.
        Assert.True(SessionGroupExport.TryWrite(session, meetingFolder, exportFolder, SpeakerDisplayMode.Name));
        var filePath = Path.Combine(exportFolder, SessionGroupExport.FileName(session));
        var legacyText = File.ReadAllText(filePath);
        Assert.StartsWith(marker + Environment.NewLine, legacyText);
        Assert.Contains(TranscriptExport.Markdown(session, SpeakerDisplayMode.Name), legacyText);

        // Upgrading the same owned export via 5-arg options replaces the file in place without duplication.
        var opts = new GroupExportOptions(IncludeFrontmatter: true, GroupName: "研发组", Tags: ["周会"]);
        Assert.True(SessionGroupExport.TryWrite(session, meetingFolder, exportFolder, SpeakerDisplayMode.Name, opts));
        Assert.Single(Directory.GetFiles(exportFolder));
        var upgraded = File.ReadAllText(filePath);
        Assert.StartsWith("---", upgraded);
        Assert.Contains(marker, upgraded);
        Assert.Contains("group: \"研发组\"", upgraded);
    }

    [Fact]
    public void TryWriteDeveloperBriefWritesAtomicallyUpdatesInPlaceAndAvoidsOverwritingExternalFiles()
    {
        var session = Meeting("brief-1", "支付:重构/方案?");
        var other = Meeting("brief-2", "支付:重构/方案?");
        var exportFolder = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var expectedName = "2026-08-01 支付_重构_方案_ - DevBrief.md";
        Assert.Equal(expectedName, SessionGroupExport.DeveloperBriefFileName(session));

        // 1. First write succeeds with expected sanitized name and devbrief marker.
        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, exportFolder, "# 开发需求\n\n- [ ] 实现功能 A", out var path1));
        Assert.Equal(Path.Combine(exportFolder, expectedName), path1);
        var marker1 = $"<!-- Flora devbrief {Convert.ToBase64String(Encoding.UTF8.GetBytes(session.Id))} -->";
        var content1 = File.ReadAllText(path1!);
        Assert.StartsWith(marker1 + Environment.NewLine, content1);
        Assert.Contains("- [ ] 实现功能 A", content1);

        // 2. Second write for same session replaces in place without creating duplicates.
        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, exportFolder, "# 开发需求\n\n- [ ] 实现功能 B", out var path2));
        Assert.Equal(path1, path2);
        Assert.Single(Directory.GetFiles(exportFolder));
        var content2 = File.ReadAllText(path2!);
        Assert.Contains("- [ ] 实现功能 B", content2);
        Assert.DoesNotContain("实现功能 A", content2);
        Assert.Equal(1, content2.Split(marker1).Length - 1);

        // 3. Another session with identical title/date does not overwrite session 1's file -> gets (2).
        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(other, exportFolder, "# 另一场开发需求", out var otherPath));
        Assert.Equal(Path.Combine(exportFolder, "2026-08-01 支付_重构_方案_ - DevBrief (2).md"), otherPath);
        Assert.Equal(2, Directory.GetFiles(exportFolder).Length);
        Assert.Contains("实现功能 B", File.ReadAllText(path1!));

        // 4. External/manual file occupying base name is never overwritten; owned (2) updates in place on repeat save.
        var externalFolder = Directory.CreateDirectory(Path.Combine(root, "external")).FullName;
        var externalFile = Path.Combine(externalFolder, expectedName);
        File.WriteAllText(externalFile, "# Hand-written engineering spec");

        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, externalFolder, "# Draft v1", out var extPath1));
        Assert.Equal(Path.Combine(externalFolder, "2026-08-01 支付_重构_方案_ - DevBrief (2).md"), extPath1);
        Assert.Equal("# Hand-written engineering spec", File.ReadAllText(externalFile));

        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, externalFolder, "# Draft v2", out var extPath2));
        Assert.Equal(extPath1, extPath2);
        Assert.Equal(2, Directory.GetFiles(externalFolder).Length);
        Assert.Equal("# Hand-written engineering spec", File.ReadAllText(externalFile));
        Assert.Contains("# Draft v2", File.ReadAllText(extPath2!));

        // 5. After external placeholder is removed, re-saving reclaims the canonical filename without leaving a duplicate (2).md.
        File.Delete(externalFile);
        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, externalFolder, "# Draft v3", out var reclaimedPath));
        Assert.Equal(externalFile, reclaimedPath);
        Assert.Single(Directory.GetFiles(externalFolder));
        Assert.False(File.Exists(extPath2!));
        Assert.Contains("# Draft v3", File.ReadAllText(reclaimedPath!));
        Assert.DoesNotContain("# Draft v2", File.ReadAllText(reclaimedPath!));
    }

    [Fact]
    public void TryWriteDeveloperBriefRejectsInvalidInputsAndMissingFolders()
    {
        var session = Meeting("brief-err", "测试");
        var missingFolder = Path.Combine(root, "does-not-exist");

        Assert.False(SessionGroupExport.TryWriteDeveloperBrief(session, missingFolder, "# Valid", out var p1));
        Assert.Null(p1);
        Assert.False(Directory.Exists(missingFolder));

        var validFolder = Directory.CreateDirectory(Path.Combine(root, "valid")).FullName;
        Assert.False(SessionGroupExport.TryWriteDeveloperBrief(session, validFolder, "   ", out var p2));
        Assert.Null(p2);

        var badSession = Meeting("", "测试");
        Assert.False(SessionGroupExport.TryWriteDeveloperBrief(badSession, validFolder, "# Valid", out var p3));
        Assert.Null(p3);

        // Colliding directory with the same name as target file is skipped safely to (2).
        Directory.CreateDirectory(Path.Combine(validFolder, SessionGroupExport.DeveloperBriefFileName(session)));
        Assert.True(SessionGroupExport.TryWriteDeveloperBrief(session, validFolder, "# Content", out var p4));
        Assert.Equal(Path.Combine(validFolder, "2026-08-01 测试 - DevBrief (2).md"), p4);
    }

    [Fact]
    public void FormatIdeContextIncludesMetadataSafetyNoticeAndBriefMarkdown()
    {
        var session = Meeting("ide-42", "登录改造\r\n注入标题");
        var brief = "# 开发需求与任务清单\n\n- [ ] 新增 OAuth 登录";

        var withGroup = SessionGroupExport.FormatIdeContext(session, brief, "核心平台\n项目");
        Assert.Contains("ide-42", withGroup);
        Assert.Contains("2026-08-01 14:30", withGroup);
        Assert.Contains("所属项目：核心平台 项目", withGroup);
        Assert.Contains("会议标题：登录改造  注入标题", withGroup);
        Assert.Contains("切勿将逐字稿", withGroup);
        Assert.Contains(brief, withGroup);

        var withoutGroup = SessionGroupExport.FormatIdeContext(session, brief);
        Assert.Contains("ide-42", withoutGroup);
        Assert.DoesNotContain("所属项目：", withoutGroup);
        Assert.Contains(brief, withoutGroup);
    }

    [Fact]
    public void DesktopWiringExposesAutoExportBatchExportAndDeveloperBriefButtons()
    {
        var floraDir = LocateFloraDir();

        var coreDir = Path.Combine(Path.GetDirectoryName(floraDir)!, "Flora.Core");
        var baseModel = File.ReadAllText(Path.Combine(coreDir, "AppModelBase.cs"));
        var appModel = File.ReadAllText(Path.Combine(floraDir, "AppModel.cs"));
        Assert.Contains("OnFinalNotes = OnFinalNotesAsync", baseModel);
        Assert.Contains("internal Task TryAutoExportAsync(string id, bool quiet = false)", appModel);
        Assert.Contains("OnFinalNotesAsync(string sessionId) => TryAutoExportAsync(sessionId);", appModel);
        Assert.Contains("new ConversationShelf(Paths.Roaming)", appModel);
        Assert.Contains("new GroupExportOptions(IncludeFrontmatter: true, GroupName: groupName, Tags: tags)", appModel);
        Assert.Contains("TryAutoExportAsync(sessionId, quiet: true)", appModel);
        Assert.Contains("internal Task<(int Exported, int Failed)> ExportGroupAsync(string groupId)", appModel);
        // Both RenameVoice and ReassignLineSpeaker trigger OnAfterVoiceOrLineMutation -> quiet auto-export.
        var reassignIdx = baseModel.IndexOf("public bool ReassignLineSpeaker(", StringComparison.Ordinal);
        Assert.True(reassignIdx > 0);
        var reassignSnippet = baseModel.Substring(reassignIdx, Math.Min(900, baseModel.Length - reassignIdx));
        Assert.Contains("OnAfterVoiceOrLineMutation(sessionId)", reassignSnippet);
        Assert.Contains("OnAfterVoiceOrLineMutation(string sessionId)", appModel);

        var inbox = File.ReadAllText(Path.Combine(floraDir, "InboxController.cs"));
        Assert.Contains("model.TryAutoExportAsync(handledId, quiet: true)", inbox);

        var main = File.ReadAllText(Path.Combine(floraDir, "MainWindow.xaml.cs"));
        var recCs = File.ReadAllText(Path.Combine(floraDir, "Workspaces", "RecordsLiveWorkspace.xaml.cs"));
        Assert.Contains("TodoCenter.CountPendingUnified(store, new ResearchBook(roaming))", main);
        var saveTitleIdx = recCs.IndexOf("private void SaveTitle()", StringComparison.Ordinal);
        Assert.True(saveTitleIdx > 0);
        var saveTitleSnippet = recCs.Substring(saveTitleIdx, Math.Min(400, recCs.Length - saveTitleIdx));
        Assert.Contains("model.TryAutoExportAsync(id, quiet: true)", saveTitleSnippet);

        var conversations = File.ReadAllText(Path.Combine(floraDir, "MainWindow.Conversations.cs"));
        var commitTagsIdx = conversations.IndexOf("internal void CommitTags()", StringComparison.Ordinal);
        var moveConvIdx = conversations.IndexOf("internal void MoveConversation(", StringComparison.Ordinal);
        Assert.True(commitTagsIdx > 0 && moveConvIdx > commitTagsIdx);
        Assert.Contains("model.TryAutoExportAsync(id, quiet: true)", conversations[commitTagsIdx..moveConvIdx]);
        var moveSnippet = conversations.Substring(moveConvIdx, Math.Min(900, conversations.Length - moveConvIdx));
        Assert.Contains("model.TryAutoExportAsync(id, quiet: true)", moveSnippet);

        var library = File.ReadAllText(Path.Combine(floraDir, "MainWindow.Library.cs"));
        Assert.Contains("MoveConversation(id, groupId)", library);

        var groupExport = File.ReadAllText(Path.Combine(floraDir, "MainWindow.GroupExport.cs"));
        Assert.Contains("立即导出本组已完成会议", groupExport);
        Assert.Contains("已导出 {0} 场，失败 {1} 场", groupExport);

        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var briefXaml = XDocument.Load(Path.Combine(floraDir, "Workspaces", "Inspector", "DevBriefInspectorPanel.xaml"));
        var buttonNames = briefXaml.Descendants(wp + "Button")
            .Select(b => (string?)b.Attribute(x + "Name"))
            .Where(n => n != null)
            .ToHashSet();
        Assert.Contains("SaveToProjectBtn", buttonNames);
        Assert.Contains("CopyIdeContextBtn", buttonNames);
        Assert.Contains("SaveBtn", buttonNames);

        var briefCs = File.ReadAllText(Path.Combine(floraDir, "Workspaces", "Inspector", "DevBriefInspectorPanel.xaml.cs"));
        Assert.Contains("SessionGroupExport.TryWriteDeveloperBrief(", briefCs);
        Assert.Contains("SessionGroupExport.FormatIdeContext(", briefCs);
        Assert.Contains("已复制 IDE 开发上下文", briefCs);
    }

    private static string LocateFloraDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Flora");
            if (File.Exists(Path.Combine(candidate, "Flora.csproj"))) return candidate;
        }
        throw new DirectoryNotFoundException("Cannot locate src/Flora.");
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
