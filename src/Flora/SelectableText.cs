using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace Flora.App;

/// Read-only document text that keeps the notes' inline styling and supports native selection/copy.
public sealed class SelectableText : RichTextBox
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(SelectableText), new PropertyMetadata("", (d, _) => ((SelectableText)d).ScheduleRender()));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// Words the glossary corrected in `Text`: drawn with a dashed underline, the tooltip saying what
    /// was heard.
    public static readonly DependencyProperty MarksProperty = DependencyProperty.Register(nameof(Marks), typeof(IReadOnlyList<Flora.LineFix>),
        typeof(SelectableText), new PropertyMetadata(null, (d, _) => ((SelectableText)d).ScheduleRender()));

    public IReadOnlyList<Flora.LineFix>? Marks { get => (IReadOnlyList<Flora.LineFix>?)GetValue(MarksProperty); set => SetValue(MarksProperty, value); }

    private static readonly TextDecorationCollection Dashed = MakeDashed();

    private static TextDecorationCollection MakeDashed()
    {
        var pen = new Pen(Theme.Primary, 1.2) { DashStyle = new DashStyle([2, 2], 0) };
        var c = new TextDecorationCollection { new TextDecoration(TextDecorationLocation.Underline, pen, 1, TextDecorationUnit.FontRecommended, TextDecorationUnit.FontRecommended) };
        return c;
    }

    private readonly List<(TextRange Range, Brush Ink, Brush Back)> painted = [];
    private string? renderedText;
    private string? renderedMarksKey;
    private bool renderPending;
    private bool renderQueued;
    private string activeHighlight = "";
    private bool autoSizeSingleLine;
    private string? singleLineText;
    internal bool HasHighlight => activeHighlight.Length > 0 || painted.Count > 0;

    internal static double ResolvePixelsPerDip(double pixelsPerDip) =>
        double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1.0;

    private double CurrentPixelsPerDip() =>
        ResolvePixelsPerDip(VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void UpdateSingleLineWidth(double pixelsPerDip)
    {
        if (!autoSizeSingleLine || singleLineText == null) return;
        var formatted = new FormattedText(singleLineText, System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            FontSize, Foreground ?? Brushes.Black, ResolvePixelsPerDip(pixelsPerDip));
        // WPF reserves a five-pixel document gutter on either side of RichTextBox.
        Width = Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + 16;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (autoSizeSingleLine) UpdateSingleLineWidth(newDpi.PixelsPerDip);
    }

    private static string ComputeMarksKey(IReadOnlyList<Flora.LineFix>? marks)
    {
        if (marks is not { Count: > 0 }) return "";
        var sb = new StringBuilder(marks.Count * 16);
        for (var i = 0; i < marks.Count; i++)
        {
            var m = marks[i];
            if (m.To.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\u001E');
            sb.Append(m.From).Append('\u001F').Append(m.To);
        }
        return sb.ToString();
    }

    private void ScheduleRender()
    {
        var text = Text ?? "";
        var marksKey = ComputeMarksKey(Marks);
        if (!renderPending && string.Equals(text, renderedText, StringComparison.Ordinal) &&
            string.Equals(marksKey, renderedMarksKey, StringComparison.Ordinal))
            return;

        renderPending = true;
        InvalidateMeasure();
        if (renderQueued) return;
        renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(FlushScheduledRender));
    }

    private void FlushScheduledRender()
    {
        renderQueued = false;
        if (renderPending) Render();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (renderPending) Render();
        return base.MeasureOverride(constraint);
    }

    private void Render(bool reapplyHighlight = true)
    {
        renderPending = false;
        var text = Text ?? "";
        var marksKey = ComputeMarksKey(Marks);
        if (string.Equals(text, renderedText, StringComparison.Ordinal) &&
            string.Equals(marksKey, renderedMarksKey, StringComparison.Ordinal))
            return;

        renderedText = text;
        renderedMarksKey = marksKey;
        painted.Clear();
        Document.Blocks.Clear();
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        var marks = Marks?.Where(m => m.To.Length > 0).OrderByDescending(m => m.To.Length).ToList();
        if (marks is not { Count: > 0 })
        {
            paragraph.Inlines.Add(new Run(text));
            Document.Blocks.Add(paragraph);
        }
        else
        {
            var i = 0;
            var plain = new StringBuilder();
            while (i < text.Length)
            {
                var hit = marks.FirstOrDefault(m => string.CompareOrdinal(text, i, m.To, 0, m.To.Length) == 0);
                if (hit == null) { plain.Append(text[i++]); continue; }
                if (plain.Length > 0) { paragraph.Inlines.Add(new Run(plain.ToString())); plain.Clear(); }
                var froms = marks.Where(m => m.To == hit.To).Select(m => m.From).Distinct();
                paragraph.Inlines.Add(new Run(hit.To)
                {
                    TextDecorations = Dashed,
                    ToolTip = Flora.Localization.L.F("识别为「{0}」，已按词库改成「{1}」", string.Join("、", froms), hit.To),
                });
                i += hit.To.Length;
            }
            if (plain.Length > 0) paragraph.Inlines.Add(new Run(plain.ToString()));
            Document.Blocks.Add(paragraph);
        }

        // Clear any stale selection when a recycled virtualizing container switches to a new line.
        Selection.Select(Document.ContentStart, Document.ContentStart);
        if (reapplyHighlight && activeHighlight.Length > 0) ApplyHighlight(activeHighlight);
    }

    public SelectableText()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        IsDocumentEnabled = true;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Background = Brushes.Transparent;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Document.PagePadding = new Thickness(0);
        Document.Blocks.Clear();
        MinHeight = 0;
        IsUndoEnabled = false;
        DataContextChanged += (_, _) =>
        {
            if (!Selection.IsEmpty) Selection.Select(Document.ContentStart, Document.ContentStart);
        };
        Loaded += (_, _) =>
        {
            if (autoSizeSingleLine) UpdateSingleLineWidth(CurrentPixelsPerDip());
        };
    }

    public static UIElement MakeSelectable(UIElement element)
    {
        // Never turn button chrome into RichTextBox controls.
        if (element is System.Windows.Controls.Primitives.ButtonBase) return element;
        if (element is Panel panel)
        {
            for (var i = 0; i < panel.Children.Count; i++)
            {
                var child = panel.Children[i];
                var replacement = MakeSelectable(child);
                if (ReferenceEquals(child, replacement)) continue;
                panel.Children.RemoveAt(i);
                panel.Children.Insert(i, replacement);
            }
        }
        else if (element is Border border && border.Child is { } child)
        {
            border.Child = null;
            border.Child = MakeSelectable(child);
        }
        if (element is not TextBlock text) return element;
        // Skip tiny single-line chrome labels (section headings, counts, pills, timestamps) and empty blocks
        // to avoid creating hundreds of heavyweight RichTextBox/FlowDocument instances per note view.
        if (text.TextWrapping == TextWrapping.NoWrap) return element;
        if (text.Inlines.Count == 0 && string.IsNullOrEmpty(text.Text)) return element;
        var box = new SelectableText
        {
            FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight,
            Foreground = text.Foreground, Margin = text.Margin, MaxWidth = text.MaxWidth,
            HorizontalAlignment = text.HorizontalAlignment, VerticalAlignment = text.VerticalAlignment,
            ToolTip = text.ToolTip,
        };
        // Horizontal stacks and auto-sized grid columns measure with infinite width.
        // RichTextBox otherwise asks for the whole row and squeezes adjacent text.
        if (text.TextWrapping == TextWrapping.NoWrap)
        {
            var pixelsPerDip = ResolvePixelsPerDip(VisualTreeHelper.GetDpi(text).PixelsPerDip);
            box.autoSizeSingleLine = true;
            box.singleLineText = text.Text;
            box.FlowDirection = text.FlowDirection;
            box.FontStyle = text.FontStyle;
            box.FontStretch = text.FontStretch;
            box.UpdateSingleLineWidth(pixelsPerDip);
            box.HorizontalAlignment = HorizontalAlignment.Left;
        }
        Grid.SetColumn(box, Grid.GetColumn(text));
        Grid.SetRow(box, Grid.GetRow(text));
        var paragraph = new Paragraph { Margin = new Thickness(0), TextAlignment = text.TextAlignment };
        if (!double.IsNaN(text.LineHeight)) paragraph.LineHeight = text.LineHeight;
        paragraph.LineStackingStrategy = text.LineStackingStrategy;
        var inlines = text.Inlines.ToArray();
        text.Inlines.Clear();
        foreach (var container in inlines.OfType<InlineUIContainer>())
        {
            var child = container.Child;
            container.Child = null;
            container.Child = MakeSelectable(child);
        }
        paragraph.Inlines.AddRange(inlines);
        box.Document.Blocks.Add(paragraph);
        return box;
    }

    public static IEnumerable<SelectableText> Descendants(DependencyObject root)
    {
        if (root is SelectableText text)
        {
            yield return text;
            foreach (var container in text.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineUIContainer>())
                foreach (var found in Descendants(container.Child)) yield return found;
            yield break;
        }
        if (root is ItemsControl && root is Visual)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                    foreach (var found in VisualDescendants(VisualTreeHelper.GetChild(root, i)))
                        yield return found;
                yield break;
            }
        }
        var children = LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().ToList();
        if (children.Count == 0 && root is Visual)
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) children.Add(VisualTreeHelper.GetChild(root, i));
        foreach (var child in children)
            foreach (var found in Descendants(child)) yield return found;
    }

    private static IEnumerable<SelectableText> VisualDescendants(DependencyObject root)
    {
        if (root is SelectableText text)
        {
            yield return text;
            foreach (var container in text.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineUIContainer>())
                foreach (var found in Descendants(container.Child)) yield return found;
            yield break;
        }
        if (root is Visual)
        {
            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
                foreach (var found in VisualDescendants(VisualTreeHelper.GetChild(root, i)))
                    yield return found;
        }
    }

    /// Keep text offsets independent of runs, which WPF splits when applying highlights.
    public List<TextRange> Highlight(string query)
    {
        activeHighlight = query ?? "";
        if (renderPending) Render(reapplyHighlight: false);
        return ApplyHighlight(activeHighlight);
    }

    private List<TextRange> ApplyHighlight(string query)
    {
        var matches = new List<TextRange>();
        // WPF rejects UnsetValue as a brush. Restore only the portions we painted so
        // inline colours in notes survive a new query or clearing the search.
        foreach (var (range, ink, back) in painted)
        {
            range.ApplyPropertyValue(TextElement.BackgroundProperty, back);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, ink);
        }
        painted.Clear();
        if (query.Length == 0) return matches;
        var content = new System.Text.StringBuilder();
        var segments = new List<(int Offset, TextPointer Start, int Length)>();
        var pointer = Document.ContentStart;
        while (pointer != null && pointer.CompareTo(Document.ContentEnd) < 0)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var text = pointer.GetTextInRun(LogicalDirection.Forward);
                segments.Add((content.Length, pointer, text.Length));
                content.Append(text);
                pointer = pointer.GetPositionAtOffset(text.Length)!;
            }
            else
            {
                if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.EmbeddedElement)
                    content.Append('\uFFFC');
                pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
            }
        }
        var value = content.ToString();
        var offset = 0;
        while ((offset = value.IndexOf(query, offset, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = offset + query.Length;
            TextPointer? first = null, last = null;
            foreach (var segment in segments)
            {
                if (segment.Offset >= end) break;
                if (segment.Offset + segment.Length <= offset) continue;
                var a = segment.Start.GetPositionAtOffset(Math.Max(0, offset - segment.Offset))!;
                var b = segment.Start.GetPositionAtOffset(Math.Min(segment.Length, end - segment.Offset))!;
                var part = new TextRange(a, b);
                painted.Add((part, part.GetPropertyValue(TextElement.ForegroundProperty) as Brush ?? Foreground,
                    part.GetPropertyValue(TextElement.BackgroundProperty) as Brush ?? Brushes.Transparent));
                first ??= a;
                last = b;
            }
            if (first != null) matches.Add(new TextRange(first, last!));
            offset = end;
        }
        // Capture all pointers before formatting can split a Run.
        foreach (var (range, _, _) in painted)
        {
            range.ApplyPropertyValue(TextElement.BackgroundProperty, Theme.SearchHighlight);
            range.ApplyPropertyValue(TextElement.ForegroundProperty, Theme.SearchHighlightText);
        }
        return matches;
    }
}
