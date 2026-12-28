using Android.Views;

namespace Flora.App.Platform;

public sealed partial class FloatingSubtitleOverlay
{
    private bool addedToWindow;
    private bool screenSecuritySubscribed;

    private WindowManagerFlags BuildWindowLayoutFlags()
    {
        var flags = WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen;
        if (PrivacyUxPolicies.ShouldSecureOverlay(model.BlockScreenCapture))
            flags |= WindowManagerFlags.Secure;
        return flags;
    }

    private void AttachScreenSecurity()
    {
        if (screenSecuritySubscribed)
            return;
        model.StateChanged += OnScreenSecurityStateChanged;
        screenSecuritySubscribed = true;
        UpdateScreenSecurity();
    }

    private void DetachScreenSecurity()
    {
        if (!screenSecuritySubscribed)
            return;
        model.StateChanged -= OnScreenSecurityStateChanged;
        screenSecuritySubscribed = false;
    }

    private void ResetScreenSecurity()
    {
        addedToWindow = false;
        DetachScreenSecurity();
    }

    private void OnScreenSecurityStateChanged() => model.Ui(UpdateScreenSecurity);

    private void UpdateScreenSecurity()
    {
        if (!addedToWindow || overlayView == null || layoutParams == null || windowManager == null)
            return;
        var nextFlags = BuildWindowLayoutFlags();
        if (layoutParams.Flags == nextFlags)
            return;
        layoutParams.Flags = nextFlags;
        try
        {
            windowManager.UpdateViewLayout(overlayView, layoutParams);
        }
        catch (Exception ex)
        {
            Log.Debug($"overlay: update screen security failed ({ex.GetType().Name})");
        }
    }
}
