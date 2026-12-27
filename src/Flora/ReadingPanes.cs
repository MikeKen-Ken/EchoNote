using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Flora.App;

/// The transcript and minutes keep their own scroll positions when the available space changes.
public sealed class ReadingPanes : Grid
{
    private const double SplitterWidth = 6;
    private const double MinSplitRatio = 0.22;
    private const double MaxSplitRatio = 0.78;

    private readonly GridSplitter splitter;
    private double splitRatio = 0.5;
    private bool isDragging;

    // History rows have a separate speaker column and editing controls.
    public bool HasLineTools { get; set; }

    internal double SplitRatio => splitRatio;
    public event Action<double>? SplitRatioChanged;

    public void SetSplitRatio(double ratio)
    {
        splitRatio = AppSettings.ClampSplitRatio(ratio);
        Reflow();
    }

    public ReadingPanes()
    {
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition());

        splitter = CreateSplitter();
        splitter.DragStarted += (_, _) => isDragging = true;
        splitter.DragCompleted += (_, _) =>
        {
            isDragging = false;
            CaptureSplitRatio();
            SplitRatioChanged?.Invoke(splitRatio);
        };
        splitter.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            splitRatio = 0.5;
            Reflow();
            SplitRatioChanged?.Invoke(splitRatio);
            e.Handled = true;
        };

        SizeChanged += (_, _) => Reflow();
        Loaded += (_, _) => Reflow();
    }

    private static GridSplitter CreateSplitter()
    {
        var template = new ControlTemplate(typeof(GridSplitter));
        var root = new FrameworkElementFactory(typeof(Border));
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var grip = new FrameworkElementFactory(typeof(Border));
        grip.Name = "grip";
        grip.SetValue(FrameworkElement.WidthProperty, 2.0);
        grip.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        grip.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 8, 0, 8));
        grip.SetValue(Border.CornerRadiusProperty, new CornerRadius(999));
        grip.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        root.AppendChild(grip);
        template.VisualTree = root;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("LineStrong"), "grip"));
        hover.Setters.Add(new Setter(FrameworkElement.WidthProperty, 3.0, "grip"));
        template.Triggers.Add(hover);

        var drag = new Trigger { Property = System.Windows.Controls.Primitives.Thumb.IsDraggingProperty, Value = true };
        drag.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("Primary"), "grip"));
        drag.Setters.Add(new Setter(FrameworkElement.WidthProperty, 3.0, "grip"));
        template.Triggers.Add(drag);

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ShowsPreview = false,
            Focusable = false,
            Cursor = Cursors.SizeWE,
            Background = Brushes.Transparent,
            Visibility = Visibility.Collapsed,
            Template = template,
        };
        UiText.Set(splitter, "ToolTip", () => Flora.Localization.L.T("拖动调整逐字稿与纪要宽度（双击恢复均分）"));
        return splitter;
    }

    internal static bool IsWideLayout(bool hasLineTools, double width, double height) =>
        hasLineTools ? width >= 760
            : width >= 565 || (height < 340 && width >= 390);

    internal static double ComputeSplitRatio(double leftWidth, double rightWidth, double fallback = 0.5)
    {
        if (!double.IsFinite(leftWidth) || !double.IsFinite(rightWidth)) return fallback;
        var total = leftWidth + rightWidth;
        if (total <= 1.0) return fallback;
        return Math.Clamp(leftWidth / total, MinSplitRatio, MaxSplitRatio);
    }

    private bool TryGetContentPanes(out FrameworkElement first, out FrameworkElement second)
    {
        first = null!;
        second = null!;
        FrameworkElement? a = null;
        FrameworkElement? b = null;
        foreach (UIElement child in Children)
        {
            if (ReferenceEquals(child, splitter)) continue;
            if (child is not FrameworkElement fe) continue;
            if (a == null) a = fe;
            else if (b == null) b = fe;
            else return false;
        }
        if (a == null || b == null) return false;
        first = a;
        second = b;
        return true;
    }

    private void EnsureSplitterAttached()
    {
        if (!Children.Contains(splitter))
            Children.Add(splitter);
    }

    private void CaptureSplitRatio()
    {
        if (ColumnDefinitions.Count < 3 || splitter.Visibility != Visibility.Visible) return;
        splitRatio = ComputeSplitRatio(ColumnDefinitions[0].ActualWidth, ColumnDefinitions[2].ActualWidth, splitRatio);
        ColumnDefinitions[0].Width = new GridLength(splitRatio, GridUnitType.Star);
        ColumnDefinitions[2].Width = new GridLength(1.0 - splitRatio, GridUnitType.Star);
    }

    private void Reflow()
    {
        if (isDragging) return;
        if (!TryGetContentPanes(out var first, out var second)) return;
        EnsureSplitterAttached();

        bool across = IsWideLayout(HasLineTools, ActualWidth, ActualHeight);
        var minPane = across && ActualWidth > 0 ? Math.Min(180, Math.Max(120, ActualWidth * 0.25)) : 0;

        ColumnDefinitions[0].MinWidth = minPane;
        ColumnDefinitions[0].Width = across
            ? new GridLength(splitRatio, GridUnitType.Star)
            : new GridLength(1, GridUnitType.Star);
        ColumnDefinitions[1].Width = across ? new GridLength(SplitterWidth) : new GridLength(0);
        ColumnDefinitions[2].MinWidth = minPane;
        ColumnDefinitions[2].Width = across
            ? new GridLength(1.0 - splitRatio, GridUnitType.Star)
            : new GridLength(0);

        // Reserve room for editing and at least one line of text above the notes on short windows.
        RowDefinitions[0].MinHeight = HasLineTools && !across ? Math.Min(110, ActualHeight * .54) : 0;
        RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        RowDefinitions[1].Height = across ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

        SetColumn(first, 0);
        SetRow(first, 0);
        first.Margin = across ? new Thickness(0, 0, 3, 0) : new Thickness(0);

        SetColumn(splitter, 1);
        SetRow(splitter, 0);
        splitter.Visibility = across ? Visibility.Visible : Visibility.Collapsed;

        SetColumn(second, across ? 2 : 0);
        SetRow(second, across ? 0 : 1);
        second.Margin = across ? new Thickness(3, 0, 0, 0) : new Thickness(0, 10, 0, 0);
    }
}
