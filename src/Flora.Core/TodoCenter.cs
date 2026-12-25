using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Flora;

/// One aggregated action item surfaced across all meetings in the Global Todo Center.
public sealed record TodoEntry(
    string SessionId,
    string SessionTitle,
    DateTime MeetingStartedAt,
    string? GroupId,
    string GroupName,
    string Text,
    string? Owner,
    string? Due,
    DateTime? DueDate,
    bool Done,
    double? T);

/// Cross-meeting action item aggregator, date resolver, and RFC 5545 (.ics) calendar exporter.
public static partial class TodoCenter
{
    public static bool IsTodoSection(NoteSection section) =>
        string.Equals(section.Style, "todo", StringComparison.OrdinalIgnoreCase)
        || string.Equals(section.Key, "todos", StringComparison.OrdinalIgnoreCase);

    /// Aggregates deduplicated action items across meetings (unfinished first, nearest due date first, then newest meeting).
    public static List<TodoEntry> Collect(SessionStore store, bool includeArchived = false)
    {
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var list = new List<TodoEntry>();

        foreach (var live in store.All)
        {
            if (!includeArchived && store.IsArchived(live.Id)) continue;
            var s = store.SnapshotNotesMetadata(live.Id);
            if (s == null) continue;
            var notes = s.Notes;
            if (notes == null) continue;

            var gid = store.GroupOf(s.Id);
            var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : "";
            var localStart = s.StartedAt.ToLocalTime();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rawItems = new List<NoteItem>();
            if (notes.Sections is { Count: > 0 } sections)
            {
                foreach (var sec in sections)
                    if (IsTodoSection(sec)) rawItems.AddRange(sec.Items);
            }
            rawItems.AddRange(notes.Todos);

            foreach (var item in rawItems)
            {
                var cleanText = (item.Text ?? "").Trim();
                if (cleanText.Length == 0) continue;
                var cleanOwner = string.IsNullOrWhiteSpace(item.Owner) ? null : item.Owner.Trim();
                var cleanDue = string.IsNullOrWhiteSpace(item.Due) ? null : item.Due.Trim();
                var dedupKey = $"{cleanText}|{cleanOwner ?? ""}|{cleanDue ?? ""}";
                if (!seen.Add(dedupKey)) continue;

                var dueDate = ParseDueDate(cleanDue, localStart);
                list.Add(new TodoEntry(
                    s.Id,
                    s.DisplayTitle,
                    s.StartedAt,
                    gid,
                    gName,
                    cleanText,
                    cleanOwner,
                    cleanDue,
                    dueDate,
                    item.Done == true,
                    item.T));
            }
        }

        return list
            .OrderBy(t => t.Done)
            .ThenBy(t => t.DueDate.HasValue ? 0 : 1)
            .ThenBy(t => t.DueDate ?? DateTime.MaxValue)
            .ThenByDescending(t => t.MeetingStartedAt)
            .ToList();
    }

    /// Parses common Chinese and ISO due-date strings ("11月6日（周三）", "2026-12-05", "12/05") relative to the meeting's local date.
    public static DateTime? ParseDueDate(string? due, DateTime referenceLocal)
    {
        if (string.IsNullOrWhiteSpace(due)) return null;
        var s = due.Trim();

        var iso = IsoDateRegex().Match(s);
        if (iso.Success
            && int.TryParse(iso.Groups[1].Value, out var y)
            && int.TryParse(iso.Groups[2].Value, out var m)
            && int.TryParse(iso.Groups[3].Value, out var d)
            && TryBuildDate(y, m, d, out var isoDt))
            return isoDt;

        var cn = CnDateRegex().Match(s);
        if (cn.Success
            && int.TryParse(cn.Groups[1].Value, out var cm)
            && int.TryParse(cn.Groups[2].Value, out var cd))
        {
            var year = referenceLocal.Year;
            if (TryBuildDate(year, cm, cd, out var dt))
            {
                // Roll to next year if e.g. a Dec meeting mentions Jan 5.
                if (dt < referenceLocal.Date.AddDays(-60) && TryBuildDate(year + 1, cm, cd, out var nextYear))
                    return nextYear;
                return dt;
            }
        }

        var slash = SlashDateRegex().Match(s);
        if (slash.Success
            && int.TryParse(slash.Groups[1].Value, out var sm)
            && int.TryParse(slash.Groups[2].Value, out var sd))
        {
            var year = referenceLocal.Year;
            if (TryBuildDate(year, sm, sd, out var dt))
            {
                if (dt < referenceLocal.Date.AddDays(-60) && TryBuildDate(year + 1, sm, sd, out var nextYear))
                    return nextYear;
                return dt;
            }
        }

        return null;
    }

    private static bool TryBuildDate(int year, int month, int day, out DateTime dt)
    {
        dt = default;
        if (year is < 2000 or > 2100 || month is < 1 or > 12 || day is < 1 or > 31) return false;
        if (day > DateTime.DaysInMonth(year, month)) return false;
        dt = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local);
        return true;
    }

    /// Exports action items as an RFC 5545 iCalendar (.ics) file compatible with Outlook, Windows, Apple, and Android calendars.
    public static string ExportIcs(IEnumerable<TodoEntry> items, string calendarName = "EchoNote Todos")
    {
        var sb = new StringBuilder();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//Flora//Meeting Todos//ZH\r\n");
        sb.Append("CALSCALE:GREGORIAN\r\n");
        sb.Append("X-WR-CALNAME:").Append(EscapeIcs(calendarName)).Append("\r\n");

        foreach (var item in items)
        {
            var startDate = (item.DueDate ?? item.MeetingStartedAt.ToLocalTime().Date.AddDays(1)).Date;
            var endDate = startDate.AddDays(1);
            var uidSeed = $"{item.SessionId}|{item.Text}|{item.Owner}|{item.Due}";
            var uidHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uidSeed))).ToLowerInvariant()[..16];

            var summary = string.IsNullOrWhiteSpace(item.Owner)
                ? item.Text
                : $"[{item.Owner}] {item.Text}";

            var descParts = new List<string> { $"来源会议：{item.SessionTitle}" };
            if (!string.IsNullOrWhiteSpace(item.Owner)) descParts.Add($"负责人：{item.Owner}");
            if (!string.IsNullOrWhiteSpace(item.Due)) descParts.Add($"截止：{item.Due}");
            if (!string.IsNullOrWhiteSpace(item.GroupName)) descParts.Add($"分组：{item.GroupName}");

            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append("UID:flora-todo-").Append(uidHash).Append("@flora.local\r\n");
            sb.Append("DTSTAMP:").Append(stamp).Append("\r\n");
            sb.Append("DTSTART;VALUE=DATE:").Append(startDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("DTEND;VALUE=DATE:").Append(endDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append("SUMMARY:").Append(EscapeIcs(summary)).Append("\r\n");
            sb.Append("DESCRIPTION:").Append(EscapeIcs(string.Join("\n", descParts))).Append("\r\n");
            sb.Append("STATUS:").Append(item.Done ? "COMPLETED" : "CONFIRMED").Append("\r\n");
            sb.Append("END:VEVENT\r\n");
        }

        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string EscapeIcs(string value) =>
        value.Replace("\\", "\\\\")
             .Replace(";", "\\;")
             .Replace(",", "\\,")
             .Replace("\r\n", "\\n")
             .Replace("\r", "\\n")
             .Replace("\n", "\\n");

    [GeneratedRegex(@"(\d{4})[-/年](\d{1,2})[-/月](\d{1,2})")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"(\d{1,2})\s*月\s*(\d{1,2})\s*[日号]?")]
    private static partial Regex CnDateRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})/(\d{1,2})(?!\d)")]
    private static partial Regex SlashDateRegex();
}
