using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.CheckBox;
using Google.Android.Material.TextField;
using Flora.App.Core;
using Flora.Localization;

namespace Flora.App.UI;

internal static class SessionDetailEditSheets
{
    public static BottomSheetDialog ShowUserNotesSheet(
        Context ctx,
        string? existing,
        Action<string?> onSave)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, L.T("我的笔记"));

        var hint = new TextView(ctx)
        {
            Text = L.T("记下你的重点或待确认问题，AI 整理纪要时会优先纳入。"),
            TextSize = 12.5f,
        };
        hint.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted)));
        body.AddView(hint);

        var input = new EditText(ctx)
        {
            Text = existing ?? "",
            Hint = L.T("输入随手记…"),
            TextSize = 14f,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(10),
            },
        };
        input.SetMinLines(4);
        input.SetMaxLines(8);
        input.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink)));
        input.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        input.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground), Dp(8));
        body.AddView(input);

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("保存"),
            () =>
            {
                sheet.Dismiss();
                onSave(input.Text);
            },
            () => sheet.Dismiss()));

        return sheet;
    }

    public static BottomSheetDialog ShowSingleLineInputSheet(
        Context ctx,
        string title,
        string hint,
        string initialText,
        string? helperText,
        bool personName,
        Action<string> onSave)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, title);

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = hint,
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(8 * dp, 8 * dp, 8 * dp, 8 * dp);

        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = initialText,
            InputType = personName ? (InputTypes.ClassText | InputTypes.TextVariationPersonName) : InputTypes.ClassText,
        };
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        if (!string.IsNullOrWhiteSpace(helperText))
        {
            var helper = new TextView(ctx)
            {
                Text = helperText,
                TextSize = 12f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = Dp(8),
                },
            };
            helper.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted)));
            body.AddView(helper);
        }

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("保存"),
            () =>
            {
                sheet.Dismiss();
                onSave(input.Text?.Trim() ?? "");
            },
            () => sheet.Dismiss()));

        return sheet;
    }

    public static BottomSheetDialog ShowRenameSpeakerSheet(
        Context ctx,
        AndroidAppModel model,
        Session session,
        int voice,
        int number,
        Action<string, bool> onCommit,
        Action onCancel)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var names = SpeakerLabels.Names(session);
        var currentName = names.GetValueOrDefault(number, "");
        var isAiGuess = session.VoiceNames?.ContainsKey(voice.ToString()) != true
            && session.VoiceGuesses?.TryGetValue(voice.ToString(), out var guess) == true
            ? guess
            : null;

        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, L.F("给「发言人 {0}」起个名字", number));
        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);
        var primary = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("例如：张三、Daniel"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(8 * dp, 8 * dp, 8 * dp, 8 * dp);
        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = currentName,
            InputType = InputTypes.ClassText | InputTypes.TextVariationPersonName,
        };
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        if (isAiGuess != null)
        {
            var guessNote = new TextView(ctx)
            {
                Text = L.F("AI 根据「{0}」猜的名字，可以改", isAiGuess.Evidence),
                TextSize = 12f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) },
            };
            guessNote.SetTextColor(new Color(primary));
            body.AddView(guessNote);
        }

        var helper = new TextView(ctx)
        {
            Text = L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。") + " " + L.T("输入与已有发言人相同的名字会自动合并。"),
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) },
        };
        helper.SetTextColor(new Color(muted));
        body.AddView(helper);

        var canEnroll = model.CanEnrollVoice(session.Id, voice);
        var rememberCheck = new CheckBox(ctx)
        {
            Text = L.T("记住 TA 的声音（下次开会自动识别）"),
            Checked = canEnroll && !string.IsNullOrEmpty(currentName) && model.Voices.HasName(currentName),
            Enabled = canEnroll,
            TextSize = 13f,
            Alpha = canEnroll ? 1f : 0.55f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(10) },
        };
        rememberCheck.SetTextColor(new Color(ink));
        body.AddView(rememberCheck);

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("保存"),
            () =>
            {
                sheet.Dismiss();
                onCommit(input.Text?.Trim() ?? "", canEnroll && rememberCheck.Checked);
            },
            () =>
            {
                sheet.Dismiss();
                onCancel();
            },
            neutralText: string.IsNullOrEmpty(currentName) ? null : L.F("恢复为发言人 {0}", number),
            onNeutral: string.IsNullOrEmpty(currentName) ? null : () =>
            {
                sheet.Dismiss();
                onCommit("", false);
            }));

        return sheet;
    }

    public static BottomSheetDialog ShowInsertLinesSheet(
        Context ctx,
        AndroidAppModel model,
        Session session,
        Action<IReadOnlyList<TranscriptInsertEntry>> onInsert,
        Action<string> onToast)
    {
        var fallbackSeconds = session.Lines.Count > 0 ? Math.Round((session.Lines[^1].End ?? session.Lines[^1].T) + 1.0, 0) : 0;
        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, L.T("补录逐字稿内容"));

        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);

        var hint = new TextView(ctx)
        {
            Text = L.T("可手工补录中断期间遗漏的发言，支持按「发言人: 内容」每行一句批量插入，随后可重新生成 AI 纪要。"),
            TextSize = 12f,
        };
        hint.SetTextColor(new Color(muted));
        body.AddView(hint);

        var timeInput = new EditText(ctx) { Text = TranscriptExport.Clock(fallbackSeconds), Hint = "05:20", TextSize = 14f };
        timeInput.SetSingleLine(true);
        body.AddView(timeInput);

        var speakerOptions = new List<(string Speaker, int? Voice, string Label)>
        {
            ("them", null, L.T("发言人（默认）")),
            ("me", null, L.T("我")),
        };
        var mode = model.SpeakerDisplayFor(session);
        var names = SpeakerLabels.Names(session);
        foreach (var (voice, num) in SpeakerLabels.VoiceNumbers(session).OrderBy(kv => kv.Value))
            speakerOptions.Add(("them", voice, SpeakerLabels.Format(num, names.GetValueOrDefault(num), mode, n => L.F("发言人 {0}", n))));

        var spSpinner = new Spinner(ctx, SpinnerMode.Dropdown);
        var spAdapter = new ArrayAdapter<string>(ctx, Android.Resource.Layout.SimpleSpinnerItem, speakerOptions.Select(o => o.Label).ToList());
        spAdapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
        spSpinner.Adapter = spAdapter;
        body.AddView(spSpinner);

        var templateCheck = new CheckBox(ctx) { Text = L.T("自动识别每行「发言人: 内容」及行首时间"), Checked = true, TextSize = 12.5f };
        templateCheck.SetTextColor(new Color(ink));
        body.AddView(templateCheck);

        var contentInput = new EditText(ctx)
        {
            Hint = L.T("例如：\n张三: 刚才断电期间确定下周三发布\n李四: 我这边负责联调测试"),
            TextSize = 14f,
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
            Gravity = GravityFlags.Top | GravityFlags.Start,
        };
        contentInput.SetMinLines(4);
        contentInput.SetMaxLines(8);
        body.AddView(contentInput);

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("插入逐字稿"),
            () =>
            {
                var idx = spSpinner.SelectedItemPosition;
                var picked = idx >= 0 && idx < speakerOptions.Count ? speakerOptions[idx] : ("them", (int?)null, "");
                var startT = TranscriptInsert.ParseTimestamp(timeInput.Text, fallbackSeconds);
                var entries = TranscriptInsert.Parse(contentInput.Text, startT, picked.Item1, picked.Item2, parseSpeakerPrefix: templateCheck.Checked);
                if (entries.Count == 0) { onToast(L.T("请输入要补录的内容")); return; }
                sheet.Dismiss();
                onInsert(entries);
            },
            () => sheet.Dismiss()));

        return sheet;
    }

    public static BottomSheetDialog ShowEditLineSheet(
        Context ctx,
        string who,
        string time,
        string src,
        string? dst,
        Action<string, string?> onSave,
        Action onDelete,
        Action<string> onToast)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, L.T("编辑逐字稿"));
        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);
        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);

        var meta = string.Join(" · ", new[] { who, time }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrWhiteSpace(meta))
        {
            var metaTv = new TextView(ctx) { Text = meta, TextSize = 12.5f };
            metaTv.SetTextColor(new Color(muted));
            body.AddView(metaTv);
        }

        var srcInput = new EditText(ctx)
        {
            Text = src,
            Hint = L.T("输入原文内容"),
            TextSize = 14f,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) },
        };
        srcInput.SetMinLines(3);
        srcInput.SetMaxLines(6);
        srcInput.SetTextColor(new Color(ink));
        srcInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        srcInput.Background = LiveNotesViewBuilder.MakeRounded(ground, Dp(8));
        body.AddView(srcInput);

        EditText? dstInput = null;
        if (!string.IsNullOrEmpty(dst))
        {
            dstInput = new EditText(ctx)
            {
                Text = dst,
                Hint = L.T("留空可清除译文"),
                TextSize = 13.5f,
                Gravity = GravityFlags.Top | GravityFlags.Start,
                InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(10) },
            };
            dstInput.SetMinLines(2);
            dstInput.SetMaxLines(5);
            dstInput.SetTextColor(new Color(ink));
            dstInput.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
            dstInput.Background = LiveNotesViewBuilder.MakeRounded(ground, Dp(8));
            body.AddView(dstInput);
        }

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("保存"),
            () =>
            {
                var cleanSrc = srcInput.Text?.Trim() ?? "";
                if (cleanSrc.Length == 0) { onToast(L.T("原文不能为空")); srcInput.RequestFocus(); return; }
                var cleanDst = dstInput != null ? (dstInput.Text?.Trim() ?? "") : null;
                sheet.Dismiss();
                onSave(cleanSrc, cleanDst);
            },
            () => sheet.Dismiss(),
            neutralText: L.T("删除此句"),
            onNeutral: () =>
            {
                sheet.Dismiss();
                onDelete();
            },
            neutralDanger: true));

        return sheet;
    }

    public static BottomSheetDialog ShowCorrectTermSheet(
        Context ctx,
        AndroidAppModel model,
        Session session,
        string src,
        Action<string, string, bool> onSave)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var (sheet, _, body) = SessionDetailSheets.CreateSheet(ctx, L.T("改正并加入词库"));
        var ground = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground);
        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);

        var quote = new TextView(ctx)
        {
            Text = L.F("原文：{0}", src),
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) },
        };
        quote.SetTextColor(new Color(muted));
        quote.SetTextIsSelectable(true);
        quote.Background = LiveNotesViewBuilder.MakeRounded(ground, Dp(8));
        quote.SetPadding(Dp(10), Dp(8), Dp(10), Dp(8));
        body.AddView(quote);

        var heardLayout = new TextInputLayout(ctx) { Hint = L.T("误识别词"), BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline };
        heardLayout.SetBoxCornerRadii(8 * dp, 8 * dp, 8 * dp, 8 * dp);
        var heardInput = new TextInputEditText(heardLayout.Context!) { InputType = InputTypes.ClassText };
        heardInput.SetSingleLine(true);
        heardLayout.AddView(heardInput);
        body.AddView(heardLayout);

        var rightLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("正确写法"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(10) },
        };
        rightLayout.SetBoxCornerRadii(8 * dp, 8 * dp, 8 * dp, 8 * dp);
        var rightInput = new TextInputEditText(rightLayout.Context!) { InputType = InputTypes.ClassText };
        rightInput.SetSingleLine(true);
        rightLayout.AddView(rightInput);
        body.AddView(rightLayout);

        var replaceCheck = new MaterialCheckBox(ctx)
        {
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(8) },
        };
        body.AddView(replaceCheck);

        void SyncState()
        {
            var heard = heardInput.Text?.Trim() ?? "";
            var right = rightInput.Text?.Trim() ?? "";
            if (heard.Length == 0 || heard == right)
            {
                replaceCheck.Visibility = ViewStates.Gone;
                replaceCheck.Checked = false;
                return;
            }
            var latest = model.Store.Snapshot(session.Id) ?? session;
            var count = latest.Lines.Sum(l => Glossary.CountOf(l.Src, heard));
            replaceCheck.Visibility = ViewStates.Visible;
            replaceCheck.Text = L.F("同时改正这场会议里的 {0} 处「{1}」", count, heard);
            replaceCheck.Enabled = count > 0;
            replaceCheck.Checked = count > 0;
        }
        heardInput.TextChanged += (_, _) => SyncState();
        rightInput.TextChanged += (_, _) => SyncState();

        body.AddView(SessionDetailSheets.BuildFooterButtons(
            ctx,
            L.T("加入词库"),
            () =>
            {
                var heard = heardInput.Text?.Trim() ?? "";
                var right = rightInput.Text?.Trim() ?? "";
                if (right.Length == 0) return;
                sheet.Dismiss();
                onSave(heard, right, replaceCheck.Checked);
            },
            () => sheet.Dismiss()));

        return sheet;
    }
}
