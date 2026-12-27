using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Flora.Mac;

/// The live panel and the floating subtitles: borderless, over every app and Space, never taking
/// focus from the meeting app (an AppKit non-activating panel, see MacWindows.MakePanel), and kept
/// out of screen sharing unless the user lets them show.
public abstract class FloatingWindow : Window
{
    private static readonly List<FloatingWindow> OpenPanels = [];
    protected readonly MacAppModel Model;
    private bool made;

    public static void RefreshAllCapturable()
    {
        foreach (var panel in OpenPanels.ToArray())
            panel.ApplyCapturable();
    }

    protected FloatingWindow(MacAppModel model)
    {
        Model = model;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = null;
        Icon = Icons.Window();
        Opened += (_, _) =>
        {
            if (!OpenPanels.Contains(this)) OpenPanels.Add(this);
            MakePanel();
        };
        Closed += (_, _) => OpenPanels.Remove(this);
    }

    /// The NSWindow behind this window (off a real desktop, e.g. snapshots: none).
    protected IntPtr NativeHandle => TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" } h ? h.Handle : IntPtr.Zero;

    private void MakePanel()
    {
        if (made || NativeHandle == IntPtr.Zero) return;
        made = true;
        if (!MacWindows.MakePanel(NativeHandle)) Log.Debug($"{GetType().Name}: not a panel, floats as a window");
        ApplyCapturable();
    }

    /// Closing (the user, or a quit closing every window): the NSWindow gets its own class back first,
    /// or AppKit crashes releasing it.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !made) return;
        made = false;
        MacWindows.UnmakePanel(NativeHandle);
    }

    /// Shows (or keeps showing) the window without taking focus.
    public void ShowNoFocusWindow()
    {
        if (!IsVisible) Show();
        MakePanel();
        MacWindows.ShowInactive(NativeHandle);
    }

    /// Kept out of captures unless 共享中可见 is chosen in settings.
    public virtual void ApplyCapturable() => MacWindows.SetCapturable(NativeHandle, !(Model?.Settings.HideFromCaptures ?? true));

    public void ApplyOpacity() => Opacity = AppSettings.ClampOpacity(Model.Settings.OverlayOpacity);

    /// Lets the window take the keyboard while a text box in it is used.
    protected void AllowKey(bool on) => MacWindows.AllowKey(NativeHandle, on);

    /// Drag the window by `handle` (its header).
    protected void DragBy(Control handle) => handle.PointerPressed += (_, e) =>
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button) BeginMoveDrag(e);
    };

    /// Drag the window from any blank spot in `root`: everything but the controls (buttons, switches,
    /// text boxes, sliders) and the scrolling content, where a press selects, clicks or scrolls.
    protected void DragByBlank(Control root) => root.PointerPressed += (_, e) =>
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && !InsideInteractive(e.Source as Visual)) BeginMoveDrag(e);
    };

    /// Resize by dragging the bottom-right corner of `root`. Done here, following the pointer: AppKit
    /// doesn't resize a borderless panel through BeginResizeDrag. The top-left stays where it is.
    protected void ResizeFromCorner(Control root, double zone = 18)
    {
        Point? start = null;
        Size from = default;
        root.AddHandler(PointerPressedEvent, (_, e) =>
        {
            var p = e.GetPosition(this);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || p.X < Bounds.Width - zone || p.Y < Bounds.Height - zone) return;
            start = p;
            from = Bounds.Size;
            e.Pointer.Capture(root);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        root.PointerMoved += (_, e) =>
        {
            if (start is not { } s) return;
            var d = e.GetPosition(this) - s;
            Width = Math.Max(MinWidth, from.Width + d.X);
            Height = Math.Max(MinHeight, from.Height + d.Y);
        };
        root.PointerReleased += (_, e) =>
        {
            if (start == null) return;
            start = null;
            e.Pointer.Capture(null);
        };
        root.PointerCaptureLost += (_, _) => start = null;
    }

    private static bool InsideInteractive(Visual? v)
    {
        for (; v != null; v = v.GetVisualParent())
            if (v is Button or ToggleButton or TextBox or Slider or ScrollBar or ScrollViewer or ComboBox or SelectableTextBlock) return true;
        return false;
    }

    /// The work area of the screen the window is on (else the main one).
    protected PixelRect WorkArea => (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.WorkingArea ?? new PixelRect(0, 0, 1440, 900);

    protected double Scale => (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Scaling ?? 1;
}
