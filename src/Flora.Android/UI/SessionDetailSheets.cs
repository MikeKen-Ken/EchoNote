using System.Globalization;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Text;
using Android.Views;
using Android.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;
using Orientation = Android.Widget.Orientation;

namespace Flora.App.UI;

internal static class SessionDetailSheets
{
    public static (BottomSheetDialog Sheet, LinearLayout Root, LinearLayout Body) CreateSheet(
        Context ctx,
        string? title,
        bool scrollable = true)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);

        var sheet = new BottomSheetDialog(ctx);
        var root = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        var bg = new GradientDrawable();
        bg.SetColor(AndroidTheme.ColorOf(ctx, Resource.Color.flora_surface));
        var r = 12f * dp;
        bg.SetCornerRadii([r, r, r, r, 0f, 0f, 0f, 0f]);
        root.Background = bg;
        root.SetPadding(0, Dp(10), 0, Dp(18));

        var handle = new View(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(36), Dp(4))
            {
                Gravity = GravityFlags.CenterHorizontal,
                BottomMargin = Dp(12),
            },
            Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_line), Dp(999)),
        };
        root.AddView(handle);

        if (!string.IsNullOrWhiteSpace(title))
        {
            var titleTv = new TextView(ctx)
            {
                Text = title,
                TextSize = 16.5f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(8),
                },
            };
            titleTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            titleTv.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink)));
            titleTv.SetPadding(Dp(20), Dp(2), Dp(20), Dp(4));
            root.AddView(titleTv);
        }

        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(18), Dp(4), Dp(18), Dp(4));

        if (scrollable)
        {
            var scroll = new ScrollView(ctx)
            {
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            };
            scroll.AddView(body);
            root.AddView(scroll);
        }
        else
        {
            root.AddView(body);
        }

        sheet.SetContentView(root);
        sheet.Show();
        (root.Parent as View)?.SetBackgroundColor(Color.Transparent);
        return (sheet, root, body);
    }

    public static LinearLayout BuildFooterButtons(
        Context ctx,
        string primaryText,
        Action onPrimary,
        Action onCancel,
        string? neutralText = null,
        Action? onNeutral = null,
        bool neutralDanger = false)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);

        var row = new LinearLayout(ctx)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(14),
            },
        };
        row.SetGravity(GravityFlags.CenterVertical);

        if (!string.IsNullOrEmpty(neutralText) && onNeutral != null)
        {
            var neutralBtn = new MaterialButton(ctx, null, Android.Resource.Attribute.BorderlessButtonStyle)
            {
                Text = neutralText,
                TextSize = 13f,
                InsetTop = 0,
                InsetBottom = 0,
            };
            neutralBtn.SetTextColor(new Color(AndroidTheme.ColorOf(ctx,
                neutralDanger ? Resource.Color.flora_danger : Resource.Color.flora_primary)));
            neutralBtn.Click += (_, _) => onNeutral();
            row.AddView(neutralBtn);
        }

        var spacer = new View(ctx) { LayoutParameters = new LinearLayout.LayoutParams(0, 1, 1f) };
        row.AddView(spacer);

        var cancelBtn = new MaterialButton(ctx, null, Android.Resource.Attribute.BorderlessButtonStyle)
        {
            Text = L.T("取消"),
            TextSize = 13.5f,
            InsetTop = 0,
            InsetBottom = 0,
        };
        cancelBtn.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted)));
        cancelBtn.Click += (_, _) => onCancel();
        row.AddView(cancelBtn);

        var primaryBtn = new MaterialButton(ctx)
        {
            Text = primaryText,
            TextSize = 13.5f,
            CornerRadius = Dp(8),
            InsetTop = 0,
            InsetBottom = 0,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = Dp(8),
            },
        };
        primaryBtn.BackgroundTintList = ColorStateList.ValueOf(AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_primary_btn_bg));
        primaryBtn.SetTextColor(AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_on_primary));
        primaryBtn.Click += (_, _) => onPrimary();
        row.AddView(primaryBtn);

        return row;
    }

    public static BottomSheetDialog ShowSingleChoiceSheet(
        Context ctx,
        string title,
        IReadOnlyList<string> labels,
        int checkedIndex,
        Action<int> onPicked,
        string? neutralLabel = null,
        Action? onNeutral = null)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = CreateSheet(ctx, title);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);
        var primary = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary);
        var primarySoft = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft);
        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var line = AndroidTheme.ColorOf(ctx, Resource.Color.flora_line);

        for (var i = 0; i < labels.Count; i++)
        {
            var idx = i;
            var selected = i == checkedIndex;
            var row = new LinearLayout(ctx)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(6),
                },
            };
            row.SetGravity(GravityFlags.CenterVertical);
            var bg = LiveNotesViewBuilder.MakeRounded(selected ? primarySoft : ground, Dp(8));
            bg.SetStroke(Math.Max(1, Dp(1)), new Color(selected ? primary : line));
            row.Background = bg;
            row.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));

            var labelTv = new TextView(ctx)
            {
                Text = labels[i],
                TextSize = 14f,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };
            labelTv.SetTextColor(new Color(selected ? primary : ink));
            if (selected) labelTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            row.AddView(labelTv);

            if (selected)
            {
                var check = new TextView(ctx) { Gravity = GravityFlags.Center };
                AndroidIcons.SetIcon(check, Resource.Drawable.ic_records_check, 18, primary);
                row.AddView(check);
            }

            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                onPicked(idx);
            };
            body.AddView(row);
        }

        if (!string.IsNullOrEmpty(neutralLabel) && onNeutral != null)
        {
            var neutralBtn = new MaterialButton(ctx, null, Android.Resource.Attribute.BorderlessButtonStyle)
            {
                Text = neutralLabel,
                TextSize = 13.5f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = Dp(4),
                },
            };
            neutralBtn.SetTextColor(new Color(primary));
            neutralBtn.Click += (_, _) =>
            {
                sheet.Dismiss();
                onNeutral();
            };
            body.AddView(neutralBtn);
        }

        return sheet;
    }

    public static BottomSheetDialog ShowActionListSheet(
        Context ctx,
        string? title,
        IReadOnlyList<(string Label, bool Danger, Action Run)> actions)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = CreateSheet(ctx, title);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);
        var danger = AndroidTheme.ColorOf(ctx, Resource.Color.flora_danger);
        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var dangerBg = AndroidTheme.ColorOf(ctx, Resource.Color.flora_danger_bg);

        foreach (var (label, isDanger, run) in actions)
        {
            var row = new TextView(ctx)
            {
                Text = label,
                TextSize = 14.5f,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(6),
                },
            };
            row.SetTextColor(new Color(isDanger ? danger : ink));
            if (isDanger) row.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            row.Background = LiveNotesViewBuilder.MakeRounded(isDanger ? dangerBg : ground, Dp(8));
            row.SetPadding(Dp(16), Dp(13), Dp(16), Dp(13));
            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                run();
            };
            body.AddView(row);
        }

        return sheet;
    }

    public static BottomSheetDialog ShowSpeakersManagerSheet(
        Context ctx,
        AndroidAppModel model,
        Session session,
        Action<int, int> onRenameSpeaker)
    {
        var voices = SpeakerLabels.VoiceNumbers(session);
        var ordered = voices.OrderBy(kv => kv.Value).ToList();
        var names = SpeakerLabels.Names(session);
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var lineCounts = session.Lines
            .Where(l => l.Voice != null && l.Speaker != "me")
            .GroupBy(l => l.Voice!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        var (sheet, _, body) = CreateSheet(ctx, L.F("发言人 · {0} 人", ordered.Count));
        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var lineColor = AndroidTheme.ColorOf(ctx, Resource.Color.flora_line);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);
        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);
        var primary = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary);
        var onAir = AndroidTheme.ColorOf(ctx, Resource.Color.flora_on_air);

        foreach (var (voice, number) in ordered)
        {
            var capturedVoice = voice;
            var capturedNumber = number;
            var fgInt = AndroidTokenHelpers.SpeakerColor(ctx, number);
            var customName = names.TryGetValue(number, out var nm) ? nm : null;
            var hasCustom = !string.IsNullOrWhiteSpace(customName);
            var isEnrolled = hasCustom && model.Voices.HasName(customName!);
            var count = lineCounts.GetValueOrDefault(voice, 0);

            var row = new LinearLayout(ctx)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(8),
                },
            };
            row.SetGravity(GravityFlags.CenterVertical);
            var rowBg = LiveNotesViewBuilder.MakeRounded(ground, Dp(12));
            rowBg.SetStroke(Math.Max(1, Dp(1)), new Color(lineColor));
            row.Background = rowBg;
            row.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));

            var badge = new TextView(ctx)
            {
                Text = number.ToString(CultureInfo.InvariantCulture),
                TextSize = 12f,
                Gravity = GravityFlags.Center,
                Background = LiveNotesViewBuilder.MakeCircle(fgInt),
                LayoutParameters = new LinearLayout.LayoutParams(Dp(28), Dp(28))
                {
                    RightMargin = Dp(10),
                },
            };
            badge.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            badge.SetTextColor(AndroidTheme.ArgbColorOf(ctx, Resource.Color.flora_speaker_badge_fg));
            row.AddView(badge);

            var textCol = new LinearLayout(ctx)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                {
                    RightMargin = Dp(8),
                },
            };
            var nameTv = new TextView(ctx)
            {
                Text = hasCustom ? customName! : L.F("发言人 {0}", number),
                TextSize = 14f,
                Ellipsize = TextUtils.TruncateAt.End,
            };
            nameTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            nameTv.SetTextColor(new Color(ink));
            nameTv.SetSingleLine(true);
            textCol.AddView(nameTv);

            var metaTv = new TextView(ctx)
            {
                Text = (hasCustom ? $"{L.F("发言人 {0}", number)} · {L.F("{0} 句", count)}" : L.F("{0} 句", count))
                    + (isEnrolled ? $" · {L.T("✓ 已记声纹")}" : ""),
                TextSize = 11.5f,
            };
            metaTv.SetTextColor(new Color(isEnrolled ? onAir : muted));
            textCol.AddView(metaTv);
            row.AddView(textCol);

            var editIcon = new TextView(ctx) { Gravity = GravityFlags.Center };
            AndroidIcons.SetIcon(editIcon, Resource.Drawable.ic_edit, 16, primary);
            row.AddView(editIcon);

            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                onRenameSpeaker(capturedVoice, capturedNumber);
            };
            body.AddView(row);
        }

        return sheet;
    }

    public static BottomSheetDialog ShowVideoSheet(Context ctx, PocketMedia video, Action<double> onLocate)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = CreateSheet(ctx, video.Time, scrollable: false);

        var player = new VideoView(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(240)),
        };
        player.SetVideoPath(video.Path);
        player.SetMediaController(new MediaController(ctx));
        body.AddView(player);

        body.AddView(BuildFooterButtons(
            ctx,
            L.T("定位逐字稿并回听"),
            () =>
            {
                sheet.Dismiss();
                onLocate(video.Second);
            },
            () => sheet.Dismiss()));

        sheet.DismissEvent += (_, _) => player.StopPlayback();
        player.Start();
        return sheet;
    }

    public static BottomSheetDialog ShowSnapshotPreviewSheet(
        Context ctx,
        AndroidAppModel model,
        Session session,
        MeetingSnapshot snap,
        Action<ImageView, string, int> loadBitmap,
        Action<double> onLocate,
        Action<string> onSaveCaption,
        Action onDeleteSnapshot,
        Action<string> onToast,
        Func<bool> isAlive)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var filePath = System.IO.Path.Combine(model.Store.SessionFolder(session.Id), "snapshots", snap.FileName);
        var (sheet, _, body) = CreateSheet(ctx, L.T("会议截图"));

        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var primary = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary);
        var primarySoft = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);

        var img = new ImageView(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(210)),
        };
        img.SetScaleType(ImageView.ScaleType.FitCenter);
        img.Background = LiveNotesViewBuilder.MakeRounded(ground, Dp(12));
        loadBitmap(img, filePath, Dp(720));
        body.AddView(img);

        var toolsRow = new LinearLayout(ctx)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(8),
            },
        };
        toolsRow.SetGravity(GravityFlags.CenterVertical);

        var timeLabel = new TextView(ctx)
        {
            Text = $"{TranscriptExport.Clock(snap.T)} · {L.T("定位逐字稿并回听")}",
            TextSize = 12f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        timeLabel.SetTextColor(new Color(primary));
        timeLabel.SetMinHeight(Dp(44));
        timeLabel.Gravity = GravityFlags.CenterVertical;
        timeLabel.Click += (_, _) =>
        {
            sheet.Dismiss();
            onLocate(snap.T);
        };
        toolsRow.AddView(timeLabel);

        var captionInput = new EditText(ctx)
        {
            Text = snap.Caption ?? "",
            Hint = L.T("截取会议画面（PPT / 流程图），可选 AI 识图融合进纪要"),
            TextSize = 13.5f,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(6),
            },
        };
        captionInput.SetMinLines(3);
        captionInput.SetMaxLines(6);
        captionInput.SetTextColor(new Color(ink));
        captionInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        captionInput.Background = LiveNotesViewBuilder.MakeRounded(ground, Dp(8));

        if (model.Ai.HasKey)
        {
            var aiBtn = new MaterialButton(ctx)
            {
                Text = L.T("AI 识图"),
                TextSize = 12f,
                CornerRadius = Dp(8),
                InsetTop = 0,
                InsetBottom = 0,
            };
            aiBtn.SetMinHeight(Dp(32));
            aiBtn.SetMinimumHeight(Dp(32));
            aiBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(primarySoft));
            aiBtn.SetTextColor(new Color(primary));
            aiBtn.Click += (_, _) => _ = RunVisionAsync();
            async Task RunVisionAsync()
            {
                aiBtn.Enabled = false;
                aiBtn.Text = L.T("识图中…");
                var ok = await model.DescribeSnapshotAsync(session.Id, snap.Id);
                if (!isAlive()) return;
                aiBtn.Enabled = true;
                aiBtn.Text = L.T("AI 识图");
                if (ok)
                {
                    var fresh = model.Store.Snapshot(session.Id)?.Snapshots?.FirstOrDefault(x => x.Id == snap.Id);
                    if (fresh?.Caption != null) captionInput.Text = fresh.Caption;
                }
                else
                {
                    onToast(L.T("当前模型暂不支持识图，请换用支持视觉的模型"));
                }
            }
            toolsRow.AddView(aiBtn);
        }

        body.AddView(toolsRow);
        body.AddView(captionInput);
        body.AddView(BuildFooterButtons(
            ctx,
            L.T("保存"),
            () =>
            {
                sheet.Dismiss();
                onSaveCaption(captionInput.Text?.Trim() ?? "");
            },
            () => sheet.Dismiss(),
            neutralText: L.T("删除截图"),
            onNeutral: () =>
            {
                sheet.Dismiss();
                onDeleteSnapshot();
            },
            neutralDanger: true));

        sheet.DismissEvent += (_, _) => img.Tag = null;
        return sheet;
    }
}
