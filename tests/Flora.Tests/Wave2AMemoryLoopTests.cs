using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Flora.Tests;

[Collection("ProjectMemory")]
public sealed class Wave2AMemoryLoopTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("wave2a-memory-loop-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Flora", "Flora.csproj")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException("Cannot locate repository root.");
    }

    private static string FloraPath(string fileName) => Path.Combine(RepoRoot(), "src", "Flora", fileName);
    private static string CorePath(string fileName) => Path.Combine(RepoRoot(), "src", "Flora.Core", fileName);
    private static string ReadFlora(string fileName) => File.ReadAllText(FloraPath(fileName));

    [Fact]
    public void ProjectContextForPromptNeverIncludesCustomerOrSourcePrivacyFields()
    {
        var memory = new ProjectMemory(temp);
        var note = memory.Save(
            "group-privacy",
            MemoryKind.Decision,
            "签到功能延后到二期开发。",
            "内部来源-机密渠道-9981",
            customer: "保密客户-星辰科技");

        var prompt = ProjectContext.ForPrompt([note]);

        Assert.Contains("签到功能延后到二期开发。", prompt);
        Assert.Contains("Decision", prompt);
        Assert.DoesNotContain("保密客户-星辰科技", prompt);
        Assert.DoesNotContain("内部来源-机密渠道-9981", prompt);
        Assert.DoesNotContain(note.Id, prompt);
        Assert.DoesNotContain(note.GroupId, prompt);

        // Ensure CoachReview.cs and CoachBrief.cs never leak ProjectNote.Customer into any prompt.
        var reviewCs = File.ReadAllText(CorePath("CoachReview.cs"));
        var briefCs = File.ReadAllText(CorePath("CoachBrief.cs"));
        Assert.DoesNotContain(".Customer", reviewCs);
        Assert.DoesNotContain(".Customer", briefCs);
    }

    [Fact]
    public void ProjectMemoryUpdatePreservesOptimisticConcurrencyAndHandlesDeletedPrior()
    {
        var memory = new ProjectMemory(temp);
        var prior = memory.Save("grp-1", MemoryKind.Requirement, "签到功能周三上线。", "上次周会", customer: "客户甲");
        var concurrentUpdate = memory.Save("grp-1", prior.Kind, "签到功能周四上线。", "邮件确认", original: prior);

        // Stale prior must be rejected by optimistic concurrency check.
        Assert.Throws<InvalidOperationException>(() =>
            memory.Save("grp-1", prior.Kind, "签到功能改为周五上线。", "实时会议", original: prior));

        // Saving against the latest version succeeds and keeps Customer intact.
        var saved = memory.Save("grp-1", concurrentUpdate.Kind, "签到功能改为周五上线。", "实时会议",
            original: concurrentUpdate, customer: concurrentUpdate.Customer);
        Assert.Equal(prior.Id, saved.Id);
        Assert.Equal("客户甲", saved.Customer);
        Assert.Equal("签到功能改为周五上线。", saved.Text);
        Assert.Equal("实时会议", saved.Source);

        // After deletion, lookup by Id returns null so callers safely downgrade to draft creation.
        memory.Remove(saved);
        Assert.Null(memory.Read("grp-1").FirstOrDefault(n => n.Id == saved.Id));
        var recreated = memory.Save("grp-1", saved.Kind, saved.Text, saved.Source, original: null, customer: saved.Customer);
        Assert.NotEqual(saved.Id, recreated.Id);
        Assert.Equal("客户甲", recreated.Customer);
    }

    [Fact]
    public void ProjectMemoryCustomerAndKeywordFilteringContractMatchesStoredData()
    {
        var memory = new ProjectMemory(temp);
        var n1 = memory.Save("grp-filter", MemoryKind.Requirement, "首页支持暗黑模式", "产品周会 · 10:05", customer: "客户甲");
        var n2 = memory.Save("grp-filter", MemoryKind.Decision, "导出增加 YAML 头部", "客户微信", customer: "客户乙");
        var n3 = memory.Save("grp-filter", MemoryKind.Constraint, "离线部署不连外网", "架构评审", customer: "");
        var n4 = memory.Save("grp-filter", MemoryKind.Preference, "报价单优先 PDF 格式", "电话沟通", customer: "客户甲");

        var rows = memory.Read("grp-filter");
        var customers = rows.Select(n => n.Customer.Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(c => c, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(2, customers.Length);
        Assert.Contains("客户甲", customers);
        Assert.Contains("客户乙", customers);

        static bool Matches(ProjectNote n, string? customer, string query)
        {
            if (!string.IsNullOrEmpty(customer) && !string.Equals(n.Customer, customer, StringComparison.Ordinal))
                return false;
            var q = query.Trim();
            if (q.Length == 0) return true;
            return n.Text.Contains(q, StringComparison.OrdinalIgnoreCase)
                || n.Source.Contains(q, StringComparison.OrdinalIgnoreCase)
                || n.Customer.Contains(q, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(2, rows.Count(n => Matches(n, "客户甲", "")));
        Assert.Equal(n2.Id, Assert.Single(rows, n => Matches(n, null, "yaml")).Id);
        Assert.Equal(n3.Id, Assert.Single(rows, n => Matches(n, null, "架构评审")).Id);
        Assert.Equal(n4.Id, Assert.Single(rows, n => Matches(n, "客户甲", "pdf")).Id);
        Assert.Empty(rows.Where(n => Matches(n, "客户乙", "暗黑模式")));
        Assert.Equal(n1.Id, Assert.Single(rows, n => Matches(n, "客户甲", "暗黑模式")).Id);
    }

    [Fact]
    public void ProjectMemoryWindowXamlAndCodeBehindImplementFiltersAndDraftFactoriesSafely()
    {
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var doc = XDocument.Load(FloraPath("ProjectMemoryWindow.xaml"));
        var customerFilter = doc.Descendants(wp + "ComboBox")
            .Single(e => (string?)e.Attribute(x + "Name") == "CustomerFilter");
        Assert.Equal("CustomerFilterChanged", (string?)customerFilter.Attribute("SelectionChanged"));

        var memoryQuery = doc.Descendants(wp + "TextBox")
            .Single(e => (string?)e.Attribute(x + "Name") == "MemoryQuery");
        Assert.Equal("MemoryQueryChanged", (string?)memoryQuery.Attribute("TextChanged"));

        var diffHint = doc.Descendants(wp + "Border")
            .Single(e => (string?)e.Attribute(x + "Name") == "DiffHint");
        Assert.Equal("Collapsed", (string?)diffHint.Attribute("Visibility"));
        Assert.Contains(diffHint.Descendants(wp + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "DiffTitle");
        Assert.Contains(diffHint.Descendants(wp + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "DiffSummary");
        Assert.Contains(diffHint.Descendants(wp + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "DiffPrior");

        var cs = ReadFlora("ProjectMemoryWindow.xaml.cs");
        // Original constructor signature stays 100% compatible for ResearchWindow & existing callers.
        Assert.Contains("internal ProjectMemoryWindow(AppModel model, string? groupId = null, Evidence? seed = null)", cs);

        // Required static factories.
        Assert.Contains("internal static ProjectMemoryWindow ForUpdate(AppModel model, ProjectNote prior, string proposedText,", cs);
        Assert.Contains("string proposedSource, string? diffSummary = null)", cs);
        Assert.Contains("internal static ProjectMemoryWindow ForDraft(AppModel model, string? groupId, MemoryKind kind,", cs);
        Assert.Contains("string text, string source, string? banner = null)", cs);

        // Filtering preserves right-hand draft without resetting editor fields.
        Assert.Contains("ApplyFilter(preserveEditing: true);", cs);
        Assert.Contains("private void CustomerFilterChanged(", cs);
        Assert.Contains("private void MemoryQueryChanged(", cs);
        Assert.Contains("L.T(\"全部客户\")", cs);

        // ForUpdate guards unread/removed-group states, selects prior when present, downgrades to new-note mode only when truly deleted, and never auto-saves.
        var forUpdateBody = Regex.Match(cs, @"(?s)private void ApplyUpdateDraft\(.*?\r?\n    \}");
        Assert.True(forUpdateBody.Success);
        Assert.Contains("if (!readable) return;", forUpdateBody.Value);
        Assert.Contains("if (!GroupExists)", forUpdateBody.Value);
        Assert.Contains("allNotes.FirstOrDefault(n => n.Id == prior.Id)", forUpdateBody.Value);
        Assert.Contains("ShowDiffHint(", forUpdateBody.Value);
        Assert.Contains("Edit(null);", forUpdateBody.Value);
        Assert.DoesNotContain("memory.Save(", forUpdateBody.Value);
        Assert.True(forUpdateBody.Value.IndexOf("if (!readable) return;", StringComparison.Ordinal) <
            forUpdateBody.Value.IndexOf("Body.Text =", StringComparison.Ordinal));
        Assert.True(forUpdateBody.Value.IndexOf("if (!GroupExists)", StringComparison.Ordinal) <
            forUpdateBody.Value.IndexOf("Body.Text =", StringComparison.Ordinal));

        var forDraftBody = Regex.Match(cs, @"(?s)private void ApplyDraft\(.*?\r?\n    \}");
        Assert.True(forDraftBody.Success);
        Assert.Contains("if (!readable) return;", forDraftBody.Value);
        Assert.Contains("if (group != null && !GroupExists)", forDraftBody.Value);
        Assert.DoesNotContain("memory.Save(", forDraftBody.Value);
        Assert.True(forDraftBody.Value.IndexOf("if (!readable) return;", StringComparison.Ordinal) <
            forDraftBody.Value.IndexOf("Body.Text =", StringComparison.Ordinal));
        Assert.True(forDraftBody.Value.IndexOf("if (group != null && !GroupExists)", StringComparison.Ordinal) <
            forDraftBody.Value.IndexOf("Body.Text =", StringComparison.Ordinal));

        // Only SaveClick commits to ProjectMemory, preserving original: editing optimistic concurrency.
        Assert.Single(Regex.Matches(cs, @"memory\.Save\("));
        Assert.Contains("memory.Save(group.Id, (MemoryKind)Category.SelectedIndex, Body.Text, Origin.Text, editing, CustomerBox.Text)", cs);
    }

    [Fact]
    public void NotesWindowCoachAddsUpdateMemoryTrackPromiseAndCopyReplyButtons()
    {
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var doc = XDocument.Load(FloraPath("NotesWindow.xaml"));

        var changePanel = doc.Descendants(wp + "Border")
            .Single(e => (string?)e.Attribute(x + "Name") == "ChangePanel");
        var updateBtn = changePanel.Descendants(wp + "Button")
            .Single(e => (string?)e.Attribute(x + "Name") == "UpdateMemoryBtn");
        Assert.Equal("UpdateMemory_Click", (string?)updateBtn.Attribute("Click"));

        var promisePanel = doc.Descendants(wp + "Border")
            .Single(e => (string?)e.Attribute(x + "Name") == "PromisePanel");
        var trackBtn = promisePanel.Descendants(wp + "Button")
            .Single(e => (string?)e.Attribute(x + "Name") == "TrackPromiseBtn");
        Assert.Equal("TrackPromise_Click", (string?)trackBtn.Attribute("Click"));

        var coachResult = doc.Descendants(wp + "StackPanel")
            .Single(e => (string?)e.Attribute(x + "Name") == "CoachResult");
        var copyBtn = coachResult.Descendants(wp + "Button")
            .Single(e => (string?)e.Attribute(x + "Name") == "CopyReplyBtn");
        Assert.Equal("CopyReply_Click", (string?)copyBtn.Attribute("Click"));

        var cs = ReadFlora("NotesWindow.Coach.cs");
        // UpdateMemory_Click delegates directly to ProjectMemoryWindow.ForUpdate so read errors never degrade into duplicate drafts.
        var updateHandler = Regex.Match(cs, @"(?s)private void UpdateMemory_Click\(.*?\r?\n    \}");
        Assert.True(updateHandler.Success);
        Assert.Contains("brief?.Review?.Comparison", updateHandler.Value);
        Assert.Contains("ProjectMemoryWindow.ForUpdate(model, prior,", updateHandler.Value);
        Assert.DoesNotContain("ProjectMemoryWindow.ForDraft(", updateHandler.Value);
        Assert.DoesNotContain("catch", updateHandler.Value);
        Assert.DoesNotContain(".Save(", updateHandler.Value);

        // TrackPromise_Click routes to Followup promises without auto-creating any todo.
        var trackHandler = Regex.Match(cs, @"(?s)private void TrackPromise_Click\(.*?\r?\n    \}");
        Assert.True(trackHandler.Success);
        Assert.Contains("host.Followup.PreparePromises(", trackHandler.Value);
        Assert.Contains("host.FollowupBtn.RaiseEvent(", trackHandler.Value);
        Assert.DoesNotContain("ResearchBook", trackHandler.Value);
        Assert.DoesNotContain(".Confirm(", trackHandler.Value);

        // CopyReply_Click copies CoachReply.Text, provides transient feedback, and resets on RenderCoach/Loaded/Unloaded.
        var copyHandler = Regex.Match(cs, @"(?s)private async void CopyReply_Click\(.*?\r?\n    \}");
        Assert.True(copyHandler.Success);
        Assert.Contains("CoachReply.Text", copyHandler.Value);
        Assert.Contains("✓ 已复制", copyHandler.Value);
        Assert.Contains("copyReplyFeedbackActive = true;", copyHandler.Value);
        Assert.Contains("copyReplyFeedbackActive = false;", copyHandler.Value);
        Assert.Contains("ResetCopyReplyButton();", copyHandler.Value);
        Assert.Contains("CopyReplyBtn.ClearValue(System.Windows.Controls.Control.ForegroundProperty);", cs);
        Assert.Contains("Loaded += (_, _) =>", cs);
        Assert.Contains("Unloaded += (_, _) =>", cs);
        Assert.Contains("if (copyReplyDirty && (nextReply != CoachReply.Text || !copyReplyFeedbackActive))", cs);
        Assert.Contains("Clipboard.SetDataObject(", cs);
    }

    [Fact]
    public void CoachHistoryViewAddsSaveMemoryButtonWiredToForDraft()
    {
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var doc = XDocument.Load(FloraPath("CoachHistoryView.xaml"));
        var details = doc.Descendants(wp + "Expander")
            .Single(e => (string?)e.Attribute(x + "Name") == "Details");
        var saveMemoryBtn = details.Descendants(wp + "Button")
            .Single(e => (string?)e.Attribute(x + "Name") == "SaveMemoryBtn");
        Assert.Equal("SaveMemory_Click", (string?)saveMemoryBtn.Attribute("Click"));

        var cs = ReadFlora("CoachHistoryView.xaml.cs");
        var handler = Regex.Match(cs, @"(?s)private void SaveMemory_Click\(.*?\r?\n    \}");
        Assert.True(handler.Success);
        Assert.Contains("entry.Difference", handler.Value);
        Assert.Contains("entry.Focus", handler.Value);
        Assert.Contains("entry.Quote", handler.Value);
        Assert.Contains("activeStore.GroupOf(meetingId)", handler.Value);
        Assert.Contains("MainWindow.DisplayTitle(session)", handler.Value);
        Assert.Contains("TranscriptExport.Clock(entry.At)", handler.Value);
        Assert.Contains("ProjectMemoryWindow.ForDraft(", handler.Value);
        Assert.DoesNotContain(".Save(", handler.Value);
    }

    [Fact]
    public void FollowupViewAddsSaveChangeMemoryVisibleOnlyInChangeModeAndSupportsPromiseFocus()
    {
        XNamespace wp = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var doc = XDocument.Load(FloraPath("FollowupView.xaml"));
        var contentArea = doc.Descendants(wp + "StackPanel")
            .Single(e => (string?)e.Attribute(x + "Name") == "ContentArea");
        var saveChangeBtn = contentArea.Descendants(wp + "Button")
            .Single(e => (string?)e.Attribute(x + "Name") == "SaveChangeMemory");
        Assert.Equal("SaveChangeMemory_Click", (string?)saveChangeBtn.Attribute("Click"));
        Assert.Equal("Collapsed", (string?)saveChangeBtn.Attribute("Visibility"));

        var cs = ReadFlora("FollowupView.xaml.cs");
        Assert.Contains("SaveChangeMemory.Visibility = row.Change == null ? Visibility.Collapsed : Visibility.Visible;", cs);
        Assert.Contains("SaveChangeMemory.Visibility = Visibility.Collapsed;", cs);
        Assert.Contains("SaveChangeMemory.IsEnabled =", cs);

        var handler = Regex.Match(cs, @"(?s)private void SaveChangeMemory_Click\(.*?\r?\n    \}");
        Assert.True(handler.Success);
        Assert.Contains("Row { Change: { } change }", handler.Value);
        Assert.Contains("change.After.Text", handler.Value);
        Assert.Contains("change.Before.Text", handler.Value);
        Assert.Contains("model.Store.GroupOf(", handler.Value);
        Assert.Contains("ProjectMemoryWindow.ForDraft(", handler.Value);
        Assert.DoesNotContain("memory.Save(", handler.Value);

        // Promise deep-link entry switches to Mode 1 (承诺跟进) without auto-saving, guards editing/busy before setting pending quote, and skips empty Latest text.
        Assert.Contains("internal void PreparePromises(", cs);
        var focusHandler = Regex.Match(cs, @"(?s)internal void FocusPromises\(.*?\r?\n    \}");
        Assert.True(focusHandler.Success);
        Assert.Contains("editing || busy", focusHandler.Value);
        Assert.True(focusHandler.Value.IndexOf("editing || busy", StringComparison.Ordinal) <
            focusHandler.Value.IndexOf("pendingPromiseQuote =", StringComparison.Ordinal));
        Assert.Contains("!string.IsNullOrEmpty(r.Latest?.Text)", cs);
        Assert.Contains("ModePick.SelectedIndex = 1;", cs);

        // Behavioral check: MeetingReview.Load surfaces a requirement change pair with Before and After lines.
        var store = new SessionStore(temp);
        var group = store.CreateGroup("核心项目");
        var baseTime = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        Session AddMeeting(int offsetMinutes, string title, string lineText)
        {
            var s = store.Begin();
            store.Mutate(s.Id, item =>
            {
                item.StartedAt = baseTime.AddMinutes(offsetMinutes);
                item.Title = title;
                item.Renamed = true;
                item.Lines.Add(new() { Id = "l1", T = 10, End = 15, Src = lineText, Speaker = "them", Voice = 1 });
            });
            store.End();
            store.MoveToGroup(s.Id, group.Id);
            return s;
        }

        AddMeeting(0, "需求初版", "签到功能周三上线。");
        AddMeeting(30, "排期变更", "签到功能改为周五上线。");

        var review = MeetingReview.Load(store, null, group.Id, [], new Dictionary<string, ConversationMark>(),
            new ResearchData([], new()), SpeakerDisplayMode.Name, default);
        var change = Assert.Single(review.Changes);
        Assert.Equal("签到功能周三上线。", change.Before.Text);
        Assert.Equal("签到功能改为周五上线。", change.After.Text);
    }
}
