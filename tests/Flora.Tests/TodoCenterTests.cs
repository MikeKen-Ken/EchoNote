using Xunit;

namespace Flora.Tests;

public sealed class TodoCenterTests
{
    [Fact]
    public void Collect_DeduplicatesTodos_TogglePersists_AndExportsValidIcs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"flora-todos-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionStore(dir);
            var s = store.Begin();
            store.Mutate(s.Id, x =>
            {
                x.Title = "支付项目周会";
                x.StartedAt = new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
                x.Lines.Add(new TranscriptLine { Id = "l1", T = 10, Speaker = "them", Src = "周五前修复网关超时" });
                x.Notes = new MeetingNotes
                {
                    Summary = "讨论网关超时",
                    Todos =
                    [
                        new NoteItem { Text = "修复网关超时配置", Owner = "Daniel", Due = "12月4日（周五）" },
                        new NoteItem { Text = "同步发布说明", Owner = "Priya" },
                    ],
                    Sections =
                    [
                        new NoteSection
                        {
                            Key = "todos",
                            Title = "待办事项",
                            Style = "todo",
                            Items = [new NoteItem { Text = "修复网关超时配置", Owner = "Daniel", Due = "12月4日（周五）" }],
                        },
                    ],
                };
            });
            store.End();

            // Collect deduplicates the same item appearing in both Todos and Sections.
            var items = TodoCenter.Collect(store);
            Assert.Equal(2, items.Count);
            Assert.Equal("修复网关超时配置", items[0].Text);
            Assert.Equal(new DateTime(2026, 12, 4), items[0].DueDate);
            Assert.False(items[0].Done);

            // Toggle completion persists across disk reload.
            Assert.True(store.ToggleTodoDone(s.Id, "修复网关超时配置", "Daniel", "12月4日（周五）"));
            var reloaded = new SessionStore(dir);
            var after = TodoCenter.Collect(reloaded);
            Assert.Equal(2, after.Count);
            // Unfinished items sort before completed items.
            Assert.Equal("同步发布说明", after[0].Text);
            Assert.False(after[0].Done);
            Assert.Equal("修复网关超时配置", after[1].Text);
            Assert.True(after[1].Done);

            // Export RFC 5545 .ics calendar.
            var ics = TodoCenter.ExportIcs(after);
            Assert.Contains("BEGIN:VCALENDAR\r\n", ics);
            Assert.Contains("DTSTART;VALUE=DATE:20261204\r\n", ics);
            Assert.Contains("SUMMARY:[Daniel] 修复网关超时配置\r\n", ics);
            Assert.Contains("STATUS:COMPLETED\r\n", ics);
            Assert.Contains("END:VCALENDAR\r\n", ics);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ParseDueDate_HandlesYearRollover_AndIsoDates()
    {
        var decMeeting = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Local);
        Assert.Equal(new DateTime(2027, 1, 5), TodoCenter.ParseDueDate("1月5日（周二）", decMeeting));
        Assert.Equal(new DateTime(2026, 12, 28), TodoCenter.ParseDueDate("2026-12-28", decMeeting));
        Assert.Null(TodoCenter.ParseDueDate("下周尽快", decMeeting));
    }
}
