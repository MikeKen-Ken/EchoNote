using System.Text;
using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Widget;
using AndroidX.AppCompat.Widget;
using Flora.Localization;

namespace Flora.App.UI;

/// TextView that highlights glossary-corrected phrases with an indigo dashed underline matching desktop SelectableText,
/// and optionally highlights search matches in yellow/indigo.
[Register("app.echonote.mobile.UI.GlossaryTextView")]
public sealed class GlossaryTextView : AppCompatTextView
{
    internal static Color SearchPassiveBg(Context ctx) => AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_search_highlight);
    internal static Color SearchPassiveFg(Context ctx) => AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_search_highlight_text);
    internal static Color SearchActiveBg(Context ctx) => AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_primary_btn_bg);
    internal static Color SearchActiveFg(Context ctx) => AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_on_primary);

    private readonly List<(int Start, int End)> fixRanges = [];
    private Paint? dashPaint;
    private Android.Graphics.Path? dashPath;

    private bool hasTranscriptState;
    private string? lastText;
    private string? lastFixesKey;
    private string? lastHighlightQuery;
    private int lastActiveMatchOrdinal = -1;
    private string? lastLanguage;

    public GlossaryTextView(Context context) : base(context) { }

    public GlossaryTextView(Context context, IAttributeSet? attrs) : base(context, attrs) { }

    public GlossaryTextView(Context context, IAttributeSet? attrs, int defStyleAttr)
        : base(context, attrs, defStyleAttr) { }

    private GlossaryTextView(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer) { }

    public string? FixesSummary { get; private set; }

    public void SetTranscriptText(string text, IReadOnlyList<LineFix>? fixes) =>
        SetTranscriptText(text, fixes, highlightQuery: null, activeMatchOrdinal: -1);

    public void SetTranscriptText(string text, IReadOnlyList<LineFix>? fixes, string? highlightQuery, int activeMatchOrdinal = -1)
    {
        text ??= "";
        var normalizedQuery = string.IsNullOrEmpty(highlightQuery) ? null : highlightQuery;
        var normalizedOrdinal = normalizedQuery == null ? -1 : activeMatchOrdinal;
        var fixesKey = BuildFixesKey(fixes);
        var lang = L.Language;

        if (hasTranscriptState
            && string.Equals(lastText, text, StringComparison.Ordinal)
            && string.Equals(lastFixesKey, fixesKey, StringComparison.Ordinal)
            && string.Equals(lastHighlightQuery, normalizedQuery, StringComparison.Ordinal)
            && lastActiveMatchOrdinal == normalizedOrdinal
            && string.Equals(lastLanguage, lang, StringComparison.Ordinal))
        {
            return;
        }

        hasTranscriptState = true;
        lastText = text;
        lastFixesKey = fixesKey;
        lastHighlightQuery = normalizedQuery;
        lastActiveMatchOrdinal = normalizedOrdinal;
        lastLanguage = lang;

        fixRanges.Clear();

        var marks = fixes?.Where(m => m.To.Length > 0)
            .OrderByDescending(m => m.To.Length)
            .ToList();

        var hasMarks = marks is { Count: > 0 };
        var hasQuery = normalizedQuery != null;

        if (hasMarks)
        {
            var descriptions = new List<string>();
            var i = 0;
            while (i < text.Length)
            {
                var hit = marks!.FirstOrDefault(m => string.CompareOrdinal(text, i, m.To, 0, m.To.Length) == 0);
                if (hit == null)
                {
                    i++;
                    continue;
                }

                fixRanges.Add((i, i + hit.To.Length));
                var froms = string.Join("、", marks!.Where(m => m.To == hit.To).Select(m => m.From).Distinct());
                var desc = L.F("识别为「{0}」，已按词库改成「{1}」", froms, hit.To);
                if (!descriptions.Contains(desc)) descriptions.Add(desc);
                i += hit.To.Length;
            }
            FixesSummary = descriptions.Count > 0 ? string.Join("\n", descriptions) : null;
        }
        else
        {
            FixesSummary = null;
        }

        if (hasQuery && text.IndexOf(normalizedQuery!, 0, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var spannable = new SpannableString(text);
            ApplySearchSpans(Context!, spannable, text, normalizedQuery!, normalizedOrdinal);
            TextFormatted = spannable;
        }
        else
        {
            Text = text;
        }

        Invalidate();
    }

    private static string BuildFixesKey(IReadOnlyList<LineFix>? fixes)
    {
        if (fixes == null || fixes.Count == 0) return "";
        if (fixes.Count == 1) return $"{fixes[0].From}\u001F{fixes[0].To}";
        var sb = new StringBuilder(fixes.Count * 16);
        for (var i = 0; i < fixes.Count; i++)
        {
            if (i > 0) sb.Append('\u001E');
            sb.Append(fixes[i].From).Append('\u001F').Append(fixes[i].To);
        }
        return sb.ToString();
    }

    public static void SetHighlightedText(TextView view, string text, string? highlightQuery, int activeMatchOrdinal = -1)
    {
        if (string.IsNullOrEmpty(highlightQuery) || string.IsNullOrEmpty(text))
        {
            view.Text = text;
            return;
        }

        var pos = text.IndexOf(highlightQuery, 0, StringComparison.OrdinalIgnoreCase);
        if (pos < 0)
        {
            view.Text = text;
            return;
        }

        var spannable = new SpannableString(text);
        ApplySearchSpans(view.Context!, spannable, text, highlightQuery, activeMatchOrdinal);
        view.TextFormatted = spannable;
    }

    private static void ApplySearchSpans(Context ctx, ISpannable spannable, string text, string query, int activeMatchOrdinal)
    {
        var activeBg = SearchActiveBg(ctx);
        var passiveBg = SearchPassiveBg(ctx);
        var activeFg = SearchActiveFg(ctx);
        var passiveFg = SearchPassiveFg(ctx);
        var pos = 0;
        var ordinal = 0;
        while ((pos = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var isActive = ordinal == activeMatchOrdinal;
            spannable.SetSpan(
                new BackgroundColorSpan(isActive ? activeBg : passiveBg),
                pos,
                pos + query.Length,
                SpanTypes.ExclusiveExclusive);
            spannable.SetSpan(
                new ForegroundColorSpan(isActive ? activeFg : passiveFg),
                pos,
                pos + query.Length,
                SpanTypes.ExclusiveExclusive);
            ordinal++;
            pos += query.Length;
        }
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (fixRanges.Count == 0 || Layout is not { } layout) return;

        var lineCount = layout.LineCount;
        if (lineCount <= 0) return;
        var maxOffset = layout.GetLineEnd(lineCount - 1);
        if (maxOffset <= 0) return;

        var dp = Resources?.DisplayMetrics?.Density ?? 1f;
        if (dashPaint == null)
        {
            dashPaint = new global::Android.Graphics.Paint(PaintFlags.AntiAlias)
            {
                StrokeWidth = 1.5f * dp,
            };
            dashPaint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
            dashPaint.SetPathEffect(new DashPathEffect([3f * dp, 2.5f * dp], 0f));
        }
        dashPaint.Color = AndroidTheme.ArgbColorOf(Context!, Resource.Color.flora_primary);
        dashPath ??= new Android.Graphics.Path();

        canvas.Save();
        canvas.Translate(TotalPaddingLeft, TotalPaddingTop);

        for (var idx = 0; idx < fixRanges.Count; idx++)
        {
            var (spanStart, spanEnd) = fixRanges[idx];
            if (spanStart < 0 || spanEnd <= spanStart || spanStart >= maxOffset) continue;
            if (spanEnd > maxOffset) spanEnd = maxOffset;

            var startLine = layout.GetLineForOffset(spanStart);
            var endLine = layout.GetLineForOffset(spanEnd);
            for (var line = startLine; line <= endLine; line++)
            {
                var segStart = line == startLine ? spanStart : layout.GetLineStart(line);
                var lineVisibleEnd = layout.GetLineVisibleEnd(line);
                var segEnd = line == endLine ? Math.Min(spanEnd, lineVisibleEnd) : lineVisibleEnd;
                if (segEnd <= segStart) continue;

                var x1 = layout.GetPrimaryHorizontal(segStart);
                var x2 = segEnd >= lineVisibleEnd
                    ? (layout.GetParagraphDirection(line) < 0 ? layout.GetLineLeft(line) : layout.GetLineRight(line))
                    : layout.GetPrimaryHorizontal(segEnd);

                var left = Math.Min(x1, x2);
                var right = Math.Max(x1, x2);
                if (right - left < 1f) continue;

                var y = layout.GetLineBaseline(line) + 2.5f * dp;
                dashPath.Reset();
                dashPath.MoveTo(left, y);
                dashPath.LineTo(right, y);
                canvas.DrawPath(dashPath, dashPaint);
            }
        }

        canvas.Restore();
    }
}
