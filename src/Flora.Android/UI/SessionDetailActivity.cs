using System.Globalization;
using System.Text;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.CheckBox;
using Google.Android.Material.Dialog;
using Google.Android.Material.ProgressIndicator;
using Google.Android.Material.TextField;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;
using ClipboardManager = Android.Content.ClipboardManager;
using ColorStateList = Android.Content.Res.ColorStateList;
using Encoding = System.Text.Encoding;
using Orientation = Android.Widget.Orientation;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;
using Uri = Android.Net.Uri;

namespace Flora.App.UI;

/// Meeting detail screen: bilingual transcript with glossary marks and search navigation,
/// card-based meeting notes, inline speaker renaming/merging, and multi-format export sharing.
[Activity(
    Name = "app.echonote.mobile.UI.SessionDetailActivity",
    Exported = false,
    Theme = "@style/Theme.Flora",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("app.echonote.mobile.UI.SessionDetailActivity")]
public sealed class SessionDetailActivity : AppCompatActivity
{
    public const string ExtraSessionId = "session_id";
    public const string ExtraSearchQuery = "search_query";
    public const string ExtraPreferNotes = "prefer_notes";

    private const string StateSessionId = "detail_session_id";
    private const string StateSearchQuery = "detail_search_query";
    private const string StateShowNotes = "detail_show_notes";
    private const string StateSearchIndex = "detail_search_index";
    private const string StateUserPickedTab = "detail_user_picked_tab";
    private const string StateSearchSwitched = "detail_search_switched";
    private const string StateAudioPlaybackRate = "detail_audio_playback_rate";
    private const int AudioSeekStepMs = 10_000;
    private static readonly float[] AudioPlaybackRates = [1.0f, 1.25f, 1.5f, 2.0f, 0.75f];

    private int ColorInk => AndroidTheme.ColorOf(this, Resource.Color.flora_ink);
    private int ColorSurface => AndroidTheme.ColorOf(this, Resource.Color.flora_surface);
    private int ColorPrimary => AndroidTheme.ColorOf(this, Resource.Color.flora_primary);
    private int ColorPrimarySoft => AndroidTheme.ColorOf(this, Resource.Color.flora_primary_soft);
    private int ColorPrimaryStroke => AndroidTheme.ColorOf(this, Resource.Color.flora_primary_soft_border);
    private int ColorMuted => AndroidTheme.ColorOf(this, Resource.Color.flora_muted);
    private int ColorLine => AndroidTheme.ColorOf(this, Resource.Color.flora_line);
    private int ColorGround => AndroidTheme.ColorOf(this, Resource.Color.flora_ground);
    private int ColorTabTrack => AndroidTheme.ColorOf(this, Resource.Color.flora_surface_alt);
    private int ColorOnAir => AndroidTheme.ColorOf(this, Resource.Color.flora_on_air);
    private int ColorSpeakerFallback => AndroidTheme.ColorOf(this, Resource.Color.flora_faint);

    private AndroidAppModel Model => FloraApplication.CurrentModel;

    public static Intent CreateIntent(Context context, string sessionId, string? searchQuery = null, bool preferNotes = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sessionId);
        var intent = new Intent(context, typeof(SessionDetailActivity));
        intent.PutExtra(ExtraSessionId, sessionId);
        if (!string.IsNullOrWhiteSpace(searchQuery))
            intent.PutExtra(ExtraSearchQuery, searchQuery.Trim());
        if (preferNotes)
            intent.PutExtra(ExtraPreferNotes, true);
        return intent;
    }

    // Views
    private ImageButton? backBtn;
    private ImageButton? collapseHeaderBtn;
    private ImageButton? deleteMeetingBtn;
    private View? actionsRow;
    private View? notesToolsBar;
    private bool headerCollapsed;
    private bool? lastCompactOrientation;
    private View? titleContainer;
    private TextView? titleText;
    private TextView? metaText;
    private MaterialButton? askBtn;
    private MaterialButton? exportBtn;
    private View? speakerScroll;
    private LinearLayout? speakerRow;
    private LinearLayout? templatePicker;
    private TextView? templatePrefix;
    private TextView? templateValue;
    private MaterialButton? generateBtn;
    private LinearLayout? tabGroup;
    private TextView? tabNotes;
    private TextView? tabLines;
    private LinearLayout? progressStrip;
    private LinearProgressIndicator? notesProgress;
    private TextView? notesStatusText;
    private LinearLayout? searchBar;
    private View? searchDivider;
    private TextView? searchQueryText;
    private TextView? searchCountText;
    private ImageButton? searchPrevBtn;
    private ImageButton? searchNextBtn;
    private ImageButton? searchClearBtn;
    private ScrollView? notesScroll;
    private LinearLayout? notesContainer;
    private View? linesPane;
    private LinearLayout? linesActionBar;
    private MaterialButton? resumeBtn;
    private MaterialButton? insertLinesBtn;
    private LinearLayout? audioBar;
    private View? audioDivider;
    private TextView? audioPlayBtn;
    private TextView? audioBackBtn;
    private TextView? audioFwdBtn;
    private TextView? audioSpeedBtn;
    private SeekBar? audioSeekBar;
    private TextView? audioTimeText;
    private TextView? audioDeleteBtn;
    private RecyclerView? linesRecycler;
    private LinearLayoutManager? linesLayoutManager;
    private DetailLineAdapter? linesAdapter;
    private TextView? linesEmptyText;
    private DetailInsetsListener? insetsListener;

    private static readonly SnapshotBitmapLruCache SnapshotBitmapCache = new(maxBytes: 12 * 1024 * 1024, maxEntries: 32);
    private static readonly object AudioProbeCacheLock = new();
    private static readonly Dictionary<string, (AudioProbeCacheEntry Entry, LinkedListNode<string> Node)> AudioProbeCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> AudioProbeCacheOrder = new();
    private const int MaxAudioProbeCacheEntries = 64;

    private ActivityResultLauncher? snapshotPickerLauncher;
    private readonly Handler audioHandler = new(Looper.MainLooper!);
    private readonly UiRefreshCoalescer refreshCoalescer = new(180);
    private Java.Lang.Runnable? coalescedRefreshRunnable;
    private Java.Lang.Runnable? audioTickRunnable;
    private MediaPlayer? audioPlayer;
    private string? loadedAudioPath;
    private string[] loadedAudioPaths = [];
    private int[] segmentDurationsMs = [];
    private int[] segmentStartsMs = [];
    private int activeSegmentIndex;
    private AudioProbeCacheEntry? pendingAudioProbeEntry;
    private int probedAudioDurationMs;
    private bool audioSeeking;
    private int audioProbeGeneration;
    private string? audioProbeSessionId;
    private bool lastAudioWasLive;
    private int audioPlayerGeneration;
    private volatile bool audioPlayerPrepared;
    private bool audioPlayerPreparing;
    private bool audioPlayerEverStarted;
    private bool audioPlaybackCompleted;
    private bool pendingPlayAfterPrepare;
    private int? pendingSeekMsAfterPrepare;
    private int pendingSeekSeq;
    private int completedSeekSeq;
    private int? pendingSeekUiMs;
    private long pendingSeekUiSetAtMs;
    private float audioPlaybackRate = 1.0f;
    private float appliedPlaybackRate = 1.0f;
    private bool audioFollowPausedByUser;
    private double currentAudioStart;
    private int notesRenderGeneration;

    private AndroidX.AppCompat.App.AlertDialog? activeDialog;
    private BottomSheetDialog? activeBottomSheet;
    private PopupMenu? activePopup;

    private string sessionId = "";
    private string searchQuery = "";
    private bool showNotes = true;
    private bool tabChosenByUser;
    private bool searchAutoSwitched;
    private bool isStarted;
    private bool isExporting;
    private bool waitingNotesResult;
    private int glossaryRevision;
    private string? notesRenderKey;
    private string? cachedVideosSessionId;
    private string? videosLoadingSessionId;
    private PocketMedia[]? cachedVideos;
    private int videosLoadGeneration;
    private NotesSearchSession? notesSearch;
    private readonly List<UnifiedSearchMatch> searchMatches = [];
    private int searchMatchIndex = -1;
    private List<DetailLineItem> currentLineItems = [];

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Model.ApplyScreenSecurity(this);
        SetContentView(Resource.Layout.activity_session_detail);

        sessionId = savedInstanceState?.GetString(StateSessionId)
            ?? Intent?.GetStringExtra(ExtraSessionId)
            ?? "";
        searchQuery = (savedInstanceState?.GetString(StateSearchQuery)
            ?? Intent?.GetStringExtra(ExtraSearchQuery)
            ?? "").Trim();

        if (savedInstanceState != null)
        {
            showNotes = savedInstanceState.GetBoolean(StateShowNotes, true);
            searchMatchIndex = savedInstanceState.GetInt(StateSearchIndex, -1);
            tabChosenByUser = savedInstanceState.GetBoolean(StateUserPickedTab, false);
            searchAutoSwitched = savedInstanceState.GetBoolean(StateSearchSwitched, false);
            var savedRate = savedInstanceState.GetFloat(StateAudioPlaybackRate, 1.0f);
            if (AudioPlaybackRates.Any(r => Math.Abs(r - savedRate) < 0.01f))
                audioPlaybackRate = savedRate;
        }
        else if (Intent?.GetBooleanExtra(ExtraPreferNotes, false) == true)
        {
            showNotes = true;
        }
        else if (Model.Store.Snapshot(sessionId) is { } initial)
        {
            showNotes = initial.Notes is { IsEmpty: false } || IsNotesBusyForSession() ||
                !string.IsNullOrWhiteSpace(initial.UserNotes) || initial.Snapshots is { Count: > 0 } ||
                Model.Store.Videos(sessionId).Length != 0;
        }

        BindViews();
        snapshotPickerLauncher = RegisterForActivityResult(
            new ActivityResultContracts.GetContent(),
            new DetailSnapshotPickerCallback(this));
        StyleControls();
        SetupInsets();
        SetupRecycler();
        WireEvents();
        ConfigureStatusBar();
        ApplyOrientationDensity(Resources?.Configuration);
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyOrientationDensity(newConfig);
    }

    private void ApplyOrientationDensity(Android.Content.Res.Configuration? config)
    {
        var compact = config != null && (config.Orientation == Android.Content.Res.Orientation.Landscape || (config.ScreenHeightDp > 0 && config.ScreenHeightDp < 480));
        if (collapseHeaderBtn != null)
            collapseHeaderBtn.Visibility = compact ? ViewStates.Visible : ViewStates.Gone;
        if (lastCompactOrientation != compact)
        {
            lastCompactOrientation = compact;
            headerCollapsed = compact;
        }
        UpdateHeaderCollapsedUi();
    }

    private void UpdateHeaderCollapsedUi()
    {
        if (actionsRow != null)
            actionsRow.Visibility = headerCollapsed ? ViewStates.Gone : ViewStates.Visible;
        if (notesToolsBar != null)
            notesToolsBar.Visibility = headerCollapsed ? ViewStates.Gone : ViewStates.Visible;
        if (collapseHeaderBtn != null)
        {
            collapseHeaderBtn.SetImageResource(headerCollapsed ? Resource.Drawable.ic_chevron_down : Resource.Drawable.ic_chevron_up);
            collapseHeaderBtn.ContentDescription = headerCollapsed ? L.T("展开头部工具栏") : L.T("折叠头部工具栏");
        }
    }

    protected override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        notesRenderKey = null;
        cachedVideosSessionId = null;
        videosLoadingSessionId = null;
        cachedVideos = null;
        videosLoadGeneration++;
        audioProbeSessionId = null;
        SubscribeEvents(true);
        RefreshAll(allowSearchJump: !searchAutoSwitched && searchQuery.Length > 0);
    }

    protected override void OnResume()
    {
        base.OnResume();
        Model.ApplyScreenSecurity(this);
        if (isStarted) RefreshAll(allowSearchJump: false);
    }

    protected override void OnStop()
    {
        isStarted = false;
        SubscribeEvents(false);
        CancelCoalescedRefresh();
        PauseAudioPlayback();
        base.OnStop();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutString(StateSessionId, sessionId);
        outState.PutString(StateSearchQuery, searchQuery);
        outState.PutBoolean(StateShowNotes, showNotes);
        outState.PutInt(StateSearchIndex, searchMatchIndex);
        outState.PutBoolean(StateUserPickedTab, tabChosenByUser);
        outState.PutBoolean(StateSearchSwitched, searchAutoSwitched);
        outState.PutFloat(StateAudioPlaybackRate, audioPlaybackRate);
    }

    protected override void OnDestroy()
    {
        SubscribeEvents(false);
        CancelCoalescedRefresh();
        coalescedRefreshRunnable?.Dispose();
        coalescedRefreshRunnable = null;
        videosLoadGeneration++;
        audioProbeGeneration++;
        ReleaseAudioPlayer();
        activePopup?.Dismiss();
        activePopup = null;
        activeDialog?.Dismiss();
        activeDialog = null;
        activeBottomSheet?.Dismiss();
        activeBottomSheet = null;
        base.OnDestroy();
    }

    private void BindViews()
    {
        backBtn = FindViewById<ImageButton>(Resource.Id.detailBackBtn);
        collapseHeaderBtn = FindViewById<ImageButton>(Resource.Id.detailCollapseHeaderBtn);
        deleteMeetingBtn = FindViewById<ImageButton>(Resource.Id.detailDeleteMeetingBtn);
        actionsRow = FindViewById<View>(Resource.Id.detailActionsRow);
        notesToolsBar = FindViewById<View>(Resource.Id.detailNotesToolsBar);
        titleContainer = FindViewById<View>(Resource.Id.detailTitleContainer);
        titleText = FindViewById<TextView>(Resource.Id.detailTitleText);
        metaText = FindViewById<TextView>(Resource.Id.detailMetaText);
        askBtn = FindViewById<MaterialButton>(Resource.Id.detailAskBtn);
        exportBtn = FindViewById<MaterialButton>(Resource.Id.detailExportBtn);
        speakerScroll = FindViewById<View>(Resource.Id.detailSpeakerScroll);
        speakerRow = FindViewById<LinearLayout>(Resource.Id.detailSpeakerRow);
        templatePicker = FindViewById<LinearLayout>(Resource.Id.detailTemplatePicker);
        templatePrefix = FindViewById<TextView>(Resource.Id.detailTemplatePrefix);
        templateValue = FindViewById<TextView>(Resource.Id.detailTemplateValue);
        generateBtn = FindViewById<MaterialButton>(Resource.Id.detailGenerateBtn);
        tabGroup = FindViewById<LinearLayout>(Resource.Id.detailTabGroup);
        tabNotes = FindViewById<TextView>(Resource.Id.detailTabNotes);
        tabLines = FindViewById<TextView>(Resource.Id.detailTabLines);
        progressStrip = FindViewById<LinearLayout>(Resource.Id.detailProgressStrip);
        notesProgress = FindViewById<LinearProgressIndicator>(Resource.Id.detailNotesProgress);
        notesStatusText = FindViewById<TextView>(Resource.Id.detailNotesStatusText);
        searchBar = FindViewById<LinearLayout>(Resource.Id.detailSearchBar);
        searchDivider = FindViewById<View>(Resource.Id.detailSearchDivider);
        searchQueryText = FindViewById<TextView>(Resource.Id.detailSearchQueryText);
        searchCountText = FindViewById<TextView>(Resource.Id.detailSearchCountText);
        searchPrevBtn = FindViewById<ImageButton>(Resource.Id.detailSearchPrevBtn);
        searchNextBtn = FindViewById<ImageButton>(Resource.Id.detailSearchNextBtn);
        searchClearBtn = FindViewById<ImageButton>(Resource.Id.detailSearchClearBtn);
        notesScroll = FindViewById<ScrollView>(Resource.Id.detailNotesScroll);
        notesContainer = FindViewById<LinearLayout>(Resource.Id.detailNotesContainer);
        linesPane = FindViewById<View>(Resource.Id.detailLinesPane);
        linesActionBar = FindViewById<LinearLayout>(Resource.Id.detailLinesActionBar);
        resumeBtn = FindViewById<MaterialButton>(Resource.Id.detailResumeBtn);
        insertLinesBtn = FindViewById<MaterialButton>(Resource.Id.detailInsertLinesBtn);
        audioBar = FindViewById<LinearLayout>(Resource.Id.detailAudioBar);
        audioDivider = FindViewById<View>(Resource.Id.detailAudioDivider);
        audioPlayBtn = FindViewById<TextView>(Resource.Id.detailAudioPlayBtn);
        audioBackBtn = FindViewById<TextView>(Resource.Id.detailAudioBackBtn);
        audioFwdBtn = FindViewById<TextView>(Resource.Id.detailAudioFwdBtn);
        audioSpeedBtn = FindViewById<TextView>(Resource.Id.detailAudioSpeedBtn);
        audioSeekBar = FindViewById<SeekBar>(Resource.Id.detailAudioSeekBar);
        audioTimeText = FindViewById<TextView>(Resource.Id.detailAudioTimeText);
        audioDeleteBtn = FindViewById<TextView>(Resource.Id.detailAudioDeleteBtn);
        linesRecycler = FindViewById<RecyclerView>(Resource.Id.detailLinesRecycler);
        linesEmptyText = FindViewById<TextView>(Resource.Id.detailLinesEmptyText);
    }

    private void StyleControls()
    {
        var dp = Resources!.DisplayMetrics!.Density;
        if (templatePicker != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            templatePicker.Background = bg;
        }
        if (tabGroup != null)
        {
            tabGroup.Background = LiveNotesViewBuilder.MakeRounded(ColorTabTrack, 10 * dp);
        }
        if (audioPlayBtn != null)
        {
            audioPlayBtn.Background = LiveNotesViewBuilder.MakeCircle(AndroidTheme.ColorOf(this, Resource.Color.flora_primary_btn_bg));
            audioPlayBtn.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_on_primary));
        }
        if (audioSpeedBtn != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 17 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorPrimaryStroke));
            audioSpeedBtn.Background = bg;
        }
        if (audioBackBtn != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 17 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            audioBackBtn.Background = bg;
        }
        if (audioFwdBtn != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 17 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            audioFwdBtn.Background = bg;
        }
    }

    private void SetupInsets()
    {
        var root = FindViewById<View>(Resource.Id.detailRoot);
        var topBar = FindViewById<View>(Resource.Id.detailTopBar);
        var controlsBar = FindViewById<View>(Resource.Id.detailControlsBar);
        if (root == null) return;

        insetsListener = new DetailInsetsListener(
            topBar, actionsRow, controlsBar, progressStrip, searchBar, notesScroll, linesRecycler, audioBar);
        ViewCompat.SetOnApplyWindowInsetsListener(root, insetsListener);
        ViewCompat.RequestApplyInsets(root);
    }

    private void ConfigureStatusBar() => AndroidTheme.ApplyStatusBar(this);

    private void SetupRecycler()
    {
        if (linesRecycler == null) return;
        linesLayoutManager = new LinearLayoutManager(this);
        linesAdapter = new DetailLineAdapter(OnSpeakerPillClicked, OnGlossaryLineClicked, OnLineLongClicked, OnDetailStarClicked, OnDetailPlayClicked, ShowEditLineDialog);
        linesRecycler.SetLayoutManager(linesLayoutManager);
        linesRecycler.SetAdapter(linesAdapter);
        linesRecycler.AddOnScrollListener(new LinesScrollListener(this));
        if (linesRecycler.GetItemAnimator() is SimpleItemAnimator animator)
        {
            animator.SupportsChangeAnimations = false;
        }
    }

    private void WireEvents()
    {
        if (backBtn != null) backBtn.Click += (_, _) => Finish();
        if (collapseHeaderBtn != null) collapseHeaderBtn.Click += (_, _) =>
        {
            headerCollapsed = !headerCollapsed;
            UpdateHeaderCollapsedUi();
        };
        if (deleteMeetingBtn != null) deleteMeetingBtn.Click += (_, _) =>
        {
            if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
            activeDialog?.Dismiss();
            activeDialog = DeleteMeetingDialog.Show(this, Model, session.Id, LocalizedDisplayTitle(session),
                ReleaseAudioPlayer);
        };
        if (titleContainer != null) titleContainer.Click += (_, _) => ShowRenameTitleDialog();
        if (askBtn != null) askBtn.Click += (_, _) => StartActivity(AskMeetingActivity.CreateIntent(this, sessionId));
        if (exportBtn != null) exportBtn.Click += (_, _) => ShowExportMenu();
        if (templatePicker != null) templatePicker.Click += (_, _) => ShowTemplatePicker();
        if (generateBtn != null) generateBtn.Click += (_, _) => OnGenerateNotesClicked();
        if (tabNotes != null) tabNotes.Click += (_, _) => SelectTab(notes: true, byUser: true);
        if (tabLines != null) tabLines.Click += (_, _) => SelectTab(notes: false, byUser: true);
        if (resumeBtn != null) resumeBtn.Click += (_, _) => OnResumeMeetingClicked();
        if (insertLinesBtn != null) insertLinesBtn.Click += (_, _) => ShowInsertLinesDialog();
        if (searchPrevBtn != null) searchPrevBtn.Click += (_, _) => MoveSearch(-1);
        if (searchNextBtn != null) searchNextBtn.Click += (_, _) => MoveSearch(1);
        if (searchClearBtn != null) searchClearBtn.Click += (_, _) => ClearSearch();
        if (audioPlayBtn != null) audioPlayBtn.Click += (_, _) => ToggleAudioPlayback();
        if (audioBackBtn != null) audioBackBtn.Click += (_, _) => SeekAudioByDeltaMs(-AudioSeekStepMs);
        if (audioFwdBtn != null) audioFwdBtn.Click += (_, _) => SeekAudioByDeltaMs(AudioSeekStepMs);
        if (audioSpeedBtn != null) audioSpeedBtn.Click += (_, _) => CycleAudioPlaybackRate();
        if (audioDeleteBtn != null) audioDeleteBtn.Click += (_, _) => ConfirmDeleteLocalAudio();
        if (audioSeekBar != null)
        {
            audioSeekBar.StartTrackingTouch += (_, _) =>
            {
                audioSeeking = true;
                completedSeekSeq = pendingSeekSeq;
                pendingSeekUiMs = null;
            };
            audioSeekBar.StopTrackingTouch += (_, args) =>
            {
                audioSeeking = false;
                if (args.SeekBar == null) return;
                audioPlaybackCompleted = false;
                var dur = TotalAudioDurationMs();
                if (dur > 0 && loadedAudioPaths.Length > 0)
                {
                    var targetGlobalMs = (int)Math.Clamp((long)dur * args.SeekBar.Progress / 1000L, 0L, dur);
                    SeekToGlobalMs(targetGlobalMs, playWhenReadyIfUnprepared: false);
                }
            };
        }
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.Store.Changed += OnStoreChanged;
            Model.NotesChanged += OnNotesChanged;
            Model.StateChanged += OnModelStateChanged;
            Model.Glossary.Changed += OnGlossaryChanged;
            Model.LineChanged += OnLineChanged;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.Store.Changed -= OnStoreChanged;
            Model.NotesChanged -= OnNotesChanged;
            Model.StateChanged -= OnModelStateChanged;
            Model.Glossary.Changed -= OnGlossaryChanged;
            Model.LineChanged -= OnLineChanged;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshAll(allowSearchJump: false);
    });

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!IsAlive()) return;
        if (Model.Store.Get(sessionId) == null) { Finish(); return; }
        ScheduleCoalescedRefresh(fullRefresh: true);
    });

    private void OnNotesChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshAll(allowSearchJump: false);
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        Model.ApplyScreenSecurity(this);
        if (IsAlive()) RefreshAll(allowSearchJump: false);
    });

    private void OnGlossaryChanged() => Model.Ui(() =>
    {
        glossaryRevision++;
        if (IsAlive()) RefreshAll(allowSearchJump: false);
    });

    private void OnLineChanged(string _) => Model.Ui(() => { if (IsAlive()) ScheduleCoalescedRefresh(fullRefresh: false); });

    private void ScheduleCoalescedRefresh(bool fullRefresh)
    {
        if (refreshCoalescer.Request(fullRefresh) is not { } delay) return;
        coalescedRefreshRunnable ??= new Java.Lang.Runnable(() =>
        {
            if (!refreshCoalescer.TryConsume(out var full) || !IsAlive()) return;
            if (full) { RefreshAll(allowSearchJump: false); return; }
            if (Model.Store.Snapshot(sessionId) is { } s) { RenderLines(s); RebuildSearchMatches(jumpToActive: false); }
        });
        audioHandler.PostDelayed(coalescedRefreshRunnable, delay);
    }

    private void CancelCoalescedRefresh() { refreshCoalescer.Cancel(); if (coalescedRefreshRunnable != null) audioHandler.RemoveCallbacks(coalescedRefreshRunnable); }

    private bool IsAlive() => isStarted && !IsDestroyed && !IsFinishing;

    private void RefreshAll(bool allowSearchJump)
    {
        if (IsDestroyed || IsFinishing) return;

        var session = Model.Store.Snapshot(sessionId);
        if (session == null)
        {
            ShowToast(L.T("会议不存在或已被删除"));
            Finish();
            return;
        }

        RenderLocalizedLabels();
        RenderHeader(session);
        RenderSpeakers(session);
        RenderNotesToolsAndProgress(session);
        RenderNotes(session);
        RenderLines(session);
        RebuildSearchMatches(jumpToActive: allowSearchJump);
        ApplyTabVisuals();
    }

    private void RenderLocalizedLabels()
    {
        if (backBtn != null) backBtn.ContentDescription = L.T("返回");
        if (deleteMeetingBtn != null) deleteMeetingBtn.ContentDescription = L.T("删除整场会议");
        if (askBtn != null) askBtn.Text = L.T("AI 追问");
        if (exportBtn != null) exportBtn.Text = L.T("导出 ▾");
        if (templatePrefix != null) templatePrefix.Text = L.T("模板");
        if (tabNotes != null) tabNotes.Text = L.T("纪要");
        if (tabLines != null) tabLines.Text = L.T("逐字稿");
        if (resumeBtn != null) resumeBtn.Text = L.T("继续会议");
        if (insertLinesBtn != null) insertLinesBtn.Text = L.T("＋ 补录内容");
        if (searchPrevBtn != null) searchPrevBtn.ContentDescription = L.T("上一个匹配");
        if (searchNextBtn != null) searchNextBtn.ContentDescription = L.T("下一个匹配");
        if (searchClearBtn != null) searchClearBtn.ContentDescription = L.T("清除搜索");
        if (linesEmptyText != null) linesEmptyText.Text = L.T("这场会议还没有逐字稿内容。");
        if (audioBackBtn != null) audioBackBtn.ContentDescription = L.T("快退 10 秒");
        if (audioFwdBtn != null) audioFwdBtn.ContentDescription = L.T("快进 10 秒");
        if (audioSpeedBtn != null)
        {
            var rateLabel = FormatPlaybackRate(audioPlaybackRate);
            audioSpeedBtn.Text = rateLabel;
            audioSpeedBtn.ContentDescription = L.F("播放倍速 {0}", rateLabel);
        }
    }

    private void RenderHeader(Session session)
    {
        if (titleText != null)
            titleText.Text = LocalizedDisplayTitle(session);

        if (metaText != null)
        {
            var m = (int)Math.Round(session.Duration.TotalMinutes);
            var durationLabel = m < 1 ? L.T("不到 1 分钟") : L.F("{0} 分钟", m);
            var liveSuffix = session.Id == Model.LiveSessionId ? L.T(" · 正在记录") : "";
            var groupId = Model.Store.GroupOf(session.Id);
            var groupName = groupId != null ? Model.Store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name : null;
            var groupSuffix = !string.IsNullOrEmpty(groupName) ? $" · {groupName}" : "";
            var archiveSuffix = Model.Store.IsArchived(session.Id) ? $" · {L.T("已归档")}" : "";
            metaText.Text = L.F("{0:yyyy年M月d日 HH:mm} · 时长 {1} · {2} 句{3}",
                session.StartedAt.ToLocalTime(), durationLabel, session.Lines.Count, liveSuffix) + groupSuffix + archiveSuffix;
        }

        var isLive = session.Id == (Model.Store.LiveId ?? Model.LiveSessionId);
        if (deleteMeetingBtn != null) deleteMeetingBtn.Visibility = isLive ? ViewStates.Gone : ViewStates.Visible;
        if (linesActionBar != null) linesActionBar.Visibility = isLive ? ViewStates.Gone : ViewStates.Visible;
        if (resumeBtn != null) resumeBtn.Visibility = !isLive && !Model.IsListening ? ViewStates.Visible : ViewStates.Gone;
        if (insertLinesBtn != null) insertLinesBtn.Enabled = !isLive;
    }

    private void RenderSpeakers(Session session)
    {
        if (speakerScroll == null || speakerRow == null) return;
        var voices = SpeakerLabels.VoiceNumbers(session);
        if (voices.Count == 0 && session.SpeakerDisplay == null)
        {
            speakerScroll.Visibility = ViewStates.Gone;
            speakerRow.RemoveAllViews();
            return;
        }

        speakerScroll.Visibility = ViewStates.Visible;
        speakerRow.RemoveAllViews();
        var names = SpeakerLabels.Names(session);
        var displayMode = Model.SpeakerDisplayFor(session);
        var dp = Resources!.DisplayMetrics!.Density;
        var ordered = voices.OrderBy(kv => kv.Value).ToList();

        // Compact single-row summary pill (matches templatePicker below, zero horizontal clipping for 4+ speakers).
        var summaryPill = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Clickable = ordered.Count > 0,
            Focusable = ordered.Count > 0,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
            {
                RightMargin = (int)(8 * dp),
            },
        };
        summaryPill.SetGravity(GravityFlags.CenterVertical);
        summaryPill.SetMinimumHeight((int)(36 * dp));
        var pillBg = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
        pillBg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
        summaryPill.Background = pillBg;
        summaryPill.SetPadding((int)(10 * dp), (int)(6 * dp), (int)(10 * dp), (int)(6 * dp));

        // Overlapping mini speaker color avatars (up to 4 dots) with crisp white rings.
        if (ordered.Count > 0)
        {
            var dotsWrap = new LinearLayout(this)
            {
                Orientation = Orientation.Horizontal,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    RightMargin = (int)(8 * dp),
                },
            };
            dotsWrap.SetGravity(GravityFlags.CenterVertical);
            var dotCount = Math.Min(ordered.Count, 4);
            var dotSize = (int)(11 * dp);
            for (var i = 0; i < dotCount; i++)
            {
                var fgInt = AndroidTokenHelpers.SpeakerColor(this, ordered[i].Value);
                var dotBg = LiveNotesViewBuilder.MakeCircle(fgInt);
                dotBg.SetStroke((int)Math.Max(1, Math.Round(1.5f * dp)), new Color(ColorSurface));
                var dot = new View(this)
                {
                    Background = dotBg,
                    LayoutParameters = new LinearLayout.LayoutParams(dotSize, dotSize)
                    {
                        LeftMargin = i == 0 ? 0 : -(int)(3 * dp),
                    },
                };
                dotsWrap.AddView(dot);
            }
            summaryPill.AddView(dotsWrap);
        }

        string primaryLabel;
        string? secondaryPreview = null;
        if (ordered.Count == 0)
        {
            primaryLabel = L.T("发言人");
        }
        else if (ordered.Count <= 2)
        {
            primaryLabel = string.Join(" · ", ordered.Select(kv =>
            {
                var customName = names.TryGetValue(kv.Value, out var nm) ? nm : null;
                return SpeakerLabels.Format(kv.Value, customName, displayMode, num => L.F("发言人 {0}", num));
            }));
        }
        else
        {
            primaryLabel = L.F("发言人 · {0} 人", ordered.Count);
            var named = ordered
                .Select(kv => names.TryGetValue(kv.Value, out var nm) ? nm : null)
                .Where(nm => !string.IsNullOrWhiteSpace(nm))
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .Take(3)
                .ToList();
            if (named.Count > 0)
                secondaryPreview = string.Join("、", named);
        }

        var primaryTv = new TextView(this)
        {
            Text = primaryLabel,
            TextSize = 12.5f,
            Ellipsize = TextUtils.TruncateAt.End,
            LayoutParameters = secondaryPreview == null
                ? new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        primaryTv.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        primaryTv.SetTextColor(new Color(ColorInk));
        primaryTv.SetSingleLine(true);
        summaryPill.AddView(primaryTv);

        if (secondaryPreview != null)
        {
            var subTv = new TextView(this)
            {
                Text = $"  {secondaryPreview}",
                TextSize = 12f,
                Ellipsize = TextUtils.TruncateAt.End,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };
            subTv.SetTextColor(new Color(ColorMuted));
            subTv.SetSingleLine(true);
            summaryPill.AddView(subTv);
        }

        if (ordered.Count > 0)
        {
            var chevron = new TextView(this)
            {
                Text = "›",
                TextSize = 15f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = (int)(4 * dp),
                },
            };
            chevron.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_faint));
            summaryPill.AddView(chevron);

            summaryPill.Click += (_, _) =>
            {
                if (ordered.Count == 1)
                    ShowRenameSpeakerDialog(ordered[0].Key, ordered[0].Value);
                else
                    ShowSpeakersManagerDialog();
            };
        }

        speakerRow.AddView(summaryPill);

        // Pinned per-meeting speaker display override pill on the right (always visible, never pushed off-screen).
        var modeChip = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Clickable = true,
            Focusable = true,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        modeChip.SetGravity(GravityFlags.CenterVertical);
        modeChip.SetMinimumHeight((int)(36 * dp));
        var isOverride = session.SpeakerDisplay != null;
        var modeBg = LiveNotesViewBuilder.MakeRounded(isOverride ? ColorPrimarySoft : ColorGround, 10 * dp);
        modeBg.SetStroke((int)Math.Max(1, dp), new Color(isOverride ? ColorPrimaryStroke : ColorLine));
        modeChip.Background = modeBg;
        modeChip.SetPadding((int)(10 * dp), (int)(6 * dp), (int)(10 * dp), (int)(6 * dp));
        var modeText = new TextView(this)
        {
            Text = $"{SpeakerDisplayShortLabel(displayMode)} ▾",
            TextSize = 12f,
        };
        modeText.SetTypeface(isOverride ? Typeface.DefaultBold : null, isOverride ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        modeText.SetTextColor(new Color(isOverride ? ColorPrimary : ColorMuted));
        modeText.SetSingleLine(true);
        modeChip.AddView(modeText);
        modeChip.Click += (_, _) => ShowSpeakerDisplayPicker(session);
        speakerRow.AddView(modeChip);
    }

    private void ShowSpeakersManagerDialog()
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        if (!SpeakerLabels.VoiceNumbers(session).Any()) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowSpeakersManagerSheet(
            this, Model, session,
            (voice, number) => ShowRenameSpeakerDialog(voice, number, reopenManager: true));
    }

    private void DismissActiveOverlays()
    {
        activeDialog?.Dismiss();
        activeBottomSheet?.Dismiss();
    }

    private static string SpeakerDisplayShortLabel(SpeakerDisplayMode mode) => mode switch
    {
        SpeakerDisplayMode.NameWithNumber => L.T("姓名（编号）"),
        SpeakerDisplayMode.NumberOnly => L.T("仅编号（匿名）"),
        _ => L.T("仅姓名"),
    };

    private void ShowSpeakerDisplayPicker(Session session)
    {
        if (!IsAlive()) return;
        var options = new (SpeakerDisplayMode? Mode, string Label)[]
        {
            (null, L.F("跟随默认（{0}）", SpeakerDisplayShortLabel(Model.Settings.SpeakerDisplay))),
            (SpeakerDisplayMode.Name, L.T("仅姓名")),
            (SpeakerDisplayMode.NameWithNumber, L.T("姓名（编号）")),
            (SpeakerDisplayMode.NumberOnly, L.T("仅编号（匿名）")),
        };
        var checkedIndex = Math.Max(0, Array.FindIndex(options, o => o.Mode == session.SpeakerDisplay));
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowSingleChoiceSheet(
            this, L.T("发言人显示"), options.Select(o => o.Label).ToArray(), checkedIndex,
            idx =>
            {
                if (idx < 0 || idx >= options.Length) return;
                Model.Store.SetSpeakerDisplay(sessionId, options[idx].Mode);
                notesRenderKey = null;
                RefreshAll(allowSearchJump: false);
            });
    }

    private void RenderNotesToolsAndProgress(Session session)
    {
        var tpl = Model.TemplateFor(session);
        if (templateValue != null)
        {
            var name = tpl.BuiltIn ? L.T(tpl.Name) : tpl.Name;
            templateValue.Text = tpl.Id == Model.Settings.DefaultTemplateId
                ? L.F("{0}（默认）", name)
                : name;
        }

        var isThisBusy = IsNotesBusyForSession();
        if (generateBtn != null)
        {
            generateBtn.Text = isThisBusy
                ? L.T("整理中…")
                : session.Notes is { IsEmpty: false }
                    ? L.T("重新整理纪要")
                    : L.T("生成纪要");
            generateBtn.Enabled = !isThisBusy && session.Id != Model.LiveSessionId;
        }

        if (progressStrip != null && notesStatusText != null && notesProgress != null)
        {
            if (isThisBusy)
            {
                progressStrip.Visibility = ViewStates.Visible;
                notesProgress.Visibility = ViewStates.Visible;
                notesStatusText.Text = L.T("AI 正在通读整场会议…");
            }
            else
            {
                progressStrip.Visibility = ViewStates.Gone;
                if (waitingNotesResult)
                {
                    waitingNotesResult = false;
                    if (Model.Notes.LastFailedId == sessionId && !string.IsNullOrWhiteSpace(Model.Notes.LastError))
                    {
                        ShowToast(Model.Notes.LastError);
                    }
                    else
                    {
                        switch (Model.Notes.Status)
                        {
                            case NotesEngine.State.RateLimited:
                                ShowToast(L.T("请求太多，稍后再试"));
                                break;
                            case NotesEngine.State.InvalidKey:
                                ShowToast(L.T("AI 服务的 key 不可用"));
                                break;
                            case NotesEngine.State.NoKey:
                                ShowToast(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
                                break;
                            case NotesEngine.State.Failed:
                                ShowToast(L.T("纪要这次没刷新"));
                                break;
                        }
                    }
                }
            }
        }
    }

    private bool IsNotesBusyForSession() =>
        (Model.Notes.IsBusy || Model.Notes.Status == NotesEngine.State.Updating)
        && (Model.Notes.GeneratingId == sessionId
            || (sessionId == Model.LiveSessionId && Model.Notes.ShownId == sessionId));

    private void RenderNotes(Session session)
    {
        if (notesContainer == null) return;

        var names = SpeakerLabels.Names(session);
        var displayMode = Model.SpeakerDisplayFor(session);
        var tpl = Model.TemplateFor(session);
        var builtIn = tpl.BuiltIn;
        var isBusy = IsNotesBusyForSession();
        var notesRevision = Model.Store.GetNotesRevision(session.Id);
        var videos = string.Equals(cachedVideosSessionId, session.Id, StringComparison.Ordinal) && cachedVideos != null
            ? cachedVideos
            : [];
        var snapshotCount = session.Snapshots?.Count ?? 0;
        var snapshotsKey = snapshotCount > 0
            ? string.Join(";", session.Snapshots!.Select(s => $"{s.Id}:{s.FileName}:{s.Caption}"))
            : "";
        var key = string.Join("|",
            session.Id,
            L.Language,
            AndroidTheme.IsDark(this),
            Model.Ai.HasKey,
            Model.Ai.Usable,
            isBusy,
            glossaryRevision,
            tpl.Id,
            builtIn,
            displayMode,
            searchQuery,
            session.UserNotes ?? "",
            snapshotCount,
            snapshotsKey,
            videos.Length,
            string.Join(",", videos.Select(v => v.Name)),
            string.Join(",", names.OrderBy(n => n.Key).Select(n => $"{n.Key}={n.Value}")),
            notesRevision,
            session.Notes?.IsEmpty ?? true,
            session.Notes?.UpdatedAt?.Ticks ?? 0L);

        if (key == notesRenderKey)
        {
            if (!string.Equals(cachedVideosSessionId, session.Id, StringComparison.Ordinal))
                EnsureVideosLoadedAsync(session.Id);
            return;
        }
        notesRenderKey = key;
        notesRenderGeneration++;

        var emptyMsg = isBusy
            ? L.T("AI 正在通读整场会议…")
            : !Model.Ai.HasKey
                ? L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。完整的双语内容在「逐字稿」里。")
                : L.T("这场会议还没有纪要，点击「生成纪要」即可生成。");

        notesSearch = LiveNotesViewBuilder.PopulateCards(
            this,
            notesContainer,
            session.Notes,
            session.StartedAt,
            names,
            builtIn,
            emptyMsg,
            CreateTermLearnButton,
            searchQuery,
            displayMode);

        // Prepend personal scratchpad and meeting snapshots cards at the top of Notes pane.
        notesContainer.AddView(CreateUserNotesCard(session.UserNotes), 0);
        notesContainer.AddView(CreateSnapshotsCard(session), 1);
        int index = 2;
        foreach (var video in videos)
        {
            var button = new MaterialButton(this) { Text = L.T("播放视频") + " · " + video.Time };
            button.Click += (_, _) => ShowVideo(video);
            notesContainer.AddView(button, index++);
        }

        if (!string.Equals(cachedVideosSessionId, session.Id, StringComparison.Ordinal))
            EnsureVideosLoadedAsync(session.Id);
    }

    private void EnsureVideosLoadedAsync(string targetId)
    {
        if (string.Equals(cachedVideosSessionId, targetId, StringComparison.Ordinal)
            || string.Equals(videosLoadingSessionId, targetId, StringComparison.Ordinal))
        {
            return;
        }

        videosLoadingSessionId = targetId;
        var gen = ++videosLoadGeneration;
        _ = Task.Run(() =>
        {
            PocketMedia[] loaded;
            try { loaded = Model.Store.Videos(targetId); }
            catch { loaded = []; }
            Model.Ui(() =>
            {
                if (gen != videosLoadGeneration) return;
                videosLoadingSessionId = null;
                if (!IsAlive() || !string.Equals(sessionId, targetId, StringComparison.Ordinal)) return;
                var hadVideos = cachedVideos is { Length: > 0 };
                cachedVideosSessionId = targetId;
                cachedVideos = loaded;
                if (loaded.Length > 0 || hadVideos)
                {
                    notesRenderKey = null;
                    if (Model.Store.Snapshot(targetId) is { } latest)
                        RenderNotes(latest);
                }
            });
        });
    }

    private View CreateUserNotesCard(string? userNotes)
    {
        var dp = Resources!.DisplayMetrics!.Density;
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = (int)(12 * dp),
            },
            Radius = 14 * dp,
            CardElevation = 0,
            StrokeWidth = (int)Math.Max(1, dp),
            StrokeColor = ColorLine,
            Clickable = true,
            Focusable = true,
        };
        card.SetCardBackgroundColor(new Color(ColorSurface));

        var box = new LinearLayout(this)
        {
            Orientation = Android.Widget.Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        box.SetPadding((int)(16 * dp), (int)(12 * dp), (int)(16 * dp), (int)(12 * dp));

        var head = new LinearLayout(this) { Orientation = Android.Widget.Orientation.Horizontal };
        var title = new TextView(this)
        {
            Text = L.T("我的笔记"),
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetTextColor(new Color(ColorPrimary));
        var action = new TextView(this)
        {
            Text = string.IsNullOrWhiteSpace(userNotes) ? L.T("添加") : L.T("编辑"),
            TextSize = 12f,
        };
        action.SetTextColor(new Color(ColorPrimary));
        head.AddView(title);
        head.AddView(action);
        box.AddView(head);

        var body = new TextView(this)
        {
            Text = string.IsNullOrWhiteSpace(userNotes)
                ? L.T("记下你的重点或待确认问题，AI 整理纪要时会优先纳入。")
                : userNotes.Trim(),
            TextSize = 13.5f,
        };
        body.SetTextColor(new Color(string.IsNullOrWhiteSpace(userNotes) ? ColorSpeakerFallback : ColorInk));
        body.SetPadding(0, (int)(6 * dp), 0, 0);
        if (!string.IsNullOrWhiteSpace(userNotes))
        {
            var text = new SpannableString(userNotes.Trim());
            foreach (var mark in TimedNote.Positions(userNotes.Trim()))
                text.SetSpan(new PositionLink(() => Locate(mark.Seconds)), mark.Index, mark.Index + mark.Length,
                    SpanTypes.ExclusiveExclusive);
            body.TextFormatted = text;
            body.MovementMethod = Android.Text.Method.LinkMovementMethod.Instance;
        }
        box.AddView(body);

        card.AddView(box);
        card.Click += (_, _) => ShowUserNotesDialog();
        return card;
    }

    private sealed class PositionLink(Action jump) : Android.Text.Style.ClickableSpan
    {
        public override void OnClick(View widget) => jump();
    }

    private void Locate(double seconds)
    {
        DismissActiveOverlays();
        if (currentLineItems.Count > 0)
        {
            SelectTab(notes: false, byUser: true);
            var idx = Math.Max(0, currentLineItems.FindLastIndex(line => line.Seconds <= seconds));
            linesAdapter?.SetLocatedLine(currentLineItems[idx].Id);
            ScrollLinesToPosition(idx);
        }
        var offset = seconds - (Model.Store.Get(sessionId)?.AudioStart ?? 0);
        if (loadedAudioPath != null && offset >= 0 && offset * 1000 < probedAudioDurationMs)
        {
            audioFollowPausedByUser = false;
            PlayAudioFrom(offset);
        }
    }

    private void ShowVideo(PocketMedia video)
    {
        if (!IsAlive()) return;
        PauseAudioPlayback();
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowVideoSheet(this, video, Locate);
    }

    private View CreateSnapshotsCard(Session session)
    {
        var dp = Resources!.DisplayMetrics!.Density;
        var snaps = session.Snapshots ?? [];
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = (int)(12 * dp),
            },
            Radius = 14 * dp,
            CardElevation = 0,
            StrokeWidth = (int)Math.Max(1, dp),
            StrokeColor = ColorLine,
        };
        card.SetCardBackgroundColor(new Color(ColorSurface));

        var box = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        box.SetPadding((int)(16 * dp), (int)(12 * dp), (int)(16 * dp), (int)(12 * dp));

        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        var title = new TextView(this)
        {
            Text = snaps.Count > 0 ? $"{L.T("会议截图")}  ·  {L.F("{0} 张截图", snaps.Count)}" : L.T("会议截图"),
            TextSize = 12.5f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetTextColor(new Color(ColorPrimary));

        var addBtn = new TextView(this)
        {
            Text = $"＋ {L.T("添加")}",
            TextSize = 12f,
            Clickable = true,
            Focusable = true,
        };
        addBtn.SetTypeface(null, TypefaceStyle.Bold);
        addBtn.SetTextColor(new Color(ColorPrimary));
        addBtn.SetPadding((int)(8 * dp), (int)(2 * dp), 0, (int)(2 * dp));
        addBtn.Click += (_, _) => PickSnapshotImage();

        head.AddView(title);
        head.AddView(addBtn);
        box.AddView(head);

        if (snaps.Count == 0)
        {
            var hint = new TextView(this)
            {
                Text = L.T("截取会议画面（PPT / 流程图），可选 AI 识图融合进纪要"),
                TextSize = 12.5f,
                Clickable = true,
                Focusable = true,
            };
            hint.SetTextColor(new Color(ColorSpeakerFallback));
            hint.SetPadding(0, (int)(6 * dp), 0, 0);
            hint.Click += (_, _) => PickSnapshotImage();
            box.AddView(hint);
        }
        else
        {
            var scroll = new HorizontalScrollView(this)
            {
                HorizontalScrollBarEnabled = false,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    TopMargin = (int)(10 * dp),
                },
            };
            var strip = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            var folder = System.IO.Path.Combine(Model.Store.SessionFolder(session.Id), "snapshots");

            foreach (var snap in snaps.OrderBy(x => x.T))
            {
                var captured = snap;
                var tile = new FrameLayout(this)
                {
                    Clickable = true,
                    Focusable = true,
                    LayoutParameters = new LinearLayout.LayoutParams((int)(120 * dp), (int)(86 * dp))
                    {
                        RightMargin = (int)(8 * dp),
                    },
                };
                tile.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
                tile.ClipToOutline = true;

                var img = new ImageView(this)
                {
                    LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
                };
                img.SetScaleType(ImageView.ScaleType.CenterCrop);
                var filePath = System.IO.Path.Combine(folder, snap.FileName);
                LoadSnapshotBitmapAsync(img, filePath, (int)(240 * dp), expectedNotesGeneration: notesRenderGeneration);
                tile.AddView(img);

                var badgeRow = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal,
                    LayoutParameters = new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.Start)
                    {
                        LeftMargin = (int)(5 * dp),
                        BottomMargin = (int)(5 * dp),
                    },
                };
                var timeBadge = new TextView(this)
                {
                    Text = TranscriptExport.Clock(snap.T),
                    TextSize = 10f,
                };
                timeBadge.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_on_primary));
                timeBadge.SetPadding((int)(5 * dp), (int)(1 * dp), (int)(5 * dp), (int)(1 * dp));
                timeBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(this, Resource.Color.flora_time_badge_bg), 6 * dp);
                badgeRow.AddView(timeBadge);

                if (!string.IsNullOrWhiteSpace(snap.Caption))
                {
                    var aiBadge = new TextView(this)
                    {
                        Text = "AI",
                        TextSize = 9.5f,
                        LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                        {
                            LeftMargin = (int)(4 * dp),
                        },
                    };
                    aiBadge.SetTypeface(null, TypefaceStyle.Bold);
                    aiBadge.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_on_primary));
                    aiBadge.SetPadding((int)(5 * dp), (int)(1 * dp), (int)(5 * dp), (int)(1 * dp));
                    aiBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(this, Resource.Color.flora_on_air_btn_bg), 6 * dp);
                    badgeRow.AddView(aiBadge);
                }

                tile.AddView(badgeRow);
                tile.Click += (_, _) => ShowSnapshotDetailDialog(session, captured);
                strip.AddView(tile);
            }

            scroll.AddView(strip);
            box.AddView(scroll);
        }

        card.AddView(box);
        return card;
    }

    private void PickSnapshotImage()
    {
        if (IsFinishing || IsDestroyed || snapshotPickerLauncher == null) return;
        try
        {
            snapshotPickerLauncher.Launch("image/*");
        }
        catch
        {
            ShowToast(L.T("无法打开相册"));
        }
    }

    private void HandleSnapshotPicked(Uri? uri)
    {
        if (uri == null || IsFinishing || IsDestroyed) return;
        var ctx = ApplicationContext ?? this;
        var snap = Model.Store.Snapshot(sessionId);
        var mark = Model.Meeting?.CapturePosition();
        double t;
        if (mark is { } live && live.Id == sessionId)
        {
            t = live.Seconds;
        }
        else if (audioPlayer != null && audioPlayerPrepared)
        {
            try
            {
                t = (CurrentSegmentStartMs() + audioPlayer.CurrentPosition) / 1000d + (snap?.AudioStart ?? 0);
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: snapshot position failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
                UpdateAudioBarUi();
                t = snap?.Lines.LastOrDefault()?.T ?? 0;
            }
        }
        else
        {
            t = snap?.Lines.LastOrDefault()?.T ?? 0;
        }
        _ = Task.Run(() =>
        {
            var bytes = AndroidAppModel.CompressUriToJpeg(ctx, uri);
            if (bytes is not { Length: > 0 })
            {
                Model.Ui(() => ShowToast(L.T("无法打开相册")));
                return;
            }
            Model.AttachSnapshot(sessionId, t, bytes, ".jpg");
            Model.Ui(() =>
            {
                if (!IsAlive()) return;
                notesRenderKey = null;
                RefreshAll(allowSearchJump: false);
            });
        });
    }

    private void ShowSnapshotDetailDialog(Session session, MeetingSnapshot snap)
    {
        if (!IsAlive()) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowSnapshotPreviewSheet(
            this, Model, session, snap,
            (img, path, maxDim) => LoadSnapshotBitmapAsync(img, path, maxDim, expectedNotesGeneration: null),
            Locate,
            caption =>
            {
                Model.Store.SetSnapshotCaption(session.Id, snap.Id, caption);
                notesRenderKey = null;
                RefreshAll(allowSearchJump: false);
            },
            () =>
            {
                Model.Store.RemoveSnapshot(session.Id, snap.Id);
                notesRenderKey = null;
                RefreshAll(allowSearchJump: false);
            },
            ShowToast,
            IsAlive);
    }

    private void LoadSnapshotBitmapAsync(ImageView img, string filePath, int maxDim, int? expectedNotesGeneration)
    {
        var requestTag = $"{filePath}|{maxDim}|{expectedNotesGeneration ?? -1}";
        img.Tag = new Java.Lang.String(requestTag);
        _ = Task.Run<Bitmap?>(() =>
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return null;
                var cacheKey = $"{filePath}|{maxDim}|{info.LastWriteTimeUtc.Ticks}";
                if (SnapshotBitmapCache.TryGet(cacheKey, out var cached) && cached != null)
                    return cached;

                var decoded = AndroidAppModel.DecodeSampledBitmap(filePath, maxDim);
                if (decoded != null)
                    SnapshotBitmapCache.Put(cacheKey, decoded);
                return decoded;
            }
            catch
            {
                return null;
            }
        }).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                _ = t.Exception;
                return;
            }
            var bmp = t.IsCompletedSuccessfully ? t.Result : null;
            if (bmp == null) return;
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed) return;
                if (expectedNotesGeneration is { } gen && gen != notesRenderGeneration) return;
                if (!string.Equals(img.Tag?.ToString(), requestTag, StringComparison.Ordinal)) return;
                if (bmp.IsRecycled) return;
                img.SetImageBitmap(bmp);
            });
        }, TaskScheduler.Default);
    }

    private void ShowUserNotesDialog()
    {
        if (!IsAlive()) return;
        var snap = Model.Store.Snapshot(sessionId);
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowUserNotesSheet(this, snap?.UserNotes, text =>
        {
            Model.Store.SetUserNotes(sessionId, text);
            notesRenderKey = null;
            RefreshAll(allowSearchJump: false);
        });
    }

    private void OnDetailStarClicked(DetailLineItem item)
    {
        Model.Store.ToggleLineStar(sessionId, item.Id);
        RefreshAll(allowSearchJump: false);
    }

    private void OnDetailPlayClicked(DetailLineItem item)
    {
        if (!item.CanReplay) return;
        audioFollowPausedByUser = false;
        audioPlaybackCompleted = false;
        PlayAudioFrom(item.Seconds - (Model.Store.Get(sessionId)?.AudioStart ?? 0));
    }

    private void SetAudioBarVisible(bool visible)
    {
        if (audioBar == null || audioDivider == null) return;
        var next = visible ? ViewStates.Visible : ViewStates.Gone;
        var changed = audioBar.Visibility != next || audioDivider.Visibility != next;
        audioBar.Visibility = next;
        audioDivider.Visibility = next;
        if (changed) insetsListener?.Reapply();
    }

    private void RefreshAudioBar(bool updateUi = true)
    {
        if (audioBar == null || audioDivider == null) return;
        var isLive = Model.Store.LiveId == sessionId;
        if (isLive)
        {
            lastAudioWasLive = true;
            audioProbeSessionId = null;
            audioProbeGeneration++;
            SetAudioBarVisible(false);
            ReleaseAudioPlayer();
            return;
        }

        if (lastAudioWasLive)
        {
            lastAudioWasLive = false;
            audioProbeSessionId = null;
        }

        if (string.Equals(audioProbeSessionId, sessionId, StringComparison.Ordinal))
        {
            var hasLoaded = !string.IsNullOrEmpty(loadedAudioPath);
            SetAudioBarVisible(hasLoaded);
            if (updateUi) UpdateAudioBarUi();
            return;
        }

        audioProbeSessionId = sessionId;
        if (TryGetCachedAudioProbe(sessionId, out var cached))
        {
            var hasCached = cached.Paths.Length > 0;
            SetAudioBarVisible(hasCached);
            if (!hasCached)
                ReleaseAudioPlayer();
            else
                SetAudioPlaylistState(cached.Paths, cached.SegmentDurationsMs, cached.TotalDurationMs);
            if (updateUi) UpdateAudioBarUi();
        }
        else
        {
            var hasCurrent = !string.IsNullOrEmpty(loadedAudioPath);
            SetAudioBarVisible(hasCurrent);
        }

        var probeGen = ++audioProbeGeneration;
        var targetSessionId = sessionId;
        string folder;
        try { folder = Model.Store.SessionFolder(targetSessionId); }
        catch { return; }

        _ = Task.Run(() =>
        {
            var paths = AudioArchive.FindAudioFiles(folder).ToArray();
            if (paths.Length == 0)
                return new AudioProbeCacheEntry([], [], 0, "");

            var sigBuilder = new StringBuilder();
            foreach (var p in paths)
            {
                var info = new FileInfo(p);
                sigBuilder.Append(p).Append('|')
                    .Append(info.Exists ? info.Length : 0L).Append('|')
                    .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0L).Append(';');
            }
            var signature = sigBuilder.ToString();
            if (TryGetCachedAudioProbe(targetSessionId, out var existing)
                && string.Equals(existing.Signature, signature, StringComparison.Ordinal)
                && existing.TotalDurationMs > 0)
            {
                return existing;
            }

            var durations = new int[paths.Length];
            var totalMs = 0;
            for (var i = 0; i < paths.Length; i++)
            {
                durations[i] = ProbeLocalAudioDurationMs(paths[i]);
                totalMs += durations[i];
            }
            return new AudioProbeCacheEntry(paths, durations, totalMs, signature);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted)
            {
                _ = t.Exception;
                return;
            }
            if (!t.IsCompletedSuccessfully) return;
            var entry = t.Result;
            SetCachedAudioProbe(targetSessionId, entry);
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || probeGen != audioProbeGeneration || !string.Equals(targetSessionId, sessionId, StringComparison.Ordinal))
                    return;
                if (Model.Store.LiveId == sessionId)
                    return;
                pendingAudioProbeEntry = entry;
                ApplyAudioProbeResult(entry.Path, entry.TotalDurationMs);
            });
        }, TaskScheduler.Default);
    }

    private void SetAudioPlaylistState(string[] paths, int[] durationsMs, int totalDurationMs)
    {
        if (!loadedAudioPaths.SequenceEqual(paths, StringComparer.Ordinal)) { ReleaseAudioPlayer(); loadedAudioPaths = paths; loadedAudioPath = paths.Length > 0 ? paths[0] : null; activeSegmentIndex = 0; }
        segmentDurationsMs = durationsMs;
        segmentStartsMs = new int[durationsMs.Length];
        var acc = 0;
        for (var i = 0; i < durationsMs.Length; i++) { segmentStartsMs[i] = acc; acc += Math.Max(0, durationsMs[i]); }
        if (totalDurationMs > 0 || probedAudioDurationMs <= 0) probedAudioDurationMs = totalDurationMs;
    }

    private void ApplyAudioProbeResult(string? path, int durationMs)
    {
        var probeEntry = pendingAudioProbeEntry;
        pendingAudioProbeEntry = null;
        if (audioBar == null || audioDivider == null) return;
        var hadAudio = !string.IsNullOrEmpty(loadedAudioPath);
        var hasAudio = !string.IsNullOrEmpty(path);
        SetAudioBarVisible(hasAudio);

        if (!hasAudio) ReleaseAudioPlayer();
        else if (probeEntry != null && probeEntry.Paths.Length > 0) SetAudioPlaylistState(probeEntry.Paths, probeEntry.SegmentDurationsMs, probeEntry.TotalDurationMs);
        else
        {
            if (!string.Equals(loadedAudioPath, path, StringComparison.Ordinal)) { ReleaseAudioPlayer(); loadedAudioPath = path; if (loadedAudioPaths.Length == 0) loadedAudioPaths = [path!]; }
            if (durationMs > 0 || probedAudioDurationMs <= 0) probedAudioDurationMs = durationMs;
        }

        if (hadAudio != hasAudio && isStarted && Model.Store.Snapshot(sessionId) is { } session)
        {
            var items = BuildLineItems(session);
            currentLineItems = items;
            linesAdapter?.Submit(items);
            if (linesEmptyText != null)
                linesEmptyText.Visibility = items.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
            if (!string.IsNullOrEmpty(searchQuery))
                RebuildSearchMatches(jumpToActive: false);
        }

        UpdateAudioBarUi();
    }

    private static bool TryGetCachedAudioProbe(string id, out AudioProbeCacheEntry entry)
    {
        lock (AudioProbeCacheLock)
        {
            if (AudioProbeCache.TryGetValue(id, out var item))
            {
                AudioProbeCacheOrder.Remove(item.Node);
                AudioProbeCacheOrder.AddFirst(item.Node);
                entry = item.Entry;
                return true;
            }
            entry = null!;
            return false;
        }
    }

    private static void SetCachedAudioProbe(string id, AudioProbeCacheEntry entry)
    {
        lock (AudioProbeCacheLock)
        {
            if (AudioProbeCache.TryGetValue(id, out var existing))
            {
                AudioProbeCacheOrder.Remove(existing.Node);
                AudioProbeCacheOrder.AddFirst(existing.Node);
                AudioProbeCache[id] = (entry, existing.Node);
                return;
            }

            var node = AudioProbeCacheOrder.AddFirst(id);
            AudioProbeCache[id] = (entry, node);
            while (AudioProbeCache.Count > MaxAudioProbeCacheEntries && AudioProbeCacheOrder.Last is { } oldest)
            {
                AudioProbeCacheOrder.RemoveLast();
                AudioProbeCache.Remove(oldest.Value);
            }
        }
    }

    private static void InvalidateCachedAudioProbe(string id)
    {
        lock (AudioProbeCacheLock)
        {
            if (AudioProbeCache.Remove(id, out var existing))
                AudioProbeCacheOrder.Remove(existing.Node);
        }
    }

    /// Reads the duration of a local `.wav` (fast header probe) or `.m4a` file without
    /// instantiating MediaPlayer so the replay bar shows the real total duration immediately.
    private static int ProbeLocalAudioDurationMs(string path)
    {
        try
        {
            if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 44)
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    Span<byte> hdr = stackalloc byte[44];
                    if (fs.Read(hdr) == 44)
                    {
                        var byteRate = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr[28..32]);
                        var dataSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr[40..44]);
                        var effectiveData = dataSize > 0 && dataSize <= info.Length - 44 ? (long)dataSize : info.Length - 44;
                        if (byteRate > 0 && effectiveData > 0)
                            return (int)Math.Min(int.MaxValue, effectiveData * 1000L / byteRate);
                    }
                }
            }

            using var retriever = new MediaMetadataRetriever();
            retriever.SetDataSource(path);
            var raw = retriever.ExtractMetadata(MetadataKey.Duration);
            return int.TryParse(raw, out var ms) && ms > 0 ? ms : 0;
        }
        catch
        {
            return 0;
        }
    }

    private int CurrentSegmentStartMs() =>
        activeSegmentIndex >= 0 && activeSegmentIndex < segmentStartsMs.Length ? segmentStartsMs[activeSegmentIndex] : 0;

    private int TotalAudioDurationMs()
    {
        if (segmentDurationsMs.Length > 1) return probedAudioDurationMs;
        if (audioPlayer != null && audioPlayerPrepared)
        {
            try { if (audioPlayer.Duration > 0) return audioPlayer.Duration; }
            catch { }
        }
        return probedAudioDurationMs;
    }

    private (int SegmentIndex, int LocalMs) MapGlobalMsToSegment(int globalMs)
    {
        var dur = Math.Max(0, TotalAudioDurationMs());
        var clamped = Math.Clamp(globalMs, 0, dur);
        if (segmentStartsMs.Length <= 1) return (0, clamped);
        var idx = 0;
        for (var i = 1; i < segmentStartsMs.Length; i++)
        {
            if (segmentStartsMs[i] <= clamped) idx = i;
            else break;
        }
        return (idx, Math.Max(0, clamped - segmentStartsMs[idx]));
    }

    private (int SegmentIndex, int? LocalSeekMs) ResolvePrepareTarget(int? seekMsWhenReady, int? targetSegmentIndex)
    {
        if (targetSegmentIndex is { } explicitIdx)
            return (Math.Clamp(explicitIdx, 0, Math.Max(0, loadedAudioPaths.Length - 1)), seekMsWhenReady);
        if (seekMsWhenReady is { } globalMs && segmentStartsMs.Length > 1)
        {
            var mapped = MapGlobalMsToSegment(globalMs);
            return (mapped.SegmentIndex, mapped.LocalMs);
        }
        return (Math.Clamp(activeSegmentIndex, 0, Math.Max(0, loadedAudioPaths.Length - 1)), seekMsWhenReady);
    }

    private void StartPrepareAudioPlayer(bool playWhenReady, int? seekMsWhenReady, int? targetSegmentIndex = null)
    {
        if (IsFinishing || IsDestroyed) return;
        if (loadedAudioPaths.Length == 0 && string.IsNullOrEmpty(loadedAudioPath)) return;

        var (segIdx, localSeekMs) = ResolvePrepareTarget(seekMsWhenReady, targetSegmentIndex);
        var path = loadedAudioPaths.Length > 0 ? loadedAudioPaths[segIdx] : loadedAudioPath;
        if (string.IsNullOrEmpty(path)) return;

        ReleaseAudioPlayer(clearLoadedPath: false);
        activeSegmentIndex = segIdx;

        var gen = ++audioPlayerGeneration;
        audioPlayerPrepared = false;
        audioPlayerPreparing = true;
        pendingPlayAfterPrepare = playWhenReady;
        pendingSeekMsAfterPrepare = localSeekMs;

        MediaPlayer? mp = null;
        try
        {
            mp = new MediaPlayer();
            mp.SetDataSource(path);
            WireMediaPlayerHandlers(mp, gen);
            audioPlayer = mp;
            mp.PrepareAsync();
            UpdateAudioBarUi();
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: prepare failed ({ex.GetType().Name})");
            if (ReferenceEquals(audioPlayer, mp))
                audioPlayer = null;
            SafeDisposePlayer(mp);
            audioPlayerPreparing = false;
            audioPlayerPrepared = false;
            pendingPlayAfterPrepare = false;
            pendingSeekMsAfterPrepare = null;
            UpdateAudioBarUi();
        }
    }

    private void WireMediaPlayerHandlers(MediaPlayer mp, int gen)
    {
        mp.Prepared += (_, _) =>
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || gen != audioPlayerGeneration || !ReferenceEquals(audioPlayer, mp))
                    return;

                audioPlayerPreparing = false;
                audioPlayerPrepared = true;
                var wantPlay = pendingPlayAfterPrepare;
                var wantSeek = pendingSeekMsAfterPrepare;
                pendingPlayAfterPrepare = false;
                pendingSeekMsAfterPrepare = null;

                int? seekTargetGlobalMs = null;
                try
                {
                    if (segmentDurationsMs.Length <= 1 && mp.Duration > 0)
                        probedAudioDurationMs = mp.Duration;
                    if (wantSeek is { } ms)
                    {
                        var clamped = (int)Math.Clamp(ms, 0, Math.Max(0, mp.Duration - 200));
                        SeekPlayerTo(mp, clamped);
                        seekTargetGlobalMs = CurrentSegmentStartMs() + clamped;
                    }
                    audioPlaybackCompleted = false;
                    if (wantPlay && isStarted)
                    {
                        mp.Start();
                        audioPlayerEverStarted = true;
                        ApplyAudioPlaybackRate(mp);
                        StartAudioTicker();
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"audio: start after prepare failed ({ex.GetType().Name})");
                    ReleaseAudioPlayer(clearLoadedPath: false);
                }
                UpdateAudioBarUi(overridePosMs: seekTargetGlobalMs);
            });
        };
        mp.SeekComplete += (_, _) =>
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || gen != audioPlayerGeneration || !ReferenceEquals(audioPlayer, mp))
                    return;
                if (completedSeekSeq < pendingSeekSeq)
                    completedSeekSeq++;
                var reachedTarget = false;
                if (pendingSeekUiMs is { } expectedGlobalMs)
                {
                    try { reachedTarget = Math.Abs((CurrentSegmentStartMs() + mp.CurrentPosition) - expectedGlobalMs) <= 600; }
                    catch { reachedTarget = true; }
                }
                if (completedSeekSeq >= pendingSeekSeq || reachedTarget)
                {
                    completedSeekSeq = pendingSeekSeq;
                    pendingSeekUiMs = null;
                }
                UpdateAudioBarUi();
            });
        };
        mp.Completion += (_, _) =>
        {
            RunOnUiThread(() =>
            {
                if (IsFinishing || IsDestroyed || gen != audioPlayerGeneration || !ReferenceEquals(audioPlayer, mp))
                    return;
                if (activeSegmentIndex + 1 < loadedAudioPaths.Length)
                {
                    StartPrepareAudioPlayer(playWhenReady: true, seekMsWhenReady: 0, targetSegmentIndex: activeSegmentIndex + 1);
                    return;
                }
                StopAudioTicker();
                completedSeekSeq = pendingSeekSeq;
                pendingSeekUiMs = null;
                audioPlaybackCompleted = true;
                linesAdapter?.SetActivePlayingLine(null);
                UpdateAudioBarUi();
            });
        };
        mp.Error += (_, args) =>
        {
            args.Handled = true;
            if (ReferenceEquals(audioPlayer, mp))
                audioPlayerPrepared = false;
            RunOnUiThread(() =>
            {
                if (gen != audioPlayerGeneration || !ReferenceEquals(audioPlayer, mp))
                    return;
                Log.Debug($"audio: playback error ({args.What}/{args.Extra})");
                ReleaseAudioPlayer(clearLoadedPath: false);
                UpdateAudioBarUi();
            });
        };
    }

    private static string FormatPlaybackRate(float rate) =>
        Math.Abs(rate - MathF.Round(rate)) < 0.001f
            ? $"{(int)MathF.Round(rate)}x"
            : $"{rate.ToString("0.##", CultureInfo.InvariantCulture)}x";

    private void CycleAudioPlaybackRate()
    {
        var idx = Array.FindIndex(AudioPlaybackRates, r => Math.Abs(r - audioPlaybackRate) < 0.01f);
        audioPlaybackRate = AudioPlaybackRates[(idx + 1) % AudioPlaybackRates.Length];
        if (audioPlayer != null && audioPlayerPrepared && !audioPlaybackCompleted)
        {
            ApplyAudioPlaybackRate(audioPlayer);
        }
        UpdateAudioBarUi();
    }

    private void ApplyAudioPlaybackRate(MediaPlayer mp)
    {
        try
        {
            // Never call setPlaybackParams while Prepared (!playing), Paused, or PlaybackCompleted:
            // Android MediaPlayer.setPlaybackParams(speed > 0) can silently start playback.
            if (!mp.IsPlaying || audioPlaybackCompleted) return;
            var playbackParams = mp.PlaybackParams ?? new PlaybackParams();
            mp.PlaybackParams = playbackParams.SetSpeed(audioPlaybackRate) ?? playbackParams;
            appliedPlaybackRate = audioPlaybackRate;
        }
        catch (Exception ex)
        {
            Log.Debug($"audio: playback rate failed ({ex.GetType().Name})");
            audioPlaybackRate = appliedPlaybackRate;
        }
    }

    private void SeekPlayerTo(MediaPlayer mp, int targetMs)
    {
        pendingSeekSeq++;
        pendingSeekUiMs = CurrentSegmentStartMs() + targetMs;
        pendingSeekUiSetAtMs = SystemClock.UptimeMillis();
        mp.SeekTo(targetMs);
    }

    private void SeekToGlobalMs(int targetGlobalMs, bool playWhenReadyIfUnprepared)
    {
        var totalDur = TotalAudioDurationMs();
        var clampedGlobal = (int)Math.Clamp(targetGlobalMs, 0, Math.Max(0, totalDur));
        var (targetIdx, localMs) = MapGlobalMsToSegment(clampedGlobal);

        if (audioPlayer != null && audioPlayerPrepared && targetIdx == activeSegmentIndex)
        {
            int? seekTargetGlobalMs = null;
            try
            {
                var segDur = audioPlayer.Duration;
                if (segDur > 0)
                {
                    var clampedLocal = (int)Math.Clamp(localMs, 0, Math.Max(0, segDur - 200));
                    SeekPlayerTo(audioPlayer, clampedLocal);
                    seekTargetGlobalMs = CurrentSegmentStartMs() + clampedLocal;
                    SyncPlayingLineHighlight(seekTargetGlobalMs.Value, allowAutoScroll: true);
                }
                if (playWhenReadyIfUnprepared && !audioPlayer.IsPlaying)
                {
                    audioPlayer.Start();
                    audioPlayerEverStarted = true;
                    ApplyAudioPlaybackRate(audioPlayer);
                    StartAudioTicker();
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: seek failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
            }
            UpdateAudioBarUi(overridePosMs: seekTargetGlobalMs);
            return;
        }

        if (audioPlayerPreparing && targetIdx == activeSegmentIndex)
        {
            pendingSeekMsAfterPrepare = localMs;
            if (playWhenReadyIfUnprepared) pendingPlayAfterPrepare = true;
            UpdateAudioBarUi();
            return;
        }

        var wantPlay = playWhenReadyIfUnprepared || (audioPlayer != null && audioPlayerPrepared && audioPlayer.IsPlaying);
        StartPrepareAudioPlayer(playWhenReady: wantPlay, seekMsWhenReady: localMs, targetSegmentIndex: targetIdx);
    }

    private void SeekAudioByDeltaMs(int deltaMs)
    {
        audioPlaybackCompleted = false;
        var totalDur = TotalAudioDurationMs();
        if (audioPlayer != null && audioPlayerPrepared)
        {
            var baseGlobal = GetPendingSeekUiMsOrNull() ?? (CurrentSegmentStartMs() + Math.Max(0, audioPlayer.CurrentPosition));
            var targetGlobalMs = (int)Math.Clamp((long)baseGlobal + deltaMs, 0L, Math.Max(0, totalDur));
            var (targetIdx, localMs) = MapGlobalMsToSegment(targetGlobalMs);
            if (targetIdx == activeSegmentIndex)
            {
                int? seekTargetGlobalMs = null;
                try
                {
                    var dur = audioPlayer.Duration;
                    if (dur > 0)
                    {
                        var targetMs = (int)Math.Clamp((long)localMs, 0L, dur);
                        SeekPlayerTo(audioPlayer, targetMs);
                        if (segmentDurationsMs.Length <= 1) probedAudioDurationMs = dur;
                        seekTargetGlobalMs = CurrentSegmentStartMs() + targetMs;
                        SyncPlayingLineHighlight(seekTargetGlobalMs.Value, allowAutoScroll: true);
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug($"audio: delta seek failed ({ex.GetType().Name})");
                    ReleaseAudioPlayer(clearLoadedPath: false);
                }
                UpdateAudioBarUi(overridePosMs: seekTargetGlobalMs);
                return;
            }
            SeekToGlobalMs(targetGlobalMs, playWhenReadyIfUnprepared: false);
            return;
        }

        if (totalDur > 0)
        {
            var pendingGlobal = CurrentSegmentStartMs() + (pendingSeekMsAfterPrepare ?? 0);
            SeekToGlobalMs((int)Math.Clamp((long)pendingGlobal + deltaMs, 0L, totalDur), playWhenReadyIfUnprepared: false);
        }
    }

    private int? GetPendingSeekUiMsOrNull()
    {
        if (pendingSeekUiMs is not { } ms) return null;
        if (SystemClock.UptimeMillis() - pendingSeekUiSetAtMs > 600)
        {
            completedSeekSeq = pendingSeekSeq;
            pendingSeekUiMs = null;
            return null;
        }
        return ms;
    }

    private void ToggleAudioPlayback()
    {
        if (audioPlayer != null && audioPlayerPrepared)
        {
            try
            {
                if (audioPlayer.IsPlaying)
                {
                    audioPlayer.Pause();
                    StopAudioTicker();
                }
                else
                {
                    audioFollowPausedByUser = false;
                    if (audioPlaybackCompleted && loadedAudioPaths.Length > 1 && activeSegmentIndex != 0)
                    {
                        audioPlaybackCompleted = false;
                        StartPrepareAudioPlayer(playWhenReady: true, seekMsWhenReady: 0, targetSegmentIndex: 0);
                        return;
                    }
                    audioPlaybackCompleted = false;
                    audioPlayer.Start();
                    audioPlayerEverStarted = true;
                    ApplyAudioPlaybackRate(audioPlayer);
                    StartAudioTicker();
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: toggle failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
            }
            UpdateAudioBarUi();
            return;
        }

        if (audioPlayerPreparing)
        {
            pendingPlayAfterPrepare = !pendingPlayAfterPrepare;
            if (pendingPlayAfterPrepare) audioFollowPausedByUser = false;
            UpdateAudioBarUi();
            return;
        }

        if (!string.IsNullOrEmpty(loadedAudioPath))
        {
            audioFollowPausedByUser = false;
            StartPrepareAudioPlayer(playWhenReady: true, seekMsWhenReady: null);
        }
    }

    private void PlayAudioFrom(double seconds)
    {
        audioFollowPausedByUser = false;
        audioPlaybackCompleted = false;
        var targetGlobalMs = (int)Math.Max(0, seconds * 1000.0);
        if (loadedAudioPaths.Length == 0 && string.IsNullOrEmpty(loadedAudioPath)) return;
        var (targetIdx, localMs) = MapGlobalMsToSegment(targetGlobalMs);
        if (audioPlayer != null && audioPlayerPrepared && targetIdx == activeSegmentIndex)
        {
            int? seekTargetGlobalMs = null;
            try
            {
                var clamped = (int)Math.Clamp(localMs, 0, Math.Max(0, audioPlayer.Duration - 200));
                SeekPlayerTo(audioPlayer, clamped);
                seekTargetGlobalMs = CurrentSegmentStartMs() + clamped;
                if (!audioPlayer.IsPlaying)
                {
                    audioPlayer.Start();
                    audioPlayerEverStarted = true;
                    ApplyAudioPlaybackRate(audioPlayer);
                }
                StartAudioTicker();
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: seek failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
            }
            UpdateAudioBarUi(overridePosMs: seekTargetGlobalMs);
            return;
        }
        SeekToGlobalMs(targetGlobalMs, playWhenReadyIfUnprepared: true);
    }

    private void PauseAudioPlayback()
    {
        pendingPlayAfterPrepare = false;
        StopAudioTicker();
        if (audioPlayer != null && audioPlayerPrepared)
        {
            try
            {
                if (audioPlayer.IsPlaying) audioPlayer.Pause();
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: pause failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
            }
        }
        UpdateAudioBarUi();
    }

    private void ReleaseAudioPlayer() => ReleaseAudioPlayer(clearLoadedPath: true);

    private void ReleaseAudioPlayer(bool clearLoadedPath)
    {
        audioPlayerGeneration++;
        audioPlayerPrepared = false;
        audioPlayerPreparing = false;
        audioPlayerEverStarted = false;
        audioPlaybackCompleted = false;
        appliedPlaybackRate = 1.0f;
        pendingPlayAfterPrepare = false;
        pendingSeekMsAfterPrepare = null;
        pendingSeekSeq++;
        completedSeekSeq = pendingSeekSeq;
        pendingSeekUiMs = null;
        StopAudioTicker();
        var mp = audioPlayer;
        audioPlayer = null;
        SafeDisposePlayer(mp);
        if (clearLoadedPath)
        {
            loadedAudioPath = null;
            loadedAudioPaths = [];
            segmentDurationsMs = [];
            segmentStartsMs = [];
            activeSegmentIndex = 0;
            probedAudioDurationMs = 0;
            linesAdapter?.SetActivePlayingLine(null);
        }
    }

    private static void SafeDisposePlayer(MediaPlayer? mp)
    {
        if (mp == null) return;
        try { mp.Reset(); } catch { }
        try { mp.Release(); } catch { }
        try { mp.Dispose(); } catch { }
    }

    private void StartAudioTicker()
    {
        StopAudioTicker();
        audioTickRunnable = new Java.Lang.Runnable(() =>
        {
            var isPlaying = false;
            if (IsAlive() && audioPlayer != null && audioPlayerPrepared)
            {
                try
                {
                    isPlaying = audioPlayer.IsPlaying;
                }
                catch (Exception ex)
                {
                    Log.Debug($"audio: ticker read failed ({ex.GetType().Name})");
                    ReleaseAudioPlayer(clearLoadedPath: false);
                }
            }
            if (!IsAlive() || !isPlaying)
            {
                UpdateAudioBarUi();
                return;
            }
            UpdateAudioBarUi();
            if (audioTickRunnable != null) audioHandler.PostDelayed(audioTickRunnable, 250);
        });
        audioHandler.PostDelayed(audioTickRunnable, 250);
    }

    private void StopAudioTicker()
    {
        if (audioTickRunnable != null)
        {
            audioHandler.RemoveCallbacks(audioTickRunnable);
            audioTickRunnable = null;
        }
    }

    private void UpdateAudioBarUi(int? overridePosMs = null)
    {
        if (audioPlayBtn == null || audioSeekBar == null || audioTimeText == null) return;

        var playing = audioPlayerPreparing && pendingPlayAfterPrepare;
        var dur = 0;
        var pos = 0;
        var hasPlayerStats = false;

        if (audioPlayer != null && audioPlayerPrepared)
        {
            try
            {
                playing = audioPlayer.IsPlaying;
                dur = TotalAudioDurationMs();
                if (dur > 0)
                {
                    var rawPos = overridePosMs ?? GetPendingSeekUiMsOrNull() ?? (CurrentSegmentStartMs() + Math.Max(0, audioPlayer.CurrentPosition));
                    pos = Math.Clamp(rawPos, 0, dur);
                    if (segmentDurationsMs.Length <= 1 && audioPlayer.Duration > 0)
                        probedAudioDurationMs = audioPlayer.Duration;
                    hasPlayerStats = true;
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"audio: ui read failed ({ex.GetType().Name})");
                ReleaseAudioPlayer(clearLoadedPath: false);
                playing = false;
                hasPlayerStats = false;
            }
        }

        AndroidIcons.SetIcon(audioPlayBtn, playing ? Resource.Drawable.ic_pause : Resource.Drawable.ic_play, 16, AndroidTheme.ColorOf(this, Resource.Color.flora_on_primary));
        audioPlayBtn.ContentDescription = L.T("播放 / 暂停本场录音");
        if (audioBackBtn != null) audioBackBtn.ContentDescription = L.T("快退 10 秒");
        if (audioFwdBtn != null) audioFwdBtn.ContentDescription = L.T("快进 10 秒");
        if (audioSpeedBtn != null)
        {
            var rateLabel = FormatPlaybackRate(audioPlaybackRate);
            audioSpeedBtn.Text = rateLabel;
            audioSpeedBtn.ContentDescription = L.F("播放倍速 {0}", rateLabel);
        }
        if (audioDeleteBtn != null) audioDeleteBtn.ContentDescription = L.T("删除录音");

        if (hasPlayerStats)
        {
            if (!audioSeeking)
                audioSeekBar.Progress = (int)Math.Clamp(pos * 1000L / dur, 0, 1000);
            audioTimeText.Text = $"{TranscriptExport.Clock(pos / 1000.0)} / {TranscriptExport.Clock(dur / 1000.0)}";
            if (audioPlaybackCompleted)
                linesAdapter?.SetActivePlayingLine(null);
            else if (playing || audioPlayerEverStarted || linesAdapter?.HasActivePlayingLine == true)
                SyncPlayingLineHighlight(pos, allowAutoScroll: playing);
        }
        else if (probedAudioDurationMs > 0)
        {
            var pendingGlobalMs = pendingSeekMsAfterPrepare is { } localMs ? CurrentSegmentStartMs() + localMs : (int?)null;
            if (!audioSeeking)
            {
                var pendingMs = pendingGlobalMs ?? 0;
                audioSeekBar.Progress = pendingMs > 0
                    ? (int)Math.Clamp((long)pendingMs * 1000L / probedAudioDurationMs, 0, 1000)
                    : 0;
            }
            var shownPos = pendingGlobalMs is { } ms ? TranscriptExport.Clock(ms / 1000.0) : "00:00";
            audioTimeText.Text = $"{shownPos} / {TranscriptExport.Clock(probedAudioDurationMs / 1000.0)}";
            if (pendingGlobalMs is { } seekMs)
                SyncPlayingLineHighlight(seekMs, allowAutoScroll: false);
            else if (audioPlayer == null)
                linesAdapter?.SetActivePlayingLine(null);
        }
        else
        {
            if (!audioSeeking) audioSeekBar.Progress = 0;
            audioTimeText.Text = "00:00 / 00:00";
            linesAdapter?.SetActivePlayingLine(null);
        }
    }

    private int FindPlayingLineIndex(double transcriptSeconds)
    {
        var count = currentLineItems.Count;
        if (count == 0) return -1;
        int lo = 0, hi = count - 1, best = -1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (currentLineItems[mid].Seconds <= transcriptSeconds + 0.05)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best >= 0 && currentLineItems[best].CanReplay ? best : -1;
    }

    private void SyncPlayingLineHighlight(int posMs, bool allowAutoScroll)
    {
        if (linesAdapter == null) return;
        var transcriptSec = posMs / 1000.0 + currentAudioStart;
        var idx = FindPlayingLineIndex(transcriptSec);
        var lineId = idx >= 0 ? currentLineItems[idx].Id : null;
        var changed = linesAdapter.TrySetActivePlayingLine(lineId, out var activePos);
        if (changed && allowAutoScroll && activePos >= 0)
            SmoothScrollPlayingLineIntoView(activePos);
    }

    private void SmoothScrollPlayingLineIntoView(int position)
    {
        if (showNotes || audioFollowPausedByUser || linesRecycler == null || linesLayoutManager == null)
            return;
        if (position < 0 || position >= currentLineItems.Count)
            return;

        var first = linesLayoutManager.FindFirstCompletelyVisibleItemPosition();
        var last = linesLayoutManager.FindLastCompletelyVisibleItemPosition();
        if (first != RecyclerView.NoPosition && last != RecyclerView.NoPosition && position >= first && position <= last)
            return;

        linesRecycler.SmoothScrollToPosition(position);
    }

    private void ConfirmDeleteLocalAudio()
    {
        if (!IsAlive()) return;
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("删除本场本地录音？"))!
            .SetMessage(L.T("仅删除本机保存的录音文件，逐字稿与会议纪要不受影响。"))!
            .SetPositiveButton(L.T("删除录音"), (_, _) =>
            {
                ReleaseAudioPlayer();
                InvalidateCachedAudioProbe(sessionId);
                audioProbeGeneration++;
                audioProbeSessionId = sessionId;
                AudioArchive.DeleteAudioFiles(Model.Store.SessionFolder(sessionId));
                Model.Store.SetHasAudio(sessionId, false);
                RefreshAll(allowSearchJump: false);
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private View? CreateTermLearnButton(NoteTerm term)
    {
        if (string.IsNullOrWhiteSpace(term.Name)) return null;

        var dp = Resources!.DisplayMetrics!.Density;
        var knows = Model.Glossary.Knows(term.Name, term.Heard);
        var btn = new MaterialButton(this)
        {
            Text = knows ? L.T("✓ 已在词库") : L.T("＋ 加入词库"),
            TextSize = 12f,
            Enabled = !knows,
            InsetTop = 0,
            InsetBottom = 0,
            StrokeWidth = (int)Math.Max(1, dp),
            Elevation = 0f,
            StateListAnimator = null,
        };
        btn.SetMinHeight((int)(32 * dp));
        btn.SetMinimumHeight((int)(32 * dp));
        btn.SetMinWidth(0);
        btn.SetMinimumWidth(0);
        btn.SetPadding((int)(12 * dp), (int)(4 * dp), (int)(12 * dp), (int)(4 * dp));
        btn.CornerRadius = (int)(8 * dp);

        if (knows)
        {
            btn.SetTextColor(new Color(ColorOnAir));
            btn.StrokeColor = ColorStateList.ValueOf(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_on_air_border));
            btn.BackgroundTintList = ColorStateList.ValueOf(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_on_air_soft));
        }
        else
        {
            btn.SetTextColor(new Color(ColorPrimary));
            btn.StrokeColor = ColorStateList.ValueOf(new Color(ColorPrimaryStroke));
            btn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorSurface));
            btn.Click += (_, _) =>
            {
                Model.Glossary.Learn(term.Name, term.Heard, term.Note);
                ShowToast(L.F("「{0}」已加入词库", term.Name));
            };
        }

        return btn;
    }

    private void RenderLines(Session session)
    {
        if (linesAdapter == null) return;

        RefreshAudioBar(updateUi: false);
        var items = BuildLineItems(session);
        currentLineItems = items;
        linesAdapter.Submit(items);
        UpdateAudioBarUi();

        if (linesEmptyText != null)
        {
            linesEmptyText.Visibility = items.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private List<DetailLineItem> BuildLineItems(Session session)
    {
        currentAudioStart = session.AudioStart;
        if (session.Lines.Count == 0) return [];

        var hasAudio = loadedAudioPath != null;
        var numbers = SpeakerLabels.Numbers(session);
        var names = SpeakerLabels.Names(session);
        var displayMode = Model.SpeakerDisplayFor(session);
        var localStart = session.StartedAt.ToLocalTime();
        var items = new List<DetailLineItem>(session.Lines.Count);

        foreach (var line in session.Lines)
        {
            var isMe = line.Speaker == "me";
            int? number = numbers.TryGetValue(line.Id, out var n) ? n : null;
            var hasName = !isMe && number is { } sp && names.ContainsKey(sp);
            var who = isMe
                ? L.T("我")
                : number is { } speaker
                    ? SpeakerLabels.Format(speaker, names.GetValueOrDefault(speaker), displayMode, num => L.F("发言人 {0}", num))
                    : L.T("发言人");
            var color = isMe
                ? ColorPrimary
                : number is { } num
                    ? AndroidTokenHelpers.SpeakerColor(this, num)
                    : ColorSpeakerFallback;
            var renamable = !isMe && line.Voice != null && number != null;
            var fixes = line.Fixes;
            var fixesKey = fixes is { Count: > 0 }
                ? string.Join("|", fixes.Select(f => $"{f.From}>{f.To}"))
                : "";

            items.Add(new DetailLineItem(
                line.Id,
                hasAudio ? TranscriptExport.Clock(line.T) : NotesPrompt.ClockAt(localStart, line.T),
                line.T,
                hasAudio && line.T >= session.AudioStart,
                who,
                color,
                isMe,
                line.Voice,
                number,
                hasName,
                renamable,
                line.Src,
                fixesKey,
                fixes,
                line.Dst,
                line.Starred == true));
        }

        return items;
    }

    private void SelectTab(bool notes, bool byUser)
    {
        if (byUser) tabChosenByUser = true;
        showNotes = notes;
        ApplyTabVisuals();
        if (!notes && !audioFollowPausedByUser && audioPlayer != null && audioPlayerPrepared)
        {
            try
            {
                if (audioPlayer.IsPlaying)
                {
                    linesRecycler?.Post(() =>
                    {
                        if (IsAlive() && !showNotes && !audioFollowPausedByUser
                            && linesAdapter?.ActivePlayingLinePosition is int pos and >= 0)
                        {
                            SmoothScrollPlayingLineIntoView(pos);
                        }
                    });
                }
            }
            catch
            {
                // Ignore transient MediaPlayer state races during tab switch.
            }
        }
    }

    private void ApplyTabVisuals()
    {
        var dp = Resources!.DisplayMetrics!.Density;
        if (tabNotes != null)
        {
            tabNotes.Background = showNotes ? LiveNotesViewBuilder.MakeRounded(ColorSurface, 8 * dp) : null;
            tabNotes.SetTextColor(new Color(showNotes ? ColorPrimary : ColorMuted));
        }
        if (tabLines != null)
        {
            tabLines.Background = !showNotes ? LiveNotesViewBuilder.MakeRounded(ColorSurface, 8 * dp) : null;
            tabLines.SetTextColor(new Color(!showNotes ? ColorPrimary : ColorMuted));
        }
        if (notesScroll != null) notesScroll.Visibility = showNotes ? ViewStates.Visible : ViewStates.Gone;
        if (linesPane != null) linesPane.Visibility = showNotes ? ViewStates.Gone : ViewStates.Visible;
    }

    // MARK: Search & Match Navigation

    private void RebuildSearchMatches(bool jumpToActive)
    {
        searchMatches.Clear();

        if (string.IsNullOrEmpty(searchQuery))
        {
            searchMatchIndex = -1;
            notesSearch?.SetActiveIndex(-1);
            linesAdapter?.SetSearch(null, -1, false, -1);
            if (searchBar != null) searchBar.Visibility = ViewStates.Gone;
            if (searchDivider != null) searchDivider.Visibility = ViewStates.Gone;
            return;
        }

        if (notesSearch != null)
        {
            for (var i = 0; i < notesSearch.Matches.Count; i++)
            {
                searchMatches.Add(new UnifiedSearchMatch(IsNotes: true, NotesIndex: i, LinePos: -1, InDst: false, OrdinalInView: 0));
            }
        }

        for (var linePos = 0; linePos < currentLineItems.Count; linePos++)
        {
            var item = currentLineItems[linePos];
            AddLineHits(linePos, item.Src, inDst: false);
            if (!string.IsNullOrEmpty(item.Dst))
                AddLineHits(linePos, item.Dst!, inDst: true);
        }

        void AddLineHits(int linePos, string text, bool inDst)
        {
            var pos = 0;
            var ordinal = 0;
            while ((pos = text.IndexOf(searchQuery, pos, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                searchMatches.Add(new UnifiedSearchMatch(IsNotes: false, NotesIndex: -1, LinePos: linePos, InDst: inDst, OrdinalInView: ordinal++));
                pos += searchQuery.Length;
            }
        }

        if (searchBar != null) searchBar.Visibility = ViewStates.Visible;
        if (searchDivider != null) searchDivider.Visibility = ViewStates.Visible;
        if (searchQueryText != null) searchQueryText.Text = L.F("搜索：{0}", searchQuery);

        var hasHits = searchMatches.Count > 0;
        if (searchPrevBtn != null)
        {
            searchPrevBtn.Enabled = hasHits;
            searchPrevBtn.Alpha = hasHits ? 1f : 0.35f;
        }
        if (searchNextBtn != null)
        {
            searchNextBtn.Enabled = hasHits;
            searchNextBtn.Alpha = hasHits ? 1f : 0.35f;
        }

        if (!hasHits)
        {
            searchMatchIndex = -1;
            notesSearch?.SetActiveIndex(-1);
            linesAdapter?.SetSearch(searchQuery, -1, false, -1);
            if (searchCountText != null) searchCountText.Text = "0 / 0";
            return;
        }

        if (jumpToActive || searchMatchIndex < 0 || searchMatchIndex >= searchMatches.Count)
        {
            searchMatchIndex = 0;
        }

        if (!searchAutoSwitched && !tabChosenByUser)
        {
            searchAutoSwitched = true;
            SelectTab(notes: searchMatches[searchMatchIndex].IsNotes, byUser: false);
        }

        FocusCurrentSearchMatch(scrollToTarget: jumpToActive);
    }

    private void MoveSearch(int direction)
    {
        if (searchMatches.Count == 0) return;
        searchMatchIndex = (searchMatchIndex + direction + searchMatches.Count) % searchMatches.Count;
        FocusCurrentSearchMatch(scrollToTarget: true);
    }

    private void FocusCurrentSearchMatch(bool scrollToTarget)
    {
        if (searchMatchIndex < 0 || searchMatchIndex >= searchMatches.Count) return;
        var current = searchMatches[searchMatchIndex];

        if (searchCountText != null)
            searchCountText.Text = $"{searchMatchIndex + 1} / {searchMatches.Count}";

        if (current.IsNotes)
        {
            if (scrollToTarget && !showNotes) SelectTab(notes: true, byUser: false);
            var targetView = notesSearch?.SetActiveIndex(current.NotesIndex);
            linesAdapter?.SetSearch(searchQuery, -1, false, -1);
            if (scrollToTarget && targetView != null) ScrollNotesToView(targetView);
        }
        else
        {
            if (scrollToTarget && showNotes) SelectTab(notes: false, byUser: false);
            notesSearch?.SetActiveIndex(-1);
            linesAdapter?.SetSearch(searchQuery, current.LinePos, current.InDst, current.OrdinalInView);
            if (scrollToTarget) ScrollLinesToPosition(current.LinePos);
        }
    }

    private void ScrollNotesToView(TextView target)
    {
        notesScroll?.Post(() =>
        {
            if (IsDestroyed || IsFinishing || notesScroll == null || notesContainer == null) return;
            try
            {
                var rect = new Rect(0, 0, target.Width, target.Height);
                notesContainer.OffsetDescendantRectToMyCoords(target, rect);
                var pad = (int)(28 * Resources!.DisplayMetrics!.Density);
                notesScroll.SmoothScrollTo(0, Math.Max(0, rect.Top - pad));
            }
            catch
            {
                // Ignore if view was detached during a concurrent store refresh.
            }
        });
    }

    private void ScrollLinesToPosition(int linePos)
    {
        if (linePos < 0 || linePos >= currentLineItems.Count) return;
        linesRecycler?.Post(() =>
        {
            if (IsDestroyed || IsFinishing || linesLayoutManager == null) return;
            var offset = (int)(24 * Resources!.DisplayMetrics!.Density);
            linesLayoutManager.ScrollToPositionWithOffset(linePos, offset);
        });
    }

    private void ClearSearch()
    {
        searchQuery = "";
        searchMatchIndex = -1;
        notesRenderKey = null;
        if (Model.Store.Snapshot(sessionId) is { } session)
        {
            RenderNotes(session);
            RebuildSearchMatches(jumpToActive: false);
        }
    }

    // MARK: Actions & Dialogs

    private void ShowRenameTitleDialog()
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowSingleLineInputSheet(
            this, L.T("修改会议标题"), L.T("会议标题"), LocalizedDisplayTitle(session), null, personName: false,
            nextTitle => { if (nextTitle.Length > 0) Model.Store.Rename(sessionId, nextTitle); });
    }

    private void OnSpeakerPillClicked(DetailLineItem item)
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        var voices = SpeakerLabels.VoiceNumbers(session);
        var names = SpeakerLabels.Names(session);
        var mode = Model.SpeakerDisplayFor(session);

        var options = new List<(string Label, string Speaker, int? Voice, bool IsNew)>();
        var checkedIdx = -1;
        foreach (var (voiceId, number) in voices.OrderBy(kv => kv.Value))
        {
            var label = SpeakerLabels.Format(number, names.GetValueOrDefault(number), mode, num => L.F("发言人 {0}", num));
            if (!item.IsMe && item.Voice == voiceId) checkedIdx = options.Count;
            options.Add((label, "them", voiceId, false));
        }
        if (item.IsMe) checkedIdx = options.Count;
        options.Add((L.T("我"), "me", null, false));
        options.Add((L.T("＋ 设为新发言人…"), "them", null, true));

        DismissActiveOverlays();
        string? neutral = item.Renamable && item.Voice is int && item.SpeakerNumber is int ? L.T("重命名整组发言人") : null;
        Action? onNeutral = item.Renamable && item.Voice is int curVoice && item.SpeakerNumber is int curNumber
            ? () => ShowRenameSpeakerDialog(curVoice, curNumber) : null;
        activeBottomSheet = SessionDetailSheets.ShowSingleChoiceSheet(
            this, L.T("调整这句的发言人"), options.Select(o => o.Label).ToArray(), checkedIdx,
            idx =>
            {
                if (idx < 0 || idx >= options.Count) return;
                var picked = options[idx];
                if (picked.IsNew) { ShowNewSpeakerForLineDialog(item.Id); return; }
                if (Model.ReassignLineSpeaker(sessionId, item.Id, picked.Speaker, picked.Voice))
                {
                    ShowToast(L.T("已修正这句的发言人"));
                    RefreshAll(allowSearchJump: false);
                }
            },
            neutral, onNeutral);
    }

    private void ShowNewSpeakerForLineDialog(string lineId)
    {
        if (!IsAlive()) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowSingleLineInputSheet(
            this, L.T("新建发言人"), L.T("例如：张三、Daniel"), "", L.T("输入新发言人的名字，这句会归到 TA 名下。"), personName: true,
            name =>
            {
                if (name.Length > 0 && Model.ReassignLineSpeaker(sessionId, lineId, "them", null, name))
                {
                    ShowToast(L.T("已修正这句的发言人"));
                    RefreshAll(allowSearchJump: false);
                }
            });
    }

    private void ShowRenameSpeakerDialog(int voice, int number, bool reopenManager = false)
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowRenameSpeakerSheet(
            this, Model, session, voice, number,
            (name, enroll) =>
            {
                Model.RenameVoice(sessionId, voice, name);
                if (enroll && name.Length > 0 && Model.EnrollVoice(sessionId, voice, name))
                    ShowToast(L.F("已记住「{0}」的声纹", name));
                if (reopenManager) ShowSpeakersManagerDialog();
            },
            () => { if (reopenManager) ShowSpeakersManagerDialog(); });
    }

    private void ShowTemplatePicker()
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        var templates = Model.Templates;
        if (templates.Count == 0) return;

        var labels = templates.Select(t =>
        {
            var label = t.BuiltIn ? L.T(t.Name) : t.Name;
            return t.Id == Model.Settings.DefaultTemplateId ? L.F("{0}（默认）", label) : label;
        }).ToArray();
        var currentId = Model.TemplateFor(session).Id;
        var checkedIdx = Math.Max(0, templates.ToList().FindIndex(t => t.Id == currentId));

        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowSingleChoiceSheet(
            this, L.T("选择纪要模板"), labels, checkedIdx,
            idx =>
            {
                if (idx < 0 || idx >= templates.Count) return;
                var chosen = templates[idx];
                if (chosen.Id == currentId) return;
                var overrideId = chosen.Id == Model.Settings.DefaultTemplateId ? null : chosen.Id;
                Model.Store.SetTemplate(sessionId, overrideId);

                if (session.AutomaticNotesDisabled || (sessionId == Model.LiveSessionId && !Model.LiveNotes))
                    ShowToast(L.T("已保存"));
                else if (sessionId == Model.LiveSessionId)
                {
                    ShowToast(L.T("下一次更新起按新模板整理"));
                    Model.Notes.UpdateNow();
                }
                else if (Model.Ai.Usable && session.Lines.Count > 0)
                {
                    waitingNotesResult = true;
                    Model.Notes.Generate(sessionId);
                    SelectTab(notes: true, byUser: true);
                }
                else if (!Model.Ai.Usable && session.Lines.Count > 0)
                    ShowToast(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            });
    }

    private void OnGenerateNotesClicked()
    {
        if (Model.Store.Snapshot(sessionId) is not { } session) return;

        if (session.Id == Model.LiveSessionId)
        {
            ShowToast(L.T("会议结束后才能重新整理纪要"));
            return;
        }
        if (session.Lines.Count == 0)
        {
            ShowToast(L.T("这场会议还没有对话内容"));
            return;
        }
        if (!Model.Ai.HasKey)
        {
            ShowToast(L.T("在「设置 › AI 服务」里接入一个大模型后可以生成纪要。"));
            return;
        }

        waitingNotesResult = true;
        Model.Notes.Generate(sessionId);
        SelectTab(notes: true, byUser: true);
        RenderNotesToolsAndProgress(session);
        notesRenderKey = null;
        RenderNotes(session);
    }

    private void ShowExportMenu()
    {
        if (isExporting || !IsAlive()) return;
        var snapshot = Model.Store.Snapshot(sessionId);
        if (snapshot == null) return;

        var actions = new List<(string Label, bool Danger, Action Run)>
        {
            (GetString(Resource.String.session_export_copy_md)!, false, () =>
            {
                var md = TranscriptExport.Markdown(snapshot, Model.Settings.SpeakerDisplay);
                var clipboard = GetSystemService(ClipboardService) as ClipboardManager;
                if (clipboard != null)
                {
                    clipboard.PrimaryClip = ClipData.NewPlainText("EchoNote", md);
                    ShowToast(GetString(Resource.String.session_export_copied_md)!);
                }
            }),
            (L.T("Word 文档 (.docx)"), false, () => _ = ExportAndShareAsync(ExportFormat.Docx)),
        };

        var hasVideo = Model.Store.Videos(sessionId).Length != 0;
        if (!hasVideo) actions.Add((L.T("Markdown (.md)"), false, () => _ = ExportAndShareAsync(ExportFormat.Markdown)));
        if (hasVideo || snapshot.Snapshots is { Count: > 0 })
            actions.Add((L.T("Markdown 与附件 (.zip)"), false, () => _ = ExportAndShareAsync(ExportFormat.MarkdownBundle)));
        if (snapshot is { HasAudio: true, EndedAt: not null } && loadedAudioPath != null)
            actions.Add((L.T("录音与电脑转写"), false, () => StartActivity(new Intent(this, typeof(PocketActivity)).PutExtra("meeting", sessionId))));
        actions.Add((L.T("纯文本 (.txt)"), false, () => _ = ExportAndShareAsync(ExportFormat.Text)));
        actions.Add((L.T("双语字幕 (.srt)"), false, () => _ = ExportAndShareAsync(ExportFormat.SrtBilingual)));
        actions.Add((L.T("原文字幕 (.srt)"), false, () => _ = ExportAndShareAsync(ExportFormat.SrtSource)));
        actions.Add((L.T("双语字幕 (.vtt)"), false, () => _ = ExportAndShareAsync(ExportFormat.VttBilingual)));
        actions.Add((L.T("会话包 (.zip)"), false, () => _ = ExportAndShareAsync(ExportFormat.Zip)));

        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowActionListSheet(this, L.T("导出 ▾").TrimEnd(' ', '▾'), actions);
    }

    private async Task ExportAndShareAsync(ExportFormat format)
    {
        if (isExporting) return;
        var snapshot = Model.Store.Snapshot(sessionId);
        if (snapshot == null)
        {
            ShowToast(L.T("会议不存在或已被删除"));
            return;
        }

        isExporting = true;
        if (exportBtn != null) exportBtn.Enabled = false;

        try
        {
            var title = LocalizedDisplayTitle(snapshot);
            var defaultDisplay = Model.Settings.SpeakerDisplay;
            if (format is ExportFormat.Markdown or ExportFormat.MarkdownBundle)
            {
                var bundle = format == ExportFormat.MarkdownBundle;
                var store = Model.Store;
                var ctx = ApplicationContext!;
                var path = await Task.Run(() => AndroidExportHelper.WriteExport(ctx, title, bundle ? "zip" : "md",
                    stream => TranscriptExport.WriteMarkdown(stream, snapshot, store.SessionFolder(snapshot.Id),
                        defaultDisplay, store.Videos(snapshot.Id), bundle)));
                if (IsAlive()) AndroidExportHelper.ShareFile(this, path, bundle ? "application/zip" : "text/markdown");
                return;
            }
            var (ext, mimeType, bytes) = await Task.Run(() => format switch
            {
                ExportFormat.Docx => ("docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", WordExport.Create(snapshot, defaultDisplay)),
                ExportFormat.Text => ("txt", "text/plain", Encoding.UTF8.GetBytes(TranscriptExport.Markdown(snapshot, defaultDisplay))),
                ExportFormat.SrtBilingual => ("srt", "application/x-subrip", Encoding.UTF8.GetBytes(TranscriptExport.Srt(snapshot, TranscriptExport.SubtitleTrack.Bilingual, false, defaultDisplay))),
                ExportFormat.SrtSource => ("srt", "application/x-subrip", Encoding.UTF8.GetBytes(TranscriptExport.Srt(snapshot, TranscriptExport.SubtitleTrack.SourceOnly, false, defaultDisplay))),
                ExportFormat.VttBilingual => ("vtt", "text/vtt", Encoding.UTF8.GetBytes(TranscriptExport.Vtt(snapshot, TranscriptExport.SubtitleTrack.Bilingual, false, defaultDisplay))),
                ExportFormat.Zip => ("zip", "application/zip", SessionPackage.ExportZip(snapshot)),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            });

            if (IsDestroyed || IsFinishing) return;

            var safeName = AndroidExportHelper.SanitizeFileName(title, ext);
            try
            {
                AndroidExportHelper.ShareBytes(this, safeName, bytes, mimeType);
            }
            catch (ActivityNotFoundException)
            {
                ShowToast(L.T("打开分享面板失败"));
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"export: failed {ex.GetType().Name}");
            if (!IsDestroyed && !IsFinishing) ShowToast(L.T("导出失败"));
        }
        finally
        {
            isExporting = false;
            if (!IsDestroyed && !IsFinishing && exportBtn != null)
                exportBtn.Enabled = true;
        }
    }

    private void OnGlossaryLineClicked(string summary)
    {
        if (!string.IsNullOrEmpty(summary))
            ShowToast(summary);
    }

    private void OnLineLongClicked(DetailLineItem item)
    {
        if (!IsAlive()) return;
        var actions = new List<(string Label, bool Danger, Action Run)>
        {
            (L.T("编辑此句…"), false, () => ShowEditLineDialog(item)),
            (L.T("复制原文"), false, () => CopyToClipboard(item.Src)),
        };
        if (!string.IsNullOrEmpty(item.Dst))
            actions.Add((L.T("复制译文"), false, () => CopyToClipboard(item.Dst!)));
        actions.Add((L.T("改正并加入词库"), false, () => ShowCorrectTermDialog(item)));
        actions.Add((L.T("删除此句"), true, () => ConfirmDeleteLine(item)));

        DismissActiveOverlays();
        activeBottomSheet = SessionDetailSheets.ShowActionListSheet(this, null, actions);
    }

    private void OnResumeMeetingClicked()
    {
        if (!IsAlive() || Model.IsListening || string.IsNullOrEmpty(sessionId)) return;
        _ = Model.ResumeMeeting(this, sessionId);
        var intent = new Intent(this, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        StartActivity(intent);
        Finish();
    }

    private void ShowInsertLinesDialog()
    {
        if (!IsAlive()) return;
        var session = Model.Store.Snapshot(sessionId);
        if (session == null || session.Id == (Model.Store.LiveId ?? Model.LiveSessionId)) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowInsertLinesSheet(
            this, Model, session,
            entries =>
            {
                var added = Model.Store.InsertLines(sessionId, entries);
                if (added > 0)
                {
                    RefreshAll(allowSearchJump: false);
                    ShowToast(L.F("已补录 {0} 句内容，可点击「生成纪要」更新纪要", added));
                }
            },
            ShowToast);
    }

    private void ShowEditLineDialog(DetailLineItem item)
    {
        if (!IsAlive()) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowEditLineSheet(
            this, item.Who, item.Time, item.Src, item.Dst,
            (cleanSrc, cleanDst) =>
            {
                if (Model.UpdateLineText(sessionId, item.Id, cleanSrc, cleanDst))
                {
                    ShowToast(L.T("已保存修改"));
                    RefreshAll(allowSearchJump: false);
                }
            },
            () => ConfirmDeleteLine(item),
            ShowToast);
    }

    private void ConfirmDeleteLine(DetailLineItem item)
    {
        if (!IsAlive()) return;
        DismissActiveOverlays();
        var dialog = new MaterialAlertDialogBuilder(this)
            .SetTitle(L.T("删除此句？"))!
            .SetMessage(L.T("这句逐字稿将从本场会议中删除，删除后无法恢复。"))!
            .SetPositiveButton(L.T("删除"), (_, _) =>
            {
                if (Model.DeleteLine(sessionId, item.Id))
                {
                    ShowToast(L.T("已删除该句"));
                    RefreshAll(allowSearchJump: false);
                }
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show()!;
        activeDialog = dialog;
        dialog.GetButton((int)DialogButtonType.Positive)?.SetTextColor(AndroidTheme.ArgbColorOf(this, Resource.Color.flora_danger));
    }

    private void CopyToClipboard(string text)
    {
        var clipboard = GetSystemService(ClipboardService) as ClipboardManager;
        if (clipboard != null)
        {
            clipboard.PrimaryClip = ClipData.NewPlainText("EchoNote", text);
            ShowToast(L.T("已复制"));
        }
    }

    private void ShowCorrectTermDialog(DetailLineItem item)
    {
        if (!IsAlive() || Model.Store.Snapshot(sessionId) is not { } session) return;
        DismissActiveOverlays();
        activeBottomSheet = SessionDetailEditSheets.ShowCorrectTermSheet(
            this, Model, session, item.Src,
            (heard, right, replaceAll) =>
            {
                if (heard.Length == 0 || heard == right)
                {
                    Model.Glossary.Learn(right, []);
                    ShowToast(L.F("「{0}」已加入词库", right));
                    return;
                }
                Model.Glossary.Learn(right, [heard]);
                var changed = replaceAll ? Model.CorrectMeeting(sessionId, heard, right) : 0;
                ShowToast(changed > 0
                    ? L.F("已加入词库，这场会议改正了 {0} 处", changed)
                    : L.F("「{0}」已加入词库", right));
            });
    }

    private static string LocalizedDisplayTitle(Session session)
    {
        if ((session.Renamed ?? !session.Title.StartsWith("会议 ")) || L.Language == "zh-CN")
            return session.DisplayTitle;
        var date = session.StartedAt.ToLocalTime();
        var culture = CultureInfo.GetCultureInfo(L.Language);
        return !string.IsNullOrEmpty(session.Notes?.Title)
            ? date.ToString("m", culture) + " " + session.Notes.Title
            : L.F("会议 {0}", date.ToString("g", culture));
    }

    private void ShowToast(string message)
    {
        if (IsDestroyed || IsFinishing || string.IsNullOrWhiteSpace(message)) return;
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    // MARK: Inner Types

    private enum ExportFormat
    {
        None,
        Docx,
        Markdown,
        MarkdownBundle,
        Text,
        Zip,
        SrtBilingual,
        SrtSource,
        VttBilingual,
    }

    private sealed record UnifiedSearchMatch(bool IsNotes, int NotesIndex, int LinePos, bool InDst, int OrdinalInView);

    private sealed record DetailLineItem(
        string Id,
        string Time,
        double Seconds,
        bool CanReplay,
        string Who,
        int SpeakerColor,
        bool IsMe,
        int? Voice,
        int? SpeakerNumber,
        bool HasName,
        bool Renamable,
        string Src,
        string FixesKey,
        IReadOnlyList<LineFix>? Fixes,
        string? Dst,
        bool Starred)
    {
        public bool Equals(DetailLineItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Time == other.Time
                && Math.Abs(Seconds - other.Seconds) < 0.01
                && CanReplay == other.CanReplay
                && Who == other.Who
                && SpeakerColor == other.SpeakerColor
                && IsMe == other.IsMe
                && Voice == other.Voice
                && SpeakerNumber == other.SpeakerNumber
                && HasName == other.HasName
                && Renamable == other.Renamable
                && Src == other.Src
                && FixesKey == other.FixesKey
                && Dst == other.Dst
                && Starred == other.Starred;
        }

        public override int GetHashCode() => HashCode.Combine(Id, Time, CanReplay, Who, SpeakerColor, Src, Dst, Starred);
    }

    private sealed class DetailLineAdapter(
        Action<DetailLineItem> onSpeakerClick,
        Action<string> onGlossaryClick,
        Action<DetailLineItem> onLongClick,
        Action<DetailLineItem> onStarClick,
        Action<DetailLineItem> onPlayClick,
        Action<DetailLineItem> onEditClick) : RecyclerView.Adapter
    {
        private List<DetailLineItem> items = [];
        private readonly Dictionary<string, int> idToPosition = new(StringComparer.Ordinal);
        private string? searchQuery;
        private int activeLinePos = -1;
        private bool activeInDst;
        private int activeOrdinal = -1;
        private string? activePlayingLineId;
        private string? locatedLineId;

        public override int ItemCount => items.Count;
        public bool HasActivePlayingLine => !string.IsNullOrEmpty(activePlayingLineId);
        public int ActivePlayingLinePosition => FindLinePosition(activePlayingLineId);

        public void Submit(List<DetailLineItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new LineDiffCallback(items, next));
            items = next;
            idToPosition.Clear();
            for (var i = 0; i < items.Count; i++)
                idToPosition[items[i].Id] = i;
            if (!string.IsNullOrEmpty(activePlayingLineId) && !idToPosition.ContainsKey(activePlayingLineId))
                activePlayingLineId = null;
            if (!string.IsNullOrEmpty(locatedLineId) && !idToPosition.ContainsKey(locatedLineId))
                locatedLineId = null;
            diff.DispatchUpdatesTo(this);
        }

        private int FindLinePosition(string? lineId) =>
            !string.IsNullOrEmpty(lineId) && idToPosition.TryGetValue(lineId, out var pos) && pos >= 0 && pos < items.Count
                ? pos
                : -1;

        public void SetActivePlayingLine(string? lineId) => TrySetActivePlayingLine(lineId, out _);

        public bool TrySetActivePlayingLine(string? lineId, out int newPosition)
        {
            newPosition = FindLinePosition(lineId);
            if (string.Equals(activePlayingLineId, lineId, StringComparison.Ordinal))
                return false;

            var oldPos = FindLinePosition(activePlayingLineId);
            activePlayingLineId = lineId;

            if (oldPos >= 0) NotifyItemChanged(oldPos);
            if (newPosition >= 0 && newPosition != oldPos) NotifyItemChanged(newPosition);
            return true;
        }

        public void SetLocatedLine(string? lineId)
        {
            if (string.Equals(locatedLineId, lineId, StringComparison.Ordinal))
                return;

            var oldPos = FindLinePosition(locatedLineId);
            var newPos = FindLinePosition(lineId);
            locatedLineId = lineId;

            if (oldPos >= 0) NotifyItemChanged(oldPos);
            if (newPos >= 0 && newPos != oldPos) NotifyItemChanged(newPos);
        }

        public void SetSearch(string? query, int linePos, bool inDst, int ordinal)
        {
            var queryChanged = !string.Equals(searchQuery, query, StringComparison.Ordinal);
            var oldPos = activeLinePos;
            searchQuery = string.IsNullOrEmpty(query) ? null : query;
            activeLinePos = linePos;
            activeInDst = inDst;
            activeOrdinal = ordinal;

            if (queryChanged)
            {
                if (items.Count > 0) NotifyItemRangeChanged(0, items.Count);
                return;
            }

            if (oldPos >= 0 && oldPos < items.Count && oldPos != activeLinePos)
                NotifyItemChanged(oldPos);
            if (activeLinePos >= 0 && activeLinePos < items.Count)
                NotifyItemChanged(activeLinePos);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_detail_line, parent, false)!;
            return new LineViewHolder(
                view,
                pos => { if (pos >= 0 && pos < items.Count) onSpeakerClick(items[pos]); },
                onGlossaryClick,
                pos => { if (pos >= 0 && pos < items.Count) onLongClick(items[pos]); },
                pos => { if (pos >= 0 && pos < items.Count) onStarClick(items[pos]); },
                pos => { if (pos >= 0 && pos < items.Count) onPlayClick(items[pos]); },
                pos => { if (pos >= 0 && pos < items.Count) onEditClick(items[pos]); });
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is LineViewHolder vh && position >= 0 && position < items.Count)
            {
                var item = items[position];
                var isActiveLine = position == activeLinePos;
                var isPlayingLine = !string.IsNullOrEmpty(activePlayingLineId)
                    && string.Equals(item.Id, activePlayingLineId, StringComparison.Ordinal);
                var isLocatedLine = !string.IsNullOrEmpty(locatedLineId)
                    && string.Equals(item.Id, locatedLineId, StringComparison.Ordinal);
                vh.Bind(
                    item,
                    searchQuery,
                    isActiveLine && !activeInDst ? activeOrdinal : -1,
                    isActiveLine && activeInDst ? activeOrdinal : -1,
                    isPlayingLine,
                    isLocatedLine);
            }
        }

        private sealed class LineViewHolder : RecyclerView.ViewHolder
        {
            private readonly View accentBar;
            private readonly LinearLayout speakerPill;
            private readonly TextView speakerBadge;
            private readonly TextView speakerText;
            private readonly TextView speakerEditMark;
            private readonly TextView timeText;
            private readonly TextView playBtn;
            private readonly TextView editBtn;
            private readonly TextView starBtn;
            private readonly GlossaryTextView srcText;
            private readonly TextView dstText;
            private readonly GradientDrawable accentBarBg;
            private readonly GradientDrawable speakerPillBg;
            private readonly GradientDrawable speakerBadgeBg;
            private readonly GradientDrawable activePlayingBg;
            private readonly GradientDrawable locatedBg;

            public LineViewHolder(
                View itemView,
                Action<int> onSpeakerPosClick,
                Action<string> onGlossaryClick,
                Action<int> onLongPosClick,
                Action<int> onStarPosClick,
                Action<int> onPlayPosClick,
                Action<int> onEditPosClick)
                : base(itemView)
            {
                accentBar = itemView.FindViewById<View>(Resource.Id.detailLineAccentBar)!;
                speakerPill = itemView.FindViewById<LinearLayout>(Resource.Id.detailLineSpeakerPill)!;
                speakerBadge = itemView.FindViewById<TextView>(Resource.Id.detailLineSpeakerBadge)!;
                speakerText = itemView.FindViewById<TextView>(Resource.Id.detailLineSpeakerText)!;
                speakerEditMark = itemView.FindViewById<TextView>(Resource.Id.detailLineSpeakerEditMark)!;
                timeText = itemView.FindViewById<TextView>(Resource.Id.detailLineTimeText)!;
                playBtn = itemView.FindViewById<TextView>(Resource.Id.detailLinePlayBtn)!;
                editBtn = itemView.FindViewById<TextView>(Resource.Id.detailLineEditBtn)!;
                starBtn = itemView.FindViewById<TextView>(Resource.Id.detailLineStarBtn)!;
                srcText = itemView.FindViewById<GlossaryTextView>(Resource.Id.detailLineSrcText)!;
                dstText = itemView.FindViewById<TextView>(Resource.Id.detailLineDstText)!;

                var dp = itemView.Resources!.DisplayMetrics!.Density;
                var hPad = (int)(6 * dp);
                itemView.SetPadding(hPad, itemView.PaddingTop, hPad, itemView.PaddingBottom);
                (accentBarBg, speakerPillBg, speakerBadgeBg) = AndroidTokenHelpers.InitSpeakerChrome(accentBar, speakerPill, speakerBadge, dp);
                activePlayingBg = LiveNotesViewBuilder.MakeRounded(0, 8 * dp);
                locatedBg = LiveNotesViewBuilder.MakeRounded(0, 8 * dp);

                speakerPill.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onSpeakerPosClick(pos);
                };

                playBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onPlayPosClick(pos);
                };

                editBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onEditPosClick(pos);
                };

                starBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onStarPosClick(pos);
                };

                srcText.Click += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(srcText.FixesSummary))
                        onGlossaryClick(srcText.FixesSummary!);
                };

                void TriggerLongClick()
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onLongPosClick(pos);
                }

                itemView.LongClick += (_, e) => { TriggerLongClick(); e.Handled = true; };
                srcText.LongClick += (_, e) => { TriggerLongClick(); e.Handled = true; };
                dstText.LongClick += (_, e) => { TriggerLongClick(); e.Handled = true; };
            }

            public void Bind(
                DetailLineItem item,
                string? query,
                int activeSrcOrdinal,
                int activeDstOrdinal,
                bool isPlayingLine,
                bool isLocatedLine)
            {
                var ctx = ItemView.Context!;
                var dp = ItemView.Resources!.DisplayMetrics!.Density;
                if (isPlayingLine)
                {
                    activePlayingBg.SetColor(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft));
                    activePlayingBg.SetStroke(
                        isLocatedLine ? (int)Math.Max(1, dp) : 0,
                        new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft_border)));
                    ItemView.Background = activePlayingBg;
                }
                else if (isLocatedLine)
                {
                    locatedBg.SetColor(AndroidTheme.ColorOf(ctx, Resource.Color.flora_warn_bg));
                    locatedBg.SetStroke((int)Math.Max(1, dp), new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_warn_border)));
                    ItemView.Background = locatedBg;
                }
                else
                {
                    ItemView.Background = null;
                }

                AndroidTokenHelpers.BindSpeakerChrome(
                    ctx, accentBarBg, speakerPillBg, speakerBadgeBg, speakerBadge, speakerText, speakerEditMark,
                    item.SpeakerColor, 0x1E, item.IsMe, item.SpeakerNumber, item.Voice, item.Who);
                speakerPill.Clickable = true;
                speakerPill.Focusable = true;
                speakerEditMark.Text = "▾";
                speakerEditMark.Visibility = ViewStates.Visible;

                timeText.Text = item.Time;
                playBtn.Visibility = item.CanReplay ? ViewStates.Visible : ViewStates.Gone;
                if (item.CanReplay) AndroidIcons.SetIcon(playBtn, Resource.Drawable.ic_play, 13, AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary));
                playBtn.ContentDescription = L.T("点击从此句原声回听");
                AndroidIcons.SetIcon(editBtn, Resource.Drawable.ic_edit, 14, AndroidTheme.ColorOf(ctx, Resource.Color.flora_faint));
                editBtn.ContentDescription = L.T("编辑逐字稿");
                AndroidIcons.SetIcon(starBtn, item.Starred ? Resource.Drawable.ic_star_filled : Resource.Drawable.ic_star, 16,
                    AndroidTheme.ColorOf(ctx, item.Starred ? Resource.Color.flora_warn : Resource.Color.flora_faint));

                srcText.SetTranscriptText(item.Src, item.Fixes, query, activeSrcOrdinal);
                var hasFixes = !string.IsNullOrEmpty(srcText.FixesSummary);
                srcText.Clickable = hasFixes;
                srcText.Focusable = hasFixes;

                if (!string.IsNullOrEmpty(item.Dst))
                {
                    GlossaryTextView.SetHighlightedText(dstText, item.Dst!, query, activeDstOrdinal);
                    dstText.Visibility = ViewStates.Visible;
                }
                else
                {
                    dstText.Text = "";
                    dstText.Visibility = ViewStates.Gone;
                }
            }
        }

        private sealed class LineDiffCallback(List<DetailLineItem> oldList, List<DetailLineItem> newList)
            : DiffUtil.Callback
        {
            public override int OldListSize => oldList.Count;
            public override int NewListSize => newList.Count;

            public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Id == newList[newItemPosition].Id;

            public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition) =>
                oldList[oldItemPosition].Equals(newList[newItemPosition]);
        }
    }

    private sealed class LinesScrollListener(SessionDetailActivity owner) : RecyclerView.OnScrollListener
    {
        public override void OnScrollStateChanged(RecyclerView recyclerView, int newState)
        {
            base.OnScrollStateChanged(recyclerView, newState);
            if (newState == RecyclerView.ScrollStateDragging)
                owner.audioFollowPausedByUser = true;
        }
    }

    private sealed class DetailInsetsListener(
        View? topBar,
        View? actionsRow,
        View? controlsBar,
        View? progressStrip,
        View? searchBar,
        View? notesScroll,
        View? linesRecycler,
        View? audioBar)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly int topPadLeft = topBar?.PaddingLeft ?? 0;
        private readonly int topPadTop = topBar?.PaddingTop ?? 0;
        private readonly int topPadRight = topBar?.PaddingRight ?? 0;
        private readonly int topPadBottom = topBar?.PaddingBottom ?? 0;

        private readonly int actPadLeft = actionsRow?.PaddingLeft ?? 0;
        private readonly int actPadTop = actionsRow?.PaddingTop ?? 0;
        private readonly int actPadRight = actionsRow?.PaddingRight ?? 0;
        private readonly int actPadBottom = actionsRow?.PaddingBottom ?? 0;

        private readonly int ctrlPadLeft = controlsBar?.PaddingLeft ?? 0;
        private readonly int ctrlPadTop = controlsBar?.PaddingTop ?? 0;
        private readonly int ctrlPadRight = controlsBar?.PaddingRight ?? 0;
        private readonly int ctrlPadBottom = controlsBar?.PaddingBottom ?? 0;

        private readonly int progPadLeft = progressStrip?.PaddingLeft ?? 0;
        private readonly int progPadTop = progressStrip?.PaddingTop ?? 0;
        private readonly int progPadRight = progressStrip?.PaddingRight ?? 0;
        private readonly int progPadBottom = progressStrip?.PaddingBottom ?? 0;

        private readonly int searchPadLeft = searchBar?.PaddingLeft ?? 0;
        private readonly int searchPadTop = searchBar?.PaddingTop ?? 0;
        private readonly int searchPadRight = searchBar?.PaddingRight ?? 0;
        private readonly int searchPadBottom = searchBar?.PaddingBottom ?? 0;

        private readonly int notesPadLeft = notesScroll?.PaddingLeft ?? 0;
        private readonly int notesPadTop = notesScroll?.PaddingTop ?? 0;
        private readonly int notesPadRight = notesScroll?.PaddingRight ?? 0;
        private readonly int notesPadBottom = notesScroll?.PaddingBottom ?? 0;

        private readonly int linesPadLeft = linesRecycler?.PaddingLeft ?? 0;
        private readonly int linesPadTop = linesRecycler?.PaddingTop ?? 0;
        private readonly int linesPadRight = linesRecycler?.PaddingRight ?? 0;
        private readonly int linesPadBottom = linesRecycler?.PaddingBottom ?? 0;

        private readonly int audioPadLeft = audioBar?.PaddingLeft ?? 0;
        private readonly int audioPadTop = audioBar?.PaddingTop ?? 0;
        private readonly int audioPadRight = audioBar?.PaddingRight ?? 0;
        private readonly int audioPadBottom = audioBar?.PaddingBottom ?? 0;

        private bool hasInsets;
        private int lastLeft;
        private int lastTop;
        private int lastRight;
        private int lastBottom;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets == null) return insets;
            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());
            if (bars == null) return insets;
            var imeBottom = insets.GetInsets(WindowInsetsCompat.Type.Ime())?.Bottom ?? 0;

            hasInsets = true;
            lastLeft = bars.Left;
            lastTop = bars.Top;
            lastRight = bars.Right;
            lastBottom = Math.Max(bars.Bottom, imeBottom);
            Apply();
            return insets;
        }

        public void Reapply()
        {
            if (hasInsets) Apply();
        }

        private void Apply()
        {
            var audioVisible = audioBar?.Visibility == ViewStates.Visible;
            var scrollBottom = audioVisible ? 0 : lastBottom;

            topBar?.SetPadding(topPadLeft + lastLeft, topPadTop + lastTop, topPadRight + lastRight, topPadBottom);
            actionsRow?.SetPadding(actPadLeft + lastLeft, actPadTop, actPadRight + lastRight, actPadBottom);
            controlsBar?.SetPadding(ctrlPadLeft + lastLeft, ctrlPadTop, ctrlPadRight + lastRight, ctrlPadBottom);
            progressStrip?.SetPadding(progPadLeft + lastLeft, progPadTop, progPadRight + lastRight, progPadBottom);
            searchBar?.SetPadding(searchPadLeft + lastLeft, searchPadTop, searchPadRight + lastRight, searchPadBottom);
            notesScroll?.SetPadding(notesPadLeft + lastLeft, notesPadTop, notesPadRight + lastRight, notesPadBottom + scrollBottom);
            linesRecycler?.SetPadding(linesPadLeft + lastLeft, linesPadTop, linesPadRight + lastRight, linesPadBottom + scrollBottom);
            audioBar?.SetPadding(audioPadLeft + lastLeft, audioPadTop, audioPadRight + lastRight, audioPadBottom + lastBottom);
        }
    }

    private sealed record AudioProbeCacheEntry(string[] Paths, int[] SegmentDurationsMs, int TotalDurationMs, string Signature)
    {
        public string? Path => Paths.Length > 0 ? Paths[0] : null;
    }

    /// Thread-safe byte- and count-bounded LRU bitmap cache. Evicted bitmaps are simply unreferenced
    /// (never recycled directly) so any ImageView still displaying an evicted frame never crashes RenderThread.
    private sealed class SnapshotBitmapLruCache(long maxBytes, int maxEntries)
    {
        private sealed record Entry(string Key, Bitmap Bitmap, long Bytes);

        private readonly object gate = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> map = new(StringComparer.Ordinal);
        private readonly LinkedList<Entry> lru = new();
        private long totalBytes;

        public bool TryGet(string key, out Bitmap? bitmap)
        {
            lock (gate)
            {
                if (!map.TryGetValue(key, out var node))
                {
                    bitmap = null;
                    return false;
                }
                if (node.Value.Bitmap.IsRecycled)
                {
                    RemoveNodeLocked(node);
                    bitmap = null;
                    return false;
                }
                lru.Remove(node);
                lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        public void Put(string key, Bitmap bitmap)
        {
            if (bitmap.IsRecycled) return;
            long bytes;
            try { bytes = Math.Max(1L, bitmap.AllocationByteCount); }
            catch { bytes = Math.Max(1L, bitmap.ByteCount); }
            if (bytes > maxBytes) return;

            lock (gate)
            {
                if (map.TryGetValue(key, out var existing))
                    RemoveNodeLocked(existing);

                var node = new LinkedListNode<Entry>(new Entry(key, bitmap, bytes));
                lru.AddFirst(node);
                map[key] = node;
                totalBytes += bytes;

                while ((totalBytes > maxBytes || map.Count > maxEntries) && lru.Last is { } tail)
                    RemoveNodeLocked(tail);
            }
        }

        private void RemoveNodeLocked(LinkedListNode<Entry> node)
        {
            lru.Remove(node);
            map.Remove(node.Value.Key);
            totalBytes = Math.Max(0, totalBytes - node.Value.Bytes);
        }
    }

    private sealed class DetailSnapshotPickerCallback(SessionDetailActivity owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result) => owner.HandleSnapshotPicked(result as Uri);
    }
}
