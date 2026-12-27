using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Text.Style;
using Android.Widget;
using AndroidX.AppCompat.Content.Res;
using AndroidX.Core.Graphics.Drawable;

namespace Flora.App.UI;

/// Helper to render unified 1.5dp rounded-cap vector drawables inside Android TextViews/MaterialButtons
/// without falling back to raw Emoji or Unicode pictographs.
internal static class AndroidIcons
{
    public static void SetIcon(TextView tv, int drawableRes, int sizeDp, int tintColor)
    {
        var ctx = tv.Context;
        if (ctx == null) return;
        var d = LoadTinted(ctx, drawableRes, sizeDp, tintColor);
        if (d == null) return;
        var s = new SpannableString(" ");
        s.SetSpan(new CenteredImageSpan(d), 0, 1, SpanTypes.ExclusiveExclusive);
        tv.TextFormatted = s;
    }

    public static void SetIconText(TextView tv, int drawableRes, int sizeDp, int tintColor, string text)
    {
        var ctx = tv.Context;
        if (ctx == null) { tv.Text = text; return; }
        var d = LoadTinted(ctx, drawableRes, sizeDp, tintColor);
        if (d == null) { tv.Text = text; return; }
        var s = new SpannableString("  " + text);
        s.SetSpan(new CenteredImageSpan(d), 0, 1, SpanTypes.ExclusiveExclusive);
        tv.TextFormatted = s;
    }

    private static Drawable? LoadTinted(Android.Content.Context ctx, int drawableRes, int sizeDp, int tintColor)
    {
        var raw = AppCompatResources.GetDrawable(ctx, drawableRes);
        if (raw == null) return null;
        var d = DrawableCompat.Wrap(raw.Mutate());
        if (d == null) return null;
        DrawableCompat.SetTint(d, tintColor);
        var px = Math.Max(1, (int)Math.Round(sizeDp * (ctx.Resources?.DisplayMetrics?.Density ?? 1f)));
        d.SetBounds(0, 0, px, px);
        return d;
    }

    private sealed class CenteredImageSpan(Drawable drawable) : ImageSpan(drawable)
    {
        public override void Draw(Canvas canvas, Java.Lang.ICharSequence? text, int start, int end,
            float x, int top, int y, int bottom, Paint paint)
        {
            var d = Drawable;
            if (d == null) return;
            canvas.Save();
            var fm = paint.GetFontMetricsInt();
            if (fm == null) return;
            var lineCenter = y + (fm.Ascent + fm.Descent) / 2f;
            var transY = lineCenter - d.Bounds.Height() / 2f;
            canvas.Translate(x, transY);
            d.Draw(canvas);
            canvas.Restore();
        }
    }
}
