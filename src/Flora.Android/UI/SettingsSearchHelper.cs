using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Flora.Localization;

namespace Flora.App.UI;

internal sealed record SettingsSearchEntry(
    int PageId,
    int FocusViewId,
    string CategoryTitle,
    string Title,
    string Summary,
    string Keywords);

internal sealed class SettingsSearchController
{
    private readonly Context ctx;
    private readonly EditText input;
    private readonly ImageButton clearBtn;
    private readonly TextView countText;
    private readonly View categoriesCard;
    private readonly View resultsCard;
    private readonly LinearLayout resultsList;
    private readonly TextView emptyText;
    private readonly Func<IReadOnlyList<SettingsSearchEntry>> entriesProvider;
    private readonly Action<int, int> onSelect;

    private SettingsSearchController(
        Context ctx,
        EditText input,
        ImageButton clearBtn,
        TextView countText,
        View categoriesCard,
        View resultsCard,
        LinearLayout resultsList,
        TextView emptyText,
        Func<IReadOnlyList<SettingsSearchEntry>> entriesProvider,
        Action<int, int> onSelect)
    {
        this.ctx = ctx;
        this.input = input;
        this.clearBtn = clearBtn;
        this.countText = countText;
        this.categoriesCard = categoriesCard;
        this.resultsCard = resultsCard;
        this.resultsList = resultsList;
        this.emptyText = emptyText;
        this.entriesProvider = entriesProvider;
        this.onSelect = onSelect;

        input.TextChanged += (_, _) => ApplyFilter();
        clearBtn.Click += (_, _) =>
        {
            input.Text = "";
            input.RequestFocus();
        };
    }

    public static SettingsSearchController? Attach(
        View root,
        Context ctx,
        Func<IReadOnlyList<SettingsSearchEntry>> entriesProvider,
        Action<int, int> onSelect)
    {
        var input = root.FindViewById<EditText>(Resource.Id.settingsSearchInput);
        var clearBtn = root.FindViewById<ImageButton>(Resource.Id.settingsSearchClearBtn);
        var countText = root.FindViewById<TextView>(Resource.Id.settingsSearchCount);
        var categoriesCard = root.FindViewById<View>(Resource.Id.settingsCategoriesCard);
        var resultsCard = root.FindViewById<View>(Resource.Id.settingsSearchResultsCard);
        var resultsList = root.FindViewById<LinearLayout>(Resource.Id.settingsSearchResultsList);
        var emptyText = root.FindViewById<TextView>(Resource.Id.settingsSearchEmptyText);
        if (input == null || clearBtn == null || countText == null || categoriesCard == null
            || resultsCard == null || resultsList == null || emptyText == null)
            return null;

        return new SettingsSearchController(
            ctx, input, clearBtn, countText, categoriesCard, resultsCard, resultsList, emptyText,
            entriesProvider, onSelect);
    }

    public static IReadOnlyList<SettingsSearchEntry> BuildEntries(View root, Context ctx)
    {
        string Cat(int pageId) => SettingsCategoryText.CategoryTitle(ctx, pageId);
        string Txt(int id, string fallback) => root.FindViewById<TextView>(id)?.Text is { Length: > 0 } t ? t : fallback;
        return
        [
            new(Resource.Id.settingsRecognitionPage, Resource.Id.settingsRowModels, Cat(Resource.Id.settingsRecognitionPage), Txt(Resource.Id.settingsModelsTitle, L.T("语音识别模型")), Txt(Resource.Id.settingsModelsSub, ""), "asr whisper sensevoice remote 远程识别 模型"),
            new(Resource.Id.settingsRecognitionPage, Resource.Id.settingsMirrorTitle, Cat(Resource.Id.settingsRecognitionPage), Txt(Resource.Id.settingsMirrorTitle, L.T("中国加速通道")), Txt(Resource.Id.settingsMirrorSub, ""), "mirror 镜像 加速 下载"),
            new(Resource.Id.settingsRecognitionPage, Resource.Id.settingsRowGlossary, Cat(Resource.Id.settingsRecognitionPage), Txt(Resource.Id.settingsGlossaryTitle, L.T("词库管理")), Txt(Resource.Id.settingsGlossarySub, ""), "glossary 术语 词库 纠错"),
            new(Resource.Id.settingsSubtitlesPage, Resource.Id.settingsRowTargetLang, Cat(Resource.Id.settingsSubtitlesPage), Txt(Resource.Id.settingsTargetLangTitle, L.T("字幕目标语言")), Txt(Resource.Id.settingsTargetLangValue, ""), "language target 语言 翻译"),
            new(Resource.Id.settingsSubtitlesPage, Resource.Id.settingsRowTranslator, Cat(Resource.Id.settingsSubtitlesPage), Txt(Resource.Id.settingsTranslatorTitle, L.T("翻译源")), Txt(Resource.Id.settingsTranslatorValue, ""), "translator 翻译源 ai 免费翻译"),
            new(Resource.Id.settingsSubtitlesPage, Resource.Id.settingsFloatingSubTitle, Cat(Resource.Id.settingsSubtitlesPage), Txt(Resource.Id.settingsFloatingSubTitle, L.T("悬浮双语字幕条")), Txt(Resource.Id.settingsFloatingSubSub, ""), "floating overlay 悬浮字幕"),
            new(Resource.Id.settingsSubtitlesPage, Resource.Id.rowFloatingOpacity, Cat(Resource.Id.settingsSubtitlesPage), Txt(Resource.Id.settingsFloatingOpacityTitle, L.T("悬浮字幕不透明度")), Txt(Resource.Id.settingsFloatingOpacityValue, ""), "opacity 透明度"),
            new(Resource.Id.settingsSubtitlesPage, Resource.Id.settingsRowScreenPrivacy, Cat(Resource.Id.settingsSubtitlesPage), Txt(Resource.Id.settingsScreenPrivacyTitle, ""), Txt(Resource.Id.settingsScreenPrivacySub, ""), "privacy secure 隐私 防录屏 投屏 共享"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsLiveNotesTitle, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsLiveNotesTitle, L.T("自动纪要")), Txt(Resource.Id.settingsLiveNotesSub, ""), "live notes 自动纪要 间隔"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsLiveFocusTitle, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsLiveFocusTitle, L.T("开会时默认开启实时重点")), Txt(Resource.Id.settingsLiveFocusSub, ""), "live focus coach 实时重点 参谋 回答 追问 间隔"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsRowNotesLang, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsNotesLangTitle, L.T("纪要输出语言")), Txt(Resource.Id.settingsNotesLangValue, ""), "notes language 纪要语言"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsRowTemplates, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsTemplatesTitle, L.T("纪要模板中心")), Txt(Resource.Id.settingsTemplatesSub, ""), "template 模板"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsKeepAudioTitle, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsKeepAudioTitle, L.T("会后保留本机录音")), Txt(Resource.Id.settingsKeepAudioSub, ""), "audio keep 录音 回听"),
            new(Resource.Id.settingsMeetingPage, Resource.Id.settingsRowSilenceEnd, Cat(Resource.Id.settingsMeetingPage), Txt(Resource.Id.settingsSilenceEndTitle, L.T("静音自动结束")), Txt(Resource.Id.settingsSilenceEndValue, ""), "silence auto end 静音 自动结束"),
            new(Resource.Id.settingsSpeakersPage, Resource.Id.settingsSpeakerVoicesTitle, Cat(Resource.Id.settingsSpeakersPage), Txt(Resource.Id.settingsSpeakerVoicesTitle, ""), Txt(Resource.Id.settingsSpeakerVoicesSub, ""), "speaker diarization 发言人 区分"),
            new(Resource.Id.settingsSpeakersPage, Resource.Id.settingsRedoSpeakersTitle, Cat(Resource.Id.settingsSpeakersPage), Txt(Resource.Id.settingsRedoSpeakersTitle, ""), Txt(Resource.Id.settingsRedoSpeakersSub, ""), "redo speaker 校对 发言人"),
            new(Resource.Id.settingsSpeakersPage, Resource.Id.settingsRowSpeakerDisplay, Cat(Resource.Id.settingsSpeakersPage), Txt(Resource.Id.settingsSpeakerDisplayTitle, L.T("发言人显示")), Txt(Resource.Id.settingsSpeakerDisplayValue, ""), "display mode 匿名 编号"),
            new(Resource.Id.settingsSpeakersPage, Resource.Id.settingsRowSpeakerKeywords, Cat(Resource.Id.settingsSpeakersPage), Txt(Resource.Id.settingsSpeakerKeywordsTitle, L.T("姓名识别触发词")), Txt(Resource.Id.settingsSpeakerKeywordsValue, ""), "keywords 触发词"),
            new(Resource.Id.settingsSpeakersPage, Resource.Id.settingsRowVoiceLibrary, Cat(Resource.Id.settingsSpeakersPage), Txt(Resource.Id.settingsVoiceLibraryTitle, L.T("声纹库管理")), Txt(Resource.Id.settingsVoiceLibraryValue, ""), "voiceprint 声纹"),
            new(Resource.Id.settingsIntegrationPage, Resource.Id.settingsRowAi, Cat(Resource.Id.settingsIntegrationPage), Txt(Resource.Id.settingsAiTitle, L.T("AI 服务")), Txt(Resource.Id.settingsAiSub, ""), "ai openai deepseek provider 大模型 key"),
            new(Resource.Id.settingsIntegrationPage, Resource.Id.settingsRowSync, Cat(Resource.Id.settingsIntegrationPage), Txt(Resource.Id.settingsSyncTitle, L.T("云同步")), Txt(Resource.Id.settingsSyncSub, ""), "sync webdav s3 e2ee 云同步"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowUiLang, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsUiLangTitle, L.T("界面语言")), Txt(Resource.Id.settingsUiLangValue, ""), "language 界面语言"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowTheme, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsThemeTitle, L.T("外观主题")), Txt(Resource.Id.settingsThemeValue, ""), "theme dark light 主题 外观"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowBattery, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsBatteryTitle, L.T("后台运行与电池优化")), Txt(Resource.Id.settingsBatterySub, ""), "battery background 电池 后台"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowUpdate, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsUpdateTitle, L.T("版本与更新")), Txt(Resource.Id.settingsUpdateSub, ""), "update version 更新 版本"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowExportLog, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsExportLogTitle, L.T("导出调试日志")), Txt(Resource.Id.settingsExportLogSub, ""), "log debug 日志"),
            new(Resource.Id.settingsGeneralPage, Resource.Id.settingsRowGitHub, Cat(Resource.Id.settingsGeneralPage), Txt(Resource.Id.settingsGitHubTitle, L.T("GitHub 项目仓库")), Txt(Resource.Id.settingsGitHubSub, ""), "github 源码 仓库"),
        ];
    }

    public void RefreshLocalization()
    {
        input.Hint = SettingsCategoryText.SearchHint(ctx);
        emptyText.Text = SettingsCategoryText.SearchEmpty(ctx);
        clearBtn.ContentDescription = L.T("清除搜索");
        ApplyFilter();
    }

    public void ApplyFilter()
    {
        var q = (input.Text ?? "").Trim();
        if (q.Length == 0)
        {
            categoriesCard.Visibility = ViewStates.Visible;
            resultsCard.Visibility = ViewStates.Gone;
            emptyText.Visibility = ViewStates.Gone;
            clearBtn.Visibility = ViewStates.Gone;
            countText.Visibility = ViewStates.Gone;
            resultsList.RemoveAllViews();
            return;
        }

        categoriesCard.Visibility = ViewStates.Gone;
        clearBtn.Visibility = ViewStates.Visible;

        var entries = entriesProvider();
        var matches = entries.Where(e =>
            e.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || e.Summary.Contains(q, StringComparison.OrdinalIgnoreCase)
            || e.CategoryTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
            || e.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        countText.Visibility = ViewStates.Visible;
        countText.Text = string.Format(ctx.GetString(Resource.String.settings_search_count), matches.Count);
        countText.SetTextColor(new Color(AndroidTheme.ColorOf(ctx,
            matches.Count > 0 ? Resource.Color.flora_primary : Resource.Color.flora_warn_text)));

        resultsList.RemoveAllViews();
        if (matches.Count == 0)
        {
            resultsCard.Visibility = ViewStates.Gone;
            emptyText.Visibility = ViewStates.Visible;
            return;
        }

        emptyText.Visibility = ViewStates.Gone;
        resultsCard.Visibility = ViewStates.Visible;
        RenderRows(matches);
    }

    private void RenderRows(IReadOnlyList<SettingsSearchEntry> matches)
    {
        var dp = ctx.Resources!.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);
        var ink = AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink);
        var muted = AndroidTheme.ColorOf(ctx, Resource.Color.flora_muted);
        var primary = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary);
        var primarySoft = AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft);
        var line = AndroidTheme.ColorOf(ctx, Resource.Color.flora_line);

        for (var i = 0; i < matches.Count; i++)
        {
            var entry = matches[i];
            if (i > 0)
            {
                var div = new View(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1)))
                    {
                        LeftMargin = Dp(16),
                        RightMargin = Dp(16),
                    },
                };
                div.SetBackgroundColor(new Color(line));
                resultsList.AddView(div);
            }

            var row = new LinearLayout(ctx)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetPadding(Dp(16), Dp(12), Dp(16), Dp(12));

            var col = new LinearLayout(ctx)
            {
                Orientation = Orientation.Vertical,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                {
                    RightMargin = Dp(10),
                },
            };

            var catPill = new TextView(ctx)
            {
                Text = entry.CategoryTitle,
                TextSize = 11f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(4),
                },
            };
            catPill.SetTypeface(null, TypefaceStyle.Bold);
            catPill.SetTextColor(new Color(primary));
            catPill.Background = LiveNotesViewBuilder.MakeRounded(primarySoft, Dp(4));
            catPill.SetPadding(Dp(6), Dp(2), Dp(6), Dp(2));
            col.AddView(catPill);

            var titleTv = new TextView(ctx) { Text = entry.Title, TextSize = 14.5f };
            titleTv.SetTypeface(null, TypefaceStyle.Bold);
            titleTv.SetTextColor(new Color(ink));
            col.AddView(titleTv);

            if (!string.IsNullOrWhiteSpace(entry.Summary))
            {
                var subTv = new TextView(ctx)
                {
                    Text = entry.Summary,
                    TextSize = 12f,
                    Ellipsize = Android.Text.TextUtils.TruncateAt.End,
                };
                subTv.SetMaxLines(2);
                subTv.SetTextColor(new Color(muted));
                col.AddView(subTv);
            }

            row.AddView(col);

            var chevron = new ImageView(ctx)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(20), Dp(20)),
            };
            chevron.SetImageResource(Resource.Drawable.ic_chevron_right);
            row.AddView(chevron);

            row.Click += (_, _) => onSelect(entry.PageId, entry.FocusViewId);
            resultsList.AddView(row);
        }
    }
}

internal static class SettingsCategoryText
{
    public static string CategoryTitle(Context ctx, int pageId) => pageId switch
    {
        var p when p == Resource.Id.settingsRecognitionPage => ByLang("语音与词库", "Speech & Glossary", "語音與詞庫", "音声と用語集", "음성 및 용어집", ctx, Resource.String.settings_cat_recognition_title),
        var p when p == Resource.Id.settingsSubtitlesPage => L.T("字幕与翻译"),
        var p when p == Resource.Id.settingsMeetingPage => L.T("会议与纪要"),
        var p when p == Resource.Id.settingsSpeakersPage => L.T("发言人与声纹"),
        var p when p == Resource.Id.settingsIntegrationPage => ByLang("集成与云同步", "Integrations & Sync", "整合與雲端同步", "連携とクラウド同期", "연동 및 클라우드 동기화", ctx, Resource.String.settings_cat_integration_title),
        _ => L.T("通用"),
    };

    public static string CategorySummary(Context ctx, int pageId) => pageId switch
    {
        var p when p == Resource.Id.settingsRecognitionPage => ByLang(
            "语音识别模型、远程 ASR、镜像加速与词库",
            "ASR models, remote ASR, China mirror, and glossary",
            "語音辨識模型、遠端 ASR、鏡像加速與詞庫",
            "音声認識モデル、リモート ASR、ミラー加速、用語集",
            "음성 인식 모델, 원격 ASR, 다운로드 미러, 용어집",
            ctx, Resource.String.settings_cat_recognition_summary),
        var p when p == Resource.Id.settingsSubtitlesPage => ByLang(
            "目标语言、翻译源、悬浮字幕与隐私保护",
            "Target language, translator, floating subtitles, and capture privacy",
            "目標語言、翻譯源、懸浮字幕與隱私保護",
            "翻訳先言語、翻訳ソース、フローティング字幕、画面保護",
            "대상 언어, 번역 엔진, 플로팅 자막 및 화면 보호",
            ctx, Resource.String.settings_cat_subtitles_summary),
        var p when p == Resource.Id.settingsMeetingPage => ByLang(
            "自动纪要、模板、录音留存与静音自动结束",
            "Live notes, templates, audio retention, and silence auto-end",
            "自動紀要、範本、錄音留存與靜音自動結束",
            "自動議事録、テンプレート、録音保存、無音自動終了",
            "자동 회의록, 템플릿, 녹음 보관 및 무음 자동 종료",
            ctx, Resource.String.settings_cat_meeting_summary),
        var p when p == Resource.Id.settingsSpeakersPage => L.T("区分发言人、姓名显示和声纹库"),
        var p when p == Resource.Id.settingsIntegrationPage => ByLang(
            "AI 大模型服务与多端云同步配置",
            "AI model providers and multi-device cloud sync",
            "AI 大模型服務與多端雲端同步設定",
            "AI プロバイダーとマルチデバイスクラウド同期",
            "AI 모델 서비스 및 다중 기기 클라우드 동기화",
            ctx, Resource.String.settings_cat_integration_summary),
        _ => ByLang(
            "界面语言、外观、后台电池优化、更新与日志",
            "Language, theme, battery optimization, updates, and logs",
            "介面語言、外觀、背景電池最佳化、更新與日誌",
            "表示言語、テーマ、バッテリー最適化、更新とログ",
            "인터페이스 언어, 테마, 배터리 최적화, 업데이트 및 로그",
            ctx, Resource.String.settings_cat_general_summary),
    };

    public static string SearchHint(Context ctx) => ByLang(
        "搜索设置项（如：模型、翻译、声纹、同步）",
        "Search settings (model, translation, voiceprint, sync…)",
        "搜尋設定項（如：模型、翻譯、聲紋、同步）",
        "設定を検索（モデル、翻訳、声紋、同期…）",
        "설정 검색 (모델, 번역, 성문, 동기화…)",
        ctx, Resource.String.settings_search_hint);

    public static string SearchEmpty(Context ctx) => ByLang(
        "没有匹配的设置项",
        "No matching settings",
        "沒有符合的設定項",
        "一致する設定項目がありません",
        "일치하는 설정이 없습니다",
        ctx, Resource.String.settings_search_empty);

    private static string ByLang(string zhCn, string en, string zhTw, string ja, string ko, Context ctx, int resId)
    {
        if (string.IsNullOrEmpty(L.Language)) return ctx.GetString(resId);
        return L.Language switch
        {
            "zh-CN" => zhCn,
            "zh-TW" => zhTw,
            "ja" => ja,
            "ko" => ko,
            _ => en,
        };
    }
}

internal static class SettingsUiLabels
{
    public static string UiLanguage(string code) => code switch
    {
        "zh-CN" => "简体中文",
        "zh-TW" => "繁體中文",
        "en" => "English",
        "ja" => "日本語",
        "ko" => "한국어",
        _ => L.T("跟随系统"),
    };

    public static string MachineTranslator(string id) => id switch
    {
        MachineTranslators.Auto => L.T("自动（推荐）"),
        MachineTranslators.Ai => L.T("AI 大模型"),
        _ => MachineTranslators.ById(id) is { } e ? L.T(e.Name) : L.T("自动（推荐）"),
    };

    public static string SilenceMode(MeetingEndWatch.Silence mode) => mode switch
    {
        MeetingEndWatch.Silence.End => L.T("直接结束"),
        MeetingEndWatch.Silence.Off => L.T("不处理"),
        _ => L.T("先提醒再结束"),
    };

    public static string SpeakerDisplay(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };
}
