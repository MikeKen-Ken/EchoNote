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
    internal static readonly Color SearchPassiveBg = Color.Rgb(0xFF, 0xEC, 0x8B);
    internal static readonly Color SearchPassiveFg = Color.Rgb(0x1E, 0x22, 0x35);
    internal static readonly Color SearchActiveBg = Color.Rgb(0x4F, 0x5B, 0xD5);
    internal static readonly Color SearchActiveFg = Color.White;

    private Paint? dashPaint;
    private Android.Graphics.Path? dashPath;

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
        var marks = fixes?.Where(m => m.To.Length > 0)
            .OrderByDescending(m => m.To.Length)
            .ToList();

        var hasMarks = marks is { Count: > 0 };
        var hasQuery = !string.IsNullOrEmpty(highlightQuery);

        if (!hasMarks && !hasQuery)
        {
            FixesSummary = null;
            Text = text;
            return;
        }

        var spannable = new SpannableString(text);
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

                var froms = string.Join("、", marks!.Where(m => m.To == hit.To).Select(m => m.From).Distinct());
                spannable.SetSpan(new GlossaryFixSpan(), i, i + hit.To.Length, SpanTypes.ExclusiveExclusive);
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

        if (hasQuery)
        {
            ApplySearchSpans(spannable, text, highlightQuery!, activeMatchOrdinal);
        }

        TextFormatted = spannable;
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
        ApplySearchSpans(spannable, text, highlightQuery, activeMatchOrdinal);
        view.TextFormatted = spannable;
    }

    private static void ApplySearchSpans(ISpannable spannable, string text, string query, int activeMatchOrdinal)
    {
        var pos = 0;
        var ordinal = 0;
        while ((pos = text.IndexOf(query, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var isActive = ordinal == activeMatchOrdinal;
            spannable.SetSpan(
                new BackgroundColorSpan(isActive ? SearchActiveBg : SearchPassiveBg),
                pos,
                pos + query.Length,
                SpanTypes.ExclusiveExclusive);
            spannable.SetSpan(
                new ForegroundColorSpan(isActive ? SearchActiveFg : SearchPassiveFg),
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
        if (TextFormatted is not ISpanned spanned || Layout is not { } layout) return;

        var spans = spanned.GetSpans(0, spanned.Length(), Java.Lang.Class.FromType(typeof(GlossaryFixSpan)));
        if (spans == null || spans.Length == 0) return;

        var dp = Resources?.DisplayMetrics?.Density ?? 1f;
        if (dashPaint == null)
        {
            dashPaint = new global::Android.Graphics.Paint(PaintFlags.AntiAlias)
            {
                Color = Color.Rgb(0x7E, 0x8B, 0xFF),
                StrokeWidth = 1.5f * dp,
            };
            dashPaint.SetStyle(global::Android.Graphics.Paint.Style.Stroke);
            dashPaint.SetPathEffect(new DashPathEffect([3f * dp, 2.5f * dp], 0f));
        }
        dashPath ??= new Android.Graphics.Path();

        canvas.Save();
        canvas.Translate(TotalPaddingLeft, TotalPaddingTop);

        foreach (var spanObj in spans)
        {
            var spanStart = spanned.GetSpanStart(spanObj);
            var spanEnd = spanned.GetSpanEnd(spanObj);
            if (spanStart < 0 || spanEnd <= spanStart) continue;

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

    private sealed class GlossaryFixSpan : Java.Lang.Object
    {
    }
}
