using Android.Views;
using AndroidX.Core.View;

namespace Flora.App.Platform;

/// Unified Edge-to-Edge window inset helper that applies SystemBars, DisplayCutout,
/// and optional IME bottom insets using each view's recorded base padding without accumulation.
public static class EdgeToEdgeHelper
{
    public static void Apply(
        View root,
        View? topBar,
        View? scrollOrContent,
        View? bottomBar = null,
        bool handleIme = true)
    {
        ArgumentNullException.ThrowIfNull(root);
        ViewCompat.SetOnApplyWindowInsetsListener(
            root,
            new UnifiedInsetsListener(root, topBar, scrollOrContent, bottomBar, handleIme));
        ViewCompat.RequestApplyInsets(root);
    }

    private sealed class UnifiedInsetsListener(
        View root,
        View? topBar,
        View? scrollOrContent,
        View? bottomBar,
        bool handleIme)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly int rootPadLeft = root.PaddingLeft;
        private readonly int rootPadTop = root.PaddingTop;
        private readonly int rootPadRight = root.PaddingRight;
        private readonly int rootPadBottom = root.PaddingBottom;

        private readonly int topPadLeft = topBar?.PaddingLeft ?? 0;
        private readonly int topPadTop = topBar?.PaddingTop ?? 0;
        private readonly int topPadRight = topBar?.PaddingRight ?? 0;
        private readonly int topPadBottom = topBar?.PaddingBottom ?? 0;

        private readonly int contentPadLeft = scrollOrContent?.PaddingLeft ?? 0;
        private readonly int contentPadTop = scrollOrContent?.PaddingTop ?? 0;
        private readonly int contentPadRight = scrollOrContent?.PaddingRight ?? 0;
        private readonly int contentPadBottom = scrollOrContent?.PaddingBottom ?? 0;

        private readonly int bottomPadLeft = bottomBar?.PaddingLeft ?? 0;
        private readonly int bottomPadTop = bottomBar?.PaddingTop ?? 0;
        private readonly int bottomPadRight = bottomBar?.PaddingRight ?? 0;
        private readonly int bottomPadBottom = bottomBar?.PaddingBottom ?? 0;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets == null) return insets;

            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());
            if (bars == null) return insets;

            var imeBottom = handleIme
                ? (insets.GetInsets(WindowInsetsCompat.Type.Ime())?.Bottom ?? 0)
                : 0;
            var bottomInset = Math.Max(bars.Bottom, imeBottom);

            if (topBar == null && scrollOrContent == null && bottomBar == null)
            {
                root.SetPadding(
                    rootPadLeft + bars.Left,
                    rootPadTop + bars.Top,
                    rootPadRight + bars.Right,
                    rootPadBottom + bottomInset);
                return insets;
            }

            topBar?.SetPadding(
                topPadLeft + bars.Left,
                topPadTop + bars.Top,
                topPadRight + bars.Right,
                topPadBottom);

            var bottomBarActive = bottomBar != null && bottomBar.Visibility != ViewStates.Gone;
            var contentTopInset = topBar == null ? bars.Top : 0;
            var contentBottomInset = bottomBarActive ? 0 : bottomInset;

            scrollOrContent?.SetPadding(
                contentPadLeft + bars.Left,
                contentPadTop + contentTopInset,
                contentPadRight + bars.Right,
                contentPadBottom + contentBottomInset);

            bottomBar?.SetPadding(
                bottomPadLeft + bars.Left,
                bottomPadTop,
                bottomPadRight + bars.Right,
                bottomPadBottom + bottomInset);

            if (scrollOrContent == null)
            {
                root.SetPadding(
                    rootPadLeft,
                    rootPadTop,
                    rootPadRight,
                    bottomBarActive ? rootPadBottom : rootPadBottom + bottomInset);
            }

            return insets;
        }
    }
}
