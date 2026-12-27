using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Flora.Localization;

namespace Flora.App.UI;

/// Shared Android design-token styling helpers for speaker badges, transcript line chrome, and primary CTAs.
internal static class AndroidTokenHelpers
{
    private static readonly int[] SpeakerColorIds =
    [
        Resource.Color.flora_speaker_1,
        Resource.Color.flora_speaker_2,
        Resource.Color.flora_speaker_3,
        Resource.Color.flora_speaker_4,
        Resource.Color.flora_speaker_5,
        Resource.Color.flora_speaker_6,
    ];

    public static int SpeakerColor(Context ctx, int number) =>
        AndroidTheme.ColorOf(ctx, SpeakerColorIds[Math.Max(0, number - 1) % SpeakerColorIds.Length]);

    public static string SpeakerBadgeLabel(bool isMe, int? number, int? voice)
    {
        if (isMe) return L.T("我")[..1];
        if (number is { } n) return n.ToString();
        if (voice is >= 0 and < int.MaxValue)
        {
            var v = voice.Value;
            var code = "";
            do
            {
                code = (char)('A' + v % 26) + code;
                v = v / 26 - 1;
            } while (v >= 0);
            return code;
        }
        return "?";
    }

    public static (GradientDrawable AccentBarBg, GradientDrawable SpeakerPillBg, GradientDrawable SpeakerBadgeBg) InitSpeakerChrome(
        View accentBar,
        LinearLayout speakerPill,
        TextView speakerBadge,
        float dp)
    {
        var accentBarBg = LiveNotesViewBuilder.MakeRounded(0, 999 * dp);
        accentBar.Background = accentBarBg;
        var speakerPillBg = LiveNotesViewBuilder.MakeRounded(0, 999 * dp);
        speakerPill.Background = speakerPillBg;
        var speakerBadgeBg = LiveNotesViewBuilder.MakeCircle(0);
        speakerBadge.Background = speakerBadgeBg;
        return (accentBarBg, speakerPillBg, speakerBadgeBg);
    }

    public static void BindSpeakerChrome(
        Context ctx,
        GradientDrawable accentBarBg,
        GradientDrawable speakerPillBg,
        GradientDrawable speakerBadgeBg,
        TextView speakerBadge,
        TextView speakerText,
        TextView speakerEditMark,
        int speakerColor,
        byte pillAlpha,
        bool isMe,
        int? speakerNumber,
        int? voice,
        string who)
    {
        var fg = new Color(speakerColor);
        accentBarBg.SetColor(speakerColor);
        speakerPillBg.SetColor(AndroidTheme.WithAlpha(speakerColor, pillAlpha));
        speakerBadgeBg.SetColor(speakerColor);
        speakerBadge.Text = SpeakerBadgeLabel(isMe, speakerNumber, voice);
        speakerBadge.SetTextColor(AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_speaker_badge_fg));
        speakerText.Text = who;
        speakerText.SetTextColor(fg);
        speakerEditMark.SetTextColor(fg);
    }

    public static void StylePrimaryCta(Context ctx, TextView button, float radiusPx, bool enabled = true)
    {
        button.Enabled = enabled;
        button.Background = LiveNotesViewBuilder.MakeRounded(
            AndroidTheme.ColorOf(ctx, enabled ? Resource.Color.flora_primary_btn_bg : Resource.Color.flora_switch_track_disabled_on),
            radiusPx);
        button.SetTextColor(AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_on_primary));
    }
}
