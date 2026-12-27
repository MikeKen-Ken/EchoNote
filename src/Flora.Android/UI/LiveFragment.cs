using Android;
using Android.Animation;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.Core.Content;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.TextField;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;
using Flora.Speech;
using Flora.Sync;
using Fragment = AndroidX.Fragment.App.Fragment;
using Uri = Android.Net.Uri;

namespace Flora.App.UI;

/// Meeting tab fragment hosting both the light pre-meeting Ready state and the dark live panel (#1B1E2B).
[Register("app.echonote.mobile.UI.LiveFragment")]
public sealed partial class LiveFragment : Fragment
{
    private const string StateTab = "live_tab";
    private const string PermPrefsName = "flora_permission_state";
    private const string KeyAskedRecordAudio = "asked_record_audio";
    private const string KeyAskedPostNotifications = "asked_post_notifications";

    private int ColorNight => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night);
    private int ColorNightRaised => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night_raised);
    private int ColorNightPill => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night_pill);
    private int ColorNightBorder => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night_border);
    private int ColorNightText => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night_text);
    private int ColorNightMuted => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_night_muted);
    private int ColorPrimary => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_primary);
    private int ColorPrimarySoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_primary_soft);
    private int ColorOnAir => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_on_air);
    private int ColorOnAirSoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_on_air_soft);
    private int ColorWarn => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_warn);
    private int ColorWarnSoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_warn_bg);
    private int ColorWarnBorder => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_warn_border);
    private int ColorWarnText => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_warn_text);
    private int ColorDanger => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_danger);
    private int ColorDangerSoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_danger_bg);
    private int ColorDangerBorder => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_danger_border);
    private int ColorMuted => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_muted);
    private int ColorFaint => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_faint);
    private int ColorSpeakerFallback => ColorFaint;

    private AndroidAppModel Model => FloraApplication.CurrentModel;

    private const int LiveLinesThrottleMs = 180;
    private readonly Handler tickHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? watchdogRunnable;
    private Java.Lang.Runnable? tickRunnable;
    private Java.Lang.Runnable? lineSyncRunnable;
    private long lastLineSyncMs;
    private long lineSyncVersion;
    private long adapterGeneration;
    private bool pendingLineScroll;
    private bool pendingNotesRefresh;
    private ObjectAnimator? dotAnimator;
    private ActivityResultLauncher? permissionLauncher;
    private ActivityResultLauncher? snapshotPickerLauncher;
    private AndroidX.AppCompat.App.AlertDialog? activeDialog;

    // Ready state views
    private View? readyView;
    private MaterialCardView? readyPostProcessCard;
    private TextView? readyPostProcessText;
    private View? readyHeroMicWrap;
    private TextView? readyHeroTitle;
    private LinearLayout? readyStatusPill;
    private View? readyModelDot;
    private TextView? readyModelStatus;
    private TextView? readyModelDetail;
    private MaterialButton? readyModelActionBtn;
    private View? readyTileModel;
    private TextView? readyTileModelLabel;
    private TextView? readyTileModelValue;
    private View? readyTileModelDot;
    private TextView? readyTileModelState;
    private View? readyTileAi;
    private TextView? readyTileAiLabel;
    private TextView? readyTileAiValue;
    private View? readyTileAiDot;
    private TextView? readyTileAiState;
    private View? readyTileSync;
    private TextView? readyTileSyncLabel;
    private TextView? readyTileSyncValue;
    private View? readyTileSyncDot;
    private TextView? readyTileSyncState;
    private TextView? readyConfigHeader;
    private View? readyTemplateRow;
    private TextView? readyTemplateLabel;
    private TextView? readyTemplateValue;
    private TextView? readyTemplateDesc;
    private MaterialSwitch? readyTranslateSwitch;
    private View? readyRecentCard;
    private TextView? readyRecentLabel;
    private TextView? readyRecentTitle;
    private TextView? readyRecentMeta;
    private string? recentSessionId;
    private MaterialButton? readyStartBtn;
    private TextView? readyPrivacyHint;

    // Active meeting views
    private View? activeView;
    private View? liveHeader;
    private ImageButton? liveBackToRecordsBtn;
    private LinearLayout? liveOnAirPill;
    private View? liveDot;
    private TextView? liveStateText;
    private TextView? liveClockText;
    private LinearLayout? liveTranslatePill;
    private TextView? liveTranslateLabel;
    private MaterialSwitch? liveTranslateSwitch;
    private MaterialButton? livePauseBtn;
    private MaterialButton? liveStopBtn;
    private TextView? liveMicBtn;
    private TextView? liveOverlayBtn;
    private LinearLayout? liveMicSilencedBadge;
    private View? liveMicSilencedDot;
    private TextView? liveMicSilencedText;
    private LinearLayout? liveEndBanner;
    private TextView? liveEndBannerText;
    private MaterialButton? liveKeepGoingBtn;
    private MaterialButton? liveEndNowBtn;
    private View? liveSubTabRow;
    private LinearLayout? liveSubTabGroup;
    private TextView? liveTabLines;
    private TextView? liveTabNotes;
    private LinearLayout? liveBottomDock;
    private View? liveCaptureBar;
    private LinearLayout? livePrimaryControlsRow;
    private TextView? liveMoreCaptureBtn;
    private TextView? liveScratchpadBtn;
    private TextView? liveSnapshotBtn;
    private TextView? liveVideoBtn;
    private TextView? liveGalleryBtn;
    private TextView? liveNotesStateText;
    private View? liveLinesPane;
    private RecyclerView? liveLinesRecycler;
    private LinearLayoutManager? linesLayoutManager;
    private LiveLineAdapter? linesAdapter;
    private TextView? liveLinesEmptyHint;
    private View? liveNotesPane;
    private LinearLayout? liveNotesContainer;
    private LinearLayout? liveDraftBar;
    private View? liveDraftDot;
    private TextView? liveDraftWho;
    private TextView? liveDraftSrc;
    private TextView? liveDraftDst;

    private enum LiveTab { Lines, Focus, Notes }
    private LiveTab selectedTab;
    private bool notesDirty = true;
    private string? lastNotesRenderKey;
    private TextView? liveTabFocus;
    private View? liveFocusPane;
    private bool updatingUi;
    private bool startingMeeting;
    private bool isStarted;
    private bool pendingQuickStart;
    private bool quickPermissionRequest;
    private bool pendingEnableOverlayOnResume;
    private bool autoFollow = true;
    private int linesScrollState = RecyclerView.ScrollStateIdle;
    private MeetingEndWatch.Pending? pendingEnd;
    private int dockBasePadLeft;
    private int dockBasePadTop;
    private int dockBasePadRight;
    private int dockBasePadBottom;
    private int liveBottomInsetPx;
    private bool compactLandscape;
    private bool landscapeCaptureExpanded;

    public override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState != null)
        {
            captureSession = savedInstanceState.GetString("capture_id");
            captureTime = savedInstanceState.GetDouble("capture_time");
            capturePath = savedInstanceState.GetString("capture_path");
            selectedTab = (LiveTab)savedInstanceState.GetInt(StateTab, 0);
            quickPermissionRequest = savedInstanceState.GetBoolean("quick_permission_request");
        }

        permissionLauncher = RegisterForActivityResult(
            new ActivityResultContracts.RequestMultiplePermissions(),
            new PermissionResultCallback(this));
        snapshotPickerLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new SnapshotPickerCallback(this));
    }

    public override View? OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState) =>
        inflater.Inflate(Resource.Layout.fragment_live, container, false);

    public override void OnViewCreated(View view, Bundle? savedInstanceState)
    {
        base.OnViewCreated(view, savedInstanceState);
        BindViews(view);
        var pocket = view.FindViewById<MaterialButton>(Resource.Id.pocketAction)!;
        pocket.Text = L.T("录音与电脑转写");
        pocket.Click += (_, _) => StartActivity(new Intent(RequireContext(), typeof(PocketActivity)));
        StyleDrawables();
        SetupRecycler();
        WireEvents();
        ApplyOrientationDensity();
        ApplyBottomInset((Activity as MainActivity)?.LiveBottomInset ?? 0);
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyOrientationDensity(newConfig);
    }

    public override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        notesDirty = true;
        lastNotesRenderKey = null;
        // Navigation may have replaced the fragment while the service was loading the recognizer.
        startingMeeting = MeetingForegroundService.IsStartingRecording && !Model.IsListening;
        if (startingMeeting) ScheduleStartWatchdog();
        ApplyOrientationDensity();
        ApplyBottomInset((Activity as MainActivity)?.LiveBottomInset ?? 0);
        SubscribeEvents(true);
        SyncAll();
    }

    /// Invoked by launcher shortcut / home-screen widget to start recording immediately once resumed.
    public void TriggerQuickStart()
    {
        if (Model.IsListening || startingMeeting) return;
        if (IsResumed && IsAdded)
        {
            pendingQuickStart = false;
            OnStartClicked(quick: true);
        }
        else
        {
            pendingQuickStart = true;
        }
    }

    public override void OnResume()
    {
        base.OnResume();
        if (pendingEnableOverlayOnResume && IsAdded && Context != null)
        {
            pendingEnableOverlayOnResume = false;
            if (FloatingSubtitleOverlay.HasOverlayPermission(Context))
            {
                Model.Settings.AndroidFloatingSubtitles = true;
                Model.SaveSettings();
                FloatingSubtitleOverlay.ShowForSession();
            }
        }
        if (isStarted) SyncAll();
        if (pendingQuickStart && IsAdded)
        {
            pendingQuickStart = false;
            if (!Model.IsListening && !startingMeeting)
                OnStartClicked(quick: true);
        }
    }

    public override void OnStop()
    {
        isStarted = false;
        CancelLineSync();
        SubscribeEvents(false);
        StopTickAndPulse();
        base.OnStop();
    }

    public override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutString("capture_id", captureSession);
        outState.PutString("capture_path", capturePath);
        outState.PutDouble("capture_time", captureTime);
        outState.PutInt(StateTab, (int)selectedTab);
        outState.PutBoolean("quick_permission_request", quickPermissionRequest);
    }

    public override void OnDestroyView()
    {
        CancelLineSync();
        StopTickAndPulse();
        activeDialog?.Dismiss();
        activeDialog = null;
        notesDirty = true;
        lastNotesRenderKey = null;

        readyView = null;
        readyPostProcessCard = null;
        readyPostProcessText = null;
        readyHeroMicWrap = null;
        readyHeroTitle = null;
        readyStatusPill = null;
        readyModelDot = null;
        readyModelStatus = null;
        readyModelDetail = null;
        readyModelActionBtn = null;
        readyTileModel = null;
        readyTileModelLabel = null;
        readyTileModelValue = null;
        readyTileModelDot = null;
        readyTileModelState = null;
        readyTileAi = null;
        readyTileAiLabel = null;
        readyTileAiValue = null;
        readyTileAiDot = null;
        readyTileAiState = null;
        readyTileSync = null;
        readyTileSyncLabel = null;
        readyTileSyncValue = null;
        readyTileSyncDot = null;
        readyTileSyncState = null;
        readyConfigHeader = null;
        readyTemplateRow = null;
        readyTemplateLabel = null;
        readyTemplateValue = null;
        readyTemplateDesc = null;
        readyTranslateSwitch = null;
        readyRecentCard = null;
        readyRecentLabel = null;
        readyRecentTitle = null;
        readyRecentMeta = null;
        recentSessionId = null;
        readyStartBtn = null;
        readyPrivacyHint = null;

        activeView = null;
        liveHeader = null;
        liveBackToRecordsBtn = null;
        liveOnAirPill = null;
        liveDot = null;
        liveStateText = null;
        liveClockText = null;
        liveTranslatePill = null;
        liveTranslateLabel = null;
        liveTranslateSwitch = null;
        livePauseBtn = null;
        liveStopBtn = null;
        liveMicBtn = null;
        liveOverlayBtn = null;
        liveMicSilencedBadge = null;
        liveMicSilencedDot = null;
        liveMicSilencedText = null;
        liveEndBanner = null;
        liveEndBannerText = null;
        liveKeepGoingBtn = null;
        liveEndNowBtn = null;
        liveSubTabRow = null;
        liveSubTabGroup = null;
        liveTabLines = null;
        liveTabNotes = null;
        liveTabFocus = null;
        liveFocusPane = null;
        liveBottomDock = null;
        liveCaptureBar = null;
        livePrimaryControlsRow = null;
        liveMoreCaptureBtn = null;
        liveScratchpadBtn = null;
        liveSnapshotBtn = null;
        liveVideoBtn = null;
        liveGalleryBtn = null;
        dockBasePadLeft = 0;
        dockBasePadTop = 0;
        dockBasePadRight = 0;
        dockBasePadBottom = 0;
        liveBottomInsetPx = 0;
        liveNotesStateText = null;
        liveLinesPane = null;
        liveLinesRecycler = null;
        linesLayoutManager = null;
        linesAdapter = null;
        liveLinesEmptyHint = null;
        liveNotesPane = null;
        liveNotesContainer = null;
        liveDraftBar = null;
        liveDraftDot = null;
        liveDraftWho = null;
        liveDraftSrc = null;
        liveDraftDst = null;

        base.OnDestroyView();
    }

    public void RefreshLocalization()
    {
        if (!IsAdded || View == null) return;
        if (View.FindViewById<MaterialButton>(Resource.Id.pocketAction) is { } pocketAction)
            pocketAction.Text = L.T("录音与电脑转写");
        SyncAll();
    }

    private void BindViews(View root)
    {
        readyView = root.FindViewById<View>(Resource.Id.liveReadyView);
        readyPostProcessCard = root.FindViewById<MaterialCardView>(Resource.Id.readyPostProcessCard);
        readyPostProcessText = root.FindViewById<TextView>(Resource.Id.readyPostProcessText);
        readyHeroMicWrap = root.FindViewById<View>(Resource.Id.readyHeroMicWrap);
        readyHeroTitle = root.FindViewById<TextView>(Resource.Id.readyHeroTitle);
        readyStatusPill = root.FindViewById<LinearLayout>(Resource.Id.readyStatusPill);
        readyModelDot = root.FindViewById<View>(Resource.Id.readyModelDot);
        readyModelStatus = root.FindViewById<TextView>(Resource.Id.readyModelStatus);
        readyModelDetail = root.FindViewById<TextView>(Resource.Id.readyModelDetail);
        readyModelActionBtn = root.FindViewById<MaterialButton>(Resource.Id.readyModelActionBtn);
        readyTileModel = root.FindViewById<View>(Resource.Id.readyTileModel);
        readyTileModelLabel = root.FindViewById<TextView>(Resource.Id.readyTileModelLabel);
        readyTileModelValue = root.FindViewById<TextView>(Resource.Id.readyTileModelValue);
        readyTileModelDot = root.FindViewById<View>(Resource.Id.readyTileModelDot);
        readyTileModelState = root.FindViewById<TextView>(Resource.Id.readyTileModelState);
        readyTileAi = root.FindViewById<View>(Resource.Id.readyTileAi);
        readyTileAiLabel = root.FindViewById<TextView>(Resource.Id.readyTileAiLabel);
        readyTileAiValue = root.FindViewById<TextView>(Resource.Id.readyTileAiValue);
        readyTileAiDot = root.FindViewById<View>(Resource.Id.readyTileAiDot);
        readyTileAiState = root.FindViewById<TextView>(Resource.Id.readyTileAiState);
        readyTileSync = root.FindViewById<View>(Resource.Id.readyTileSync);
        readyTileSyncLabel = root.FindViewById<TextView>(Resource.Id.readyTileSyncLabel);
        readyTileSyncValue = root.FindViewById<TextView>(Resource.Id.readyTileSyncValue);
        readyTileSyncDot = root.FindViewById<View>(Resource.Id.readyTileSyncDot);
        readyTileSyncState = root.FindViewById<TextView>(Resource.Id.readyTileSyncState);
        readyConfigHeader = root.FindViewById<TextView>(Resource.Id.readyConfigHeader);
        root.FindViewById<View>(Resource.Id.readyFocusRow)!.Click += (_, _) => PickMeetingUpdate(true);
        root.FindViewById<View>(Resource.Id.readyLiveNotesRow)!.Click += (_, _) => PickMeetingUpdate(false);
        readyTemplateRow = root.FindViewById<View>(Resource.Id.readyTemplateRow);
        readyTemplateLabel = root.FindViewById<TextView>(Resource.Id.readyTemplateLabel);
        readyTemplateValue = root.FindViewById<TextView>(Resource.Id.readyTemplateValue);
        readyTemplateDesc = root.FindViewById<TextView>(Resource.Id.readyTemplateDesc);
        readyTranslateSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.readyTranslateSwitch);
        readyRecentCard = root.FindViewById<View>(Resource.Id.readyRecentCard);
        readyRecentLabel = root.FindViewById<TextView>(Resource.Id.readyRecentLabel);
        readyRecentTitle = root.FindViewById<TextView>(Resource.Id.readyRecentTitle);
        readyRecentMeta = root.FindViewById<TextView>(Resource.Id.readyRecentMeta);
        readyStartBtn = root.FindViewById<MaterialButton>(Resource.Id.readyStartBtn);
        readyPrivacyHint = root.FindViewById<TextView>(Resource.Id.readyPrivacyHint);

        activeView = root.FindViewById<View>(Resource.Id.liveActiveView);
        liveHeader = root.FindViewById<View>(Resource.Id.liveHeader);
        liveBackToRecordsBtn = root.FindViewById<ImageButton>(Resource.Id.liveBackToRecordsBtn);
        liveOnAirPill = root.FindViewById<LinearLayout>(Resource.Id.liveOnAirPill);
        liveDot = root.FindViewById<View>(Resource.Id.liveDot);
        liveStateText = root.FindViewById<TextView>(Resource.Id.liveStateText);
        liveClockText = root.FindViewById<TextView>(Resource.Id.liveClockText);
        liveTranslatePill = root.FindViewById<LinearLayout>(Resource.Id.liveTranslatePill);
        liveTranslateLabel = root.FindViewById<TextView>(Resource.Id.liveTranslateLabel);
        liveTranslateSwitch = root.FindViewById<MaterialSwitch>(Resource.Id.liveTranslateSwitch);
        livePauseBtn = root.FindViewById<MaterialButton>(Resource.Id.livePauseBtn);
        liveStopBtn = root.FindViewById<MaterialButton>(Resource.Id.liveStopBtn);
        liveMicBtn = root.FindViewById<TextView>(Resource.Id.liveMicBtn);
        liveOverlayBtn = root.FindViewById<TextView>(Resource.Id.liveOverlayBtn);
        liveMicSilencedBadge = root.FindViewById<LinearLayout>(Resource.Id.liveMicSilencedBadge);
        liveMicSilencedDot = root.FindViewById<View>(Resource.Id.liveMicSilencedDot);
        liveMicSilencedText = root.FindViewById<TextView>(Resource.Id.liveMicSilencedText);
        liveEndBanner = root.FindViewById<LinearLayout>(Resource.Id.liveEndBanner);
        liveEndBannerText = root.FindViewById<TextView>(Resource.Id.liveEndBannerText);
        liveKeepGoingBtn = root.FindViewById<MaterialButton>(Resource.Id.liveKeepGoingBtn);
        liveEndNowBtn = root.FindViewById<MaterialButton>(Resource.Id.liveEndNowBtn);
        liveSubTabRow = root.FindViewById<View>(Resource.Id.liveSubTabRow);
        liveSubTabGroup = root.FindViewById<LinearLayout>(Resource.Id.liveSubTabGroup);
        liveTabLines = root.FindViewById<TextView>(Resource.Id.liveTabLines);
        liveTabFocus = root.FindViewById<TextView>(Resource.Id.liveTabFocus);
        liveFocusPane = root.FindViewById<View>(Resource.Id.liveFocusPane);
        root.FindViewById<MaterialButton>(Resource.Id.liveFocusAction)!.Click += (_, _) => OnFocusAction();
        root.FindViewById<MaterialButton>(Resource.Id.liveFocusOff)!.Click += (_, _) => Model.DisableFocus();
        liveTabNotes = root.FindViewById<TextView>(Resource.Id.liveTabNotes);
        liveBottomDock = root.FindViewById<LinearLayout>(Resource.Id.liveBottomDock);
        if (liveBottomDock != null)
        {
            dockBasePadLeft = liveBottomDock.PaddingLeft;
            dockBasePadTop = liveBottomDock.PaddingTop;
            dockBasePadRight = liveBottomDock.PaddingRight;
            dockBasePadBottom = liveBottomDock.PaddingBottom;
        }
        liveCaptureBar = root.FindViewById<View>(Resource.Id.liveCaptureBar);
        livePrimaryControlsRow = root.FindViewById<LinearLayout>(Resource.Id.livePrimaryControlsRow);
        liveMoreCaptureBtn = root.FindViewById<TextView>(Resource.Id.liveMoreCaptureBtn);
        liveScratchpadBtn = root.FindViewById<TextView>(Resource.Id.liveScratchpadBtn);
        liveSnapshotBtn = root.FindViewById<TextView>(Resource.Id.liveSnapshotBtn);
        liveVideoBtn = root.FindViewById<TextView>(Resource.Id.liveVideoBtn);
        liveGalleryBtn = root.FindViewById<TextView>(Resource.Id.liveGalleryBtn);
        liveNotesStateText = root.FindViewById<TextView>(Resource.Id.liveNotesStateText);
        liveLinesPane = root.FindViewById<View>(Resource.Id.liveLinesPane);
        liveLinesRecycler = root.FindViewById<RecyclerView>(Resource.Id.liveLinesRecycler);
        liveLinesEmptyHint = root.FindViewById<TextView>(Resource.Id.liveLinesEmptyHint);
        liveNotesPane = root.FindViewById<View>(Resource.Id.liveNotesPane);
        liveNotesContainer = root.FindViewById<LinearLayout>(Resource.Id.liveNotesContainer);
        liveDraftBar = root.FindViewById<LinearLayout>(Resource.Id.liveDraftBar);
        liveDraftDot = root.FindViewById<View>(Resource.Id.liveDraftDot);
        liveDraftWho = root.FindViewById<TextView>(Resource.Id.liveDraftWho);
        liveDraftSrc = root.FindViewById<TextView>(Resource.Id.liveDraftSrc);
        liveDraftDst = root.FindViewById<TextView>(Resource.Id.liveDraftDst);
    }

    private void StyleDrawables()
    {
        if (!IsAdded || Context == null) return;
        var dp = Resources.DisplayMetrics?.Density ?? 1f;

        if (liveOnAirPill != null)
        {
            var bg = MakeRounded(ColorNightRaised, 16 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorNightBorder));
            liveOnAirPill.Background = bg;
        }
        if (liveDot != null) liveDot.Background = MakeCircle(ColorOnAir);
        if (liveMicSilencedBadge != null)
        {
            var bg = MakeRounded(ColorWarnSoft, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorWarnBorder));
            liveMicSilencedBadge.Background = bg;
        }
        if (liveMicSilencedDot != null) liveMicSilencedDot.Background = MakeCircle(ColorWarn);
        if (liveEndBanner != null)
        {
            var bg = MakeRounded(ColorWarnSoft, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorWarnBorder));
            liveEndBanner.Background = bg;
        }
        if (liveSubTabGroup != null) liveSubTabGroup.Background = MakeRounded(ColorNightRaised, 10 * dp);
        void StyleCaptureChip(TextView? chip)
        {
            if (chip == null) return;
            var bg = MakeRounded(ColorNight, 9 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorNightBorder));
            chip.Background = bg;
        }
        StyleCaptureChip(liveSnapshotBtn);
        StyleCaptureChip(liveVideoBtn);
        StyleCaptureChip(liveGalleryBtn);
        StyleCaptureChip(liveScratchpadBtn);
        if (liveDraftBar != null)
        {
            var bg = MakeRounded(ColorNightRaised, 12 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorNightBorder));
            liveDraftBar.Background = bg;
        }
        if (liveDraftDot != null) liveDraftDot.Background = MakeCircle(ColorOnAir);
        RenderTranslatePill();
    }

    private void SetupRecycler()
    {
        if (liveLinesRecycler == null) return;
        var ctx = RequireContext();
        linesLayoutManager = new LinearLayoutManager(ctx);
        linesAdapter = new LiveLineAdapter(OnSpeakerClicked, OnGlossaryLineClicked, OnLineStarClicked);
        liveLinesRecycler.SetLayoutManager(linesLayoutManager);
        liveLinesRecycler.SetAdapter(linesAdapter);
        if (liveLinesRecycler.GetItemAnimator() is SimpleItemAnimator animator)
        {
            animator.SupportsChangeAnimations = false;
        }
        liveLinesRecycler.AddOnScrollListener(new ScrollStateTracker(
            state =>
            {
                linesScrollState = state;
                if (state == RecyclerView.ScrollStateIdle) autoFollow = IsNearBottom();
            },
            (_, dy) =>
            {
                if (dy < 0 && linesScrollState == RecyclerView.ScrollStateDragging)
                    autoFollow = IsNearBottom();
                else if (dy > 0 && linesScrollState != RecyclerView.ScrollStateIdle && IsNearBottom())
                    autoFollow = true;
            }));
    }

    private void WireEvents()
    {
        if (readyHeroMicWrap != null)
            readyHeroMicWrap.Click += (_, _) => OnStartClicked();

        if (readyModelActionBtn != null)
            readyModelActionBtn.Click += (_, _) => (Activity as MainActivity)?.OpenSetup();

        if (readyTileModel != null)
            readyTileModel.Click += (_, _) =>
            {
                if (!Model.ModelsReady) (Activity as MainActivity)?.OpenSetup();
                else (Activity as MainActivity)?.OpenRecognitionSettings();
            };

        if (readyTileAi != null)
            readyTileAi.Click += (_, _) =>
            {
                if (IsAdded) StartActivity(AiProvidersActivity.CreateIntent(RequireContext()));
            };

        if (readyTileSync != null)
            readyTileSync.Click += (_, _) =>
            {
                if (IsAdded) StartActivity(CloudSyncActivity.CreateIntent(RequireContext()));
            };

        if (readyTemplateRow != null)
            readyTemplateRow.Click += (_, _) => ShowTemplatePicker();

        if (readyTranslateSwitch != null)
            readyTranslateSwitch.CheckedChange += (_, args) =>
            {
                if (!updatingUi) Model.SetTranslation(args.IsChecked);
            };

        if (readyRecentCard != null)
            readyRecentCard.Click += (_, _) =>
            {
                if (!IsAdded || string.IsNullOrWhiteSpace(recentSessionId)) return;
                StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), recentSessionId));
            };

        if (readyStartBtn != null)
            readyStartBtn.Click += (_, _) => OnStartClicked();

        if (liveBackToRecordsBtn != null)
            liveBackToRecordsBtn.Click += (_, _) => (Activity as MainActivity)?.OpenRecordsFromLive();

        if (liveTranslatePill != null)
            liveTranslatePill.Click += (_, _) => Model.SetTranslation(!Model.Settings.TranslationOn);

        if (liveTranslateSwitch != null)
            liveTranslateSwitch.CheckedChange += (_, args) =>
            {
                if (!updatingUi) Model.SetTranslation(args.IsChecked);
            };

        if (livePauseBtn != null)
            livePauseBtn.Click += (_, _) => Model.TogglePaused();

        if (liveStopBtn != null)
            liveStopBtn.Click += (_, _) => OnStopMeetingClicked();

        if (liveMicBtn != null)
            liveMicBtn.Click += (_, _) => Model.ToggleMicMuted();

        if (liveOverlayBtn != null)
            liveOverlayBtn.Click += (_, _) => OnFloatingOverlayButtonClicked();

        if (liveMicSilencedBadge != null)
            liveMicSilencedBadge.Click += (_, _) =>
            {
                if (Model.IsMicMuted) Model.SetMicMuted(false);
            };

        if (liveKeepGoingBtn != null)
            liveKeepGoingBtn.Click += (_, _) =>
            {
                Model.KeepGoing();
                pendingEnd = null;
                RenderEndBanner();
            };

        if (liveEndNowBtn != null)
            liveEndNowBtn.Click += (_, _) => Model.StopMeeting(RequireContext());

        if (liveTabLines != null)
            liveTabLines.Click += (_, _) => SelectSubTab(LiveTab.Lines);

        if (liveTabNotes != null)
            liveTabNotes.Click += (_, _) => SelectSubTab(LiveTab.Notes);
        if (liveTabFocus != null)
            liveTabFocus.Click += (_, _) => SelectSubTab(LiveTab.Focus);

        if (liveScratchpadBtn != null)
            liveScratchpadBtn.Click += (_, _) => ShowLiveScratchpadDialog();

        if (liveSnapshotBtn != null)
            liveSnapshotBtn.Click += (_, _) => Capture("photo");

        if (liveVideoBtn != null)
            liveVideoBtn.Click += (_, _) => Capture("video");

        if (liveGalleryBtn != null)
            liveGalleryBtn.Click += (_, _) => Capture("gallery");

        if (liveMoreCaptureBtn != null)
            liveMoreCaptureBtn.Click += (_, _) =>
            {
                landscapeCaptureExpanded = !landscapeCaptureExpanded;
                RenderCaptureBarVisibility();
            };
    }

    internal void ApplyBottomInset(int bottomPx)
    {
        liveBottomInsetPx = Math.Max(0, bottomPx);
        ApplyBottomDockPadding();
    }

    private void ApplyBottomDockPadding()
    {
        liveBottomDock?.SetPadding(
            dockBasePadLeft,
            dockBasePadTop,
            dockBasePadRight,
            dockBasePadBottom + liveBottomInsetPx);
    }

    private void ApplyOrientationDensity(Configuration? config = null)
    {
        if (!IsAdded || Context == null || View == null) return;
        config ??= Resources?.Configuration;
        var dp = Resources?.DisplayMetrics?.Density ?? 1f;
        int Dp(float value) => (int)Math.Round(value * dp);

        var isCompact = config != null
            && (config.Orientation == Android.Content.Res.Orientation.Landscape
                || (config.ScreenHeightDp > 0 && config.ScreenHeightDp < 500));

        if (!isCompact)
            landscapeCaptureExpanded = false;
        compactLandscape = isCompact;

        liveHeader?.SetPadding(
            Dp(6),
            Dp(isCompact ? 2 : 6),
            Dp(12),
            Dp(isCompact ? 2 : 4));

        liveSubTabRow?.SetPadding(
            Dp(12),
            0,
            Dp(12),
            Dp(isCompact ? 2 : 6));

        var tabMinH = Dp(isCompact ? 32 : 40);
        var tabPadV = Dp(isCompact ? 2 : 4);
        foreach (var tab in new[] { liveTabLines, liveTabFocus, liveTabNotes })
        {
            if (tab == null) continue;
            tab.SetMinHeight(tabMinH);
            tab.SetMinimumHeight(tabMinH);
            tab.SetPadding(Dp(4), tabPadV, Dp(4), tabPadV);
        }

        liveDraftBar?.SetPadding(
            Dp(12),
            Dp(isCompact ? 6 : 8),
            Dp(12),
            Dp(isCompact ? 6 : 8));

        void ApplyDraftLineLimit(TextView? tv)
        {
            if (tv == null) return;
            if (isCompact)
            {
                tv.SetMaxLines(1);
                tv.Ellipsize = TextUtils.TruncateAt.End;
            }
            else
            {
                tv.SetMaxLines(int.MaxValue);
                tv.Ellipsize = null;
            }
        }
        ApplyDraftLineLimit(liveDraftSrc);
        ApplyDraftLineLimit(liveDraftDst);

        liveCaptureBar?.SetPadding(
            Dp(12),
            Dp(isCompact ? 4 : 6),
            Dp(12),
            Dp(isCompact ? 4 : 6));

        livePrimaryControlsRow?.SetPadding(
            Dp(12),
            Dp(isCompact ? 4 : 2),
            Dp(12),
            Dp(isCompact ? 4 : 10));

        var primaryMinH = Dp(isCompact ? 44 : 46);
        foreach (var btn in new TextView?[] { liveMicBtn, livePauseBtn, liveStopBtn })
        {
            if (btn == null) continue;
            btn.SetMinHeight(primaryMinH);
            btn.SetMinimumHeight(primaryMinH);
        }

        ApplyBottomDockPadding();
        RenderCaptureBarVisibility();
    }

    private void RenderCaptureBarVisibility()
    {
        if (liveCaptureBar != null)
        {
            var showCapture = !compactLandscape || landscapeCaptureExpanded;
            liveCaptureBar.Visibility = showCapture ? ViewStates.Visible : ViewStates.Gone;
        }

        if (liveMoreCaptureBtn != null)
        {
            liveMoreCaptureBtn.Visibility = compactLandscape ? ViewStates.Visible : ViewStates.Gone;
            if (IsAdded && Context != null)
            {
                var dp = Resources?.DisplayMetrics?.Density ?? 1f;
                liveMoreCaptureBtn.Text = landscapeCaptureExpanded
                    ? "▾ " + L.T("收起")
                    : "+ " + L.T("添加");
                liveMoreCaptureBtn.ContentDescription = landscapeCaptureExpanded
                    ? L.T("收起")
                    : L.T("添加附件");
                var bg = MakeRounded(landscapeCaptureExpanded ? ColorPrimarySoft : ColorNightPill, 22 * dp);
                bg.SetStroke((int)Math.Max(1, dp), new Color(landscapeCaptureExpanded ? ColorPrimary : ColorNightBorder));
                liveMoreCaptureBtn.Background = bg;
                liveMoreCaptureBtn.SetTextColor(new Color(landscapeCaptureExpanded ? ColorPrimary : ColorNightText));
            }
        }
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.StateChanged += OnModelStateChanged;
            Model.Subtitle += OnSubtitle;
            Model.LineChanged += OnLineChanged;
            Model.Store.Changed += OnStoreChanged;
            Model.NotesChanged += OnNotesChanged;
            Model.CoachChanged += RenderFocus;
            Model.EndPending += OnEndPending;
            Model.MicSilencedChanged += OnMicSilencedChanged;
            Model.Toast += OnModelToast;
            FloatingSubtitleOverlay.VisibilityChanged += OnFloatingOverlayVisibilityChanged;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.StateChanged -= OnModelStateChanged;
            Model.Subtitle -= OnSubtitle;
            Model.LineChanged -= OnLineChanged;
            Model.Store.Changed -= OnStoreChanged;
            Model.NotesChanged -= OnNotesChanged;
            Model.CoachChanged -= RenderFocus;
            Model.EndPending -= OnEndPending;
            Model.MicSilencedChanged -= OnMicSilencedChanged;
            Model.Toast -= OnModelToast;
            FloatingSubtitleOverlay.VisibilityChanged -= OnFloatingOverlayVisibilityChanged;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (isStarted) SyncAll();
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (Model.IsListening || !MeetingForegroundService.IsBusy)
        {
            startingMeeting = false;
        }
        SyncAll();
    });

    private void OnModelToast(string _) => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (startingMeeting && !Model.IsListening && !MeetingForegroundService.IsBusy)
        {
            startingMeeting = false;
            RenderReadyState();
        }
    });

    private void OnSubtitle(MeetingController.Subtitle sub) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        RenderDraftBar(sub);
    });

    private void OnLineChanged(string _) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        ScheduleLiveSync(scrollIfNearBottom: true, refreshNotes: false);
    });

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!isStarted || !IsAdded || View == null) return;
        if (Model.IsListening)
        {
            ScheduleLiveSync(scrollIfNearBottom: false, refreshNotes: true);
        }
        else
        {
            RenderReadyState();
        }
    });

    private void ScheduleLiveSync(bool scrollIfNearBottom, bool refreshNotes)
    {
        pendingLineScroll |= scrollIfNearBottom;
        pendingNotesRefresh |= refreshNotes;
        if (lineSyncRunnable != null) return;

        var now = SystemClock.UptimeMillis();
        var elapsed = now - lastLineSyncMs;
        // Always hold a short coalescing window so paired LineChanged + Store.Changed fire once.
        var delay = elapsed >= LiveLinesThrottleMs ? 160 : Math.Max(50, LiveLinesThrottleMs - elapsed);
        lineSyncRunnable = new Java.Lang.Runnable(() =>
        {
            lineSyncRunnable = null;
            var doScroll = pendingLineScroll;
            var doNotes = pendingNotesRefresh;
            pendingLineScroll = false;
            pendingNotesRefresh = false;
            if (!isStarted || !IsAdded || View == null || !Model.IsListening) return;
            lastLineSyncMs = SystemClock.UptimeMillis();
            SyncLines(scrollIfNearBottom: doScroll, runInBackground: true);
            if (doNotes) RenderNotes();
        });
        tickHandler.PostDelayed(lineSyncRunnable, delay);
    }

    private void CancelLineSync()
    {
        lineSyncVersion++;
        pendingLineScroll = false;
        pendingNotesRefresh = false;
        if (lineSyncRunnable != null)
        {
            tickHandler.RemoveCallbacks(lineSyncRunnable);
            lineSyncRunnable.Dispose();
            lineSyncRunnable = null;
        }
    }

    private void OnStopMeetingClicked()
    {
        if (!IsAdded || Context == null) return;
        var elapsed = Model.Meeting?.IsListening == true ? Model.Meeting.ElapsedSeconds : 0;
        if (elapsed > 30)
        {
            activeDialog?.Dismiss();
            activeDialog = new MaterialAlertDialogBuilder(RequireContext())
                .SetTitle(L.T("结束会议") + "？")!
                .SetMessage($"{TranscriptExport.Clock(elapsed)} · {L.T("停止收听")}")!
                .SetNegativeButton(L.T("继续记录"), (_, _) => { })!
                .SetPositiveButton(L.T("结束会议"), (_, _) =>
                {
                    if (IsAdded && Context != null) Model.StopMeeting(RequireContext());
                })!
                .Show();
            return;
        }
        Model.StopMeeting(RequireContext());
    }

    private void OnNotesChanged() => Model.Ui(() =>
    {
        if (!isStarted) return;
        if (Model.IsListening) RenderNotes();
        else RenderReadyState();
    });

    private void OnEndPending(MeetingEndWatch.Pending? pending) => Model.Ui(() =>
    {
        if (!isStarted) return;
        pendingEnd = pending;
        RenderEndBanner();
    });

    private void OnMicSilencedChanged(bool _) => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        RenderMicSilenced();
    });

    private void OnFloatingOverlayVisibilityChanged() => Model.Ui(() =>
    {
        if (!isStarted || !Model.IsListening) return;
        RenderQuickControlPills();
    });

    private void OnFloatingOverlayButtonClicked()
    {
        if (!IsAdded || Context == null) return;
        if (FloatingSubtitleOverlay.IsShowing)
        {
            FloatingSubtitleOverlay.HideForSession();
            RenderQuickControlPills();
            return;
        }

        if (!FloatingSubtitleOverlay.HasOverlayPermission(Context))
        {
            var ctx = RequireContext();
            activeDialog?.Dismiss();
            activeDialog = new MaterialAlertDialogBuilder(ctx)
                .SetTitle(L.T("需要悬浮窗权限"))!
                .SetMessage(L.T("开启悬浮字幕需要允许「在其他应用上层显示」，授权后返回即可自动开启。"))!
                .SetPositiveButton(L.T("前往授权"), (_, _) =>
                {
                    pendingEnableOverlayOnResume = true;
                    try
                    {
                        var intent = new Intent(
                            global::Android.Provider.Settings.ActionManageOverlayPermission,
                            Uri.Parse($"package:{ctx.PackageName}"));
                        StartActivity(intent);
                    }
                    catch
                    {
                        pendingEnableOverlayOnResume = false;
                        Model.Say(L.T("无法打开系统悬浮窗设置"));
                    }
                })!
                .SetNegativeButton(L.T("取消"), (_, _) => { })!
                .Show();
            return;
        }

        if (!Model.Settings.AndroidFloatingSubtitles)
        {
            Model.Settings.AndroidFloatingSubtitles = true;
            Model.SaveSettings();
        }
        FloatingSubtitleOverlay.ShowForSession();
        RenderQuickControlPills();
    }

    private void SyncAll()
    {
        if (!IsAdded || View == null) return;

        var listening = Model.IsListening;
        if (listening) startingMeeting = false;
        else if (!MeetingForegroundService.IsBusy) startingMeeting = false;

        if (readyView != null) readyView.Visibility = listening ? ViewStates.Gone : ViewStates.Visible;
        if (activeView != null) activeView.Visibility = listening ? ViewStates.Visible : ViewStates.Gone;

        if (listening)
        {
            pendingEnd = Model.CurrentEndPending;
            RenderActiveState();
            StartTickAndPulse();
        }
        else
        {
            pendingEnd = null;
            autoFollow = true;
            StopTickAndPulse();
            RenderReadyState();
        }
    }

    // MARK: Ready State

    private void RenderReadyState()
    {
        if (!IsAdded || Context == null) return;
        var dp = Resources.DisplayMetrics!.Density;

        var postProcessing = (Model.Meeting?.IsRedoing == true) || Model.Notes.IsBusy;
        if (readyPostProcessCard != null)
            readyPostProcessCard.Visibility = postProcessing ? ViewStates.Visible : ViewStates.Gone;
        if (readyPostProcessText != null)
            readyPostProcessText.Text = Model.Notes.IsBusy ? L.T("纪要整理中…") : L.T("正在处理本机录音…");

        var active = Model.ActiveAsrModel;
        var ready = Model.ModelsReady;

        var useRemoteAsr = Model.Settings.UseRemoteAsr;
        // Hero banner
        if (readyHeroTitle != null)
            readyHeroTitle.Text = ready ? L.T("随时开始记录") : L.T("需要下载语音模型");
        if (readyStatusPill != null)
            readyStatusPill.Background = MakeRounded(ready ? ColorOnAirSoft : ColorWarnSoft, 999 * dp);
        if (readyModelDot != null)
            readyModelDot.Background = MakeCircle(ready ? ColorOnAir : ColorWarn);
        if (readyModelStatus != null)
        {
            readyModelStatus.Text = ready ? L.T("已就绪") : L.T("尚未下载");
            readyModelStatus.SetTextColor(new Color(ready ? ColorOnAir : ColorWarn));
        }
        if (readyModelDetail != null)
        {
            readyModelDetail.Text = ready
                ? (useRemoteAsr ? L.T("远程 ASR") : L.T("本机离线转写 · 实时双语字幕与纪要"))
                : L.F("约 {0:0} MB · 可随时在设置中切换或增删模型", Model.Models.TotalBytesFor(active) / 1_000_000.0);
        }
        if (readyModelActionBtn != null)
        {
            readyModelActionBtn.Text = L.T("下载本机语音模型");
            readyModelActionBtn.Visibility = ready ? ViewStates.Gone : ViewStates.Visible;
        }

        // Tile 1: Speech Model
        if (readyTileModelLabel != null) readyTileModelLabel.Text = L.T("语音模型");
        if (readyTileModelValue != null)
            readyTileModelValue.Text = useRemoteAsr
                ? L.T(RemoteAsrPresets.Find(Model.Settings.RemoteAsr.Provider).NameKey)
                : ready ? ShortAsrName(active) : L.T("未下载");
        if (readyTileModelDot != null)
            readyTileModelDot.Background = MakeCircle(ready ? ColorOnAir : ColorWarn);
        if (readyTileModelState != null)
        {
            readyTileModelState.Text = useRemoteAsr
                ? (ready ? L.T("远程 ASR") : L.T("待配置"))
                : (ready ? L.T("已就绪") : L.T("去下载"));
            readyTileModelState.SetTextColor(new Color(ready ? ColorOnAir : ColorWarn));
        }

        // Tile 2: AI Notes
        if (readyTileAiLabel != null) readyTileAiLabel.Text = L.T("AI 纪要");
        var aiCurrent = Model.Ai.Current;
        if (readyTileAiValue != null)
            readyTileAiValue.Text = aiCurrent != null ? aiCurrent.Name : L.T("未设置");
        var (aiStateText, aiStateColor) = FormatReadyAiState(Model.Ai);
        if (readyTileAiDot != null) readyTileAiDot.Background = MakeCircle(aiStateColor);
        if (readyTileAiState != null)
        {
            readyTileAiState.Text = aiStateText;
            readyTileAiState.SetTextColor(new Color(aiStateColor));
        }

        // Tile 3: Cloud Sync
        if (readyTileSyncLabel != null) readyTileSyncLabel.Text = L.T("云同步");
        var syncCfg = Model.Settings.Sync;
        if (readyTileSyncValue != null)
            readyTileSyncValue.Text = syncCfg.Enabled ? ShortSyncPresetName(syncCfg.Preset) : L.T("未开启");
        var (syncStateText, syncStateColor) = FormatReadySyncState(syncCfg, Model.Sync.Status);
        if (readyTileSyncDot != null) readyTileSyncDot.Background = MakeCircle(syncStateColor);
        if (readyTileSyncState != null)
        {
            readyTileSyncState.Text = syncStateText;
            readyTileSyncState.SetTextColor(new Color(syncStateColor));
        }

        // Pre-meeting configuration card
        if (readyConfigHeader != null) readyConfigHeader.Text = L.T("会前配置");
        RenderMeetingUpdates();
        if (readyTemplateLabel != null) readyTemplateLabel.Text = L.T("纪要模板");
        var tpl = NoteTemplates.Find(Model.Settings.DefaultTemplateId, Model.MyTemplates);
        if (readyTemplateValue != null)
        {
            readyTemplateValue.Text = tpl.BuiltIn ? L.T(tpl.Name) : tpl.Name;
            readyTemplateValue.Background = MakeRounded(ColorPrimarySoft, 8 * dp);
        }
        if (readyTemplateDesc != null)
        {
            var desc = tpl.BuiltIn ? L.T(tpl.Description) : tpl.Description;
            readyTemplateDesc.Text = desc;
            readyTemplateDesc.Visibility = desc.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        }

        if (readyTranslateSwitch != null)
        {
            readyTranslateSwitch.Text = L.T("翻译字幕");
            readyTranslateSwitch.TooltipText = L.T("把对方说的话实时翻译成你的语言");
        }
        updatingUi = true;
        if (readyTranslateSwitch != null) readyTranslateSwitch.Checked = Model.Settings.TranslationOn;
        updatingUi = false;

        // Recent meeting quick resume card
        var latest = Model.Store.All.FirstOrDefault(s => !Model.Store.IsArchived(s.Id));
        recentSessionId = latest?.Id;
        if (readyRecentCard != null)
            readyRecentCard.Visibility = latest != null ? ViewStates.Visible : ViewStates.Gone;
        if (latest != null)
        {
            if (readyRecentLabel != null) readyRecentLabel.Text = L.T("最近会议");
            if (readyRecentTitle != null) readyRecentTitle.Text = latest.DisplayTitle;
            if (readyRecentMeta != null) readyRecentMeta.Text = FormatRecentMeta(latest);
        }

        if (readyStartBtn != null)
        {
            readyStartBtn.Enabled = !PreparingRecording;
            readyStartBtn.Text = PreparingRecording ? L.T("正在加载模型…") : L.T("开始会议");
        }
        if (readyPrivacyHint != null)
        {
            readyPrivacyHint.Text = L.T("自动保存本机录音 · 自动区分发言人");
            readyPrivacyHint.Visibility = ready ? ViewStates.Visible : ViewStates.Gone;
        }
    }

    private static string ShortAsrName(AsrModel model) => model switch
    {
        AsrModel.WhisperBase => "Whisper Base",
        AsrModel.WhisperSmall => "Whisper Small",
        _ => "SenseVoice",
    };

    private (string Text, int Color) FormatReadyAiState(AiClient ai)
    {
        if (ai.Current == null) return (L.T("去配置"), ColorFaint);
        return ai.State switch
        {
            AiClient.KeyState.Ok => (L.T("已连接"), ColorOnAir),
            AiClient.KeyState.Checking => (L.T("验证中…"), ColorPrimary),
            AiClient.KeyState.Invalid => (L.T("Key 无效"), ColorDanger),
            AiClient.KeyState.Unreachable => (L.T("无法连接"), ColorWarn),
            AiClient.KeyState.None => (L.T("缺少 Key"), ColorWarn),
            _ => (L.T("尚未验证"), ColorMuted),
        };
    }

    private static string ShortSyncPresetName(string? presetId) => presetId switch
    {
        SyncPresets.NutstoreId => L.T("坚果云"),
        SyncPresets.AliyunOssId => L.T("阿里云 OSS"),
        SyncPresets.TencentCosId => L.T("腾讯云 COS"),
        SyncPresets.CloudflareR2Id => "Cloudflare R2",
        SyncPresets.GenericS3Id => "S3 / MinIO",
        _ => "WebDAV",
    };

    private (string Text, int Color) FormatReadySyncState(SyncSettings cfg, SyncStatus st)
    {
        if (!cfg.Enabled) return (L.T("去开启"), ColorFaint);
        return st.State switch
        {
            SyncState.Syncing => (L.T("同步中…"), ColorPrimary),
            SyncState.Succeeded => (L.T("已同步"), ColorOnAir),
            SyncState.Failed => (L.T("同步异常"), ColorWarn),
            _ => (L.T("已开启"), ColorOnAir),
        };
    }

    private static string FormatRecentMeta(Session s)
    {
        var local = s.StartedAt.ToLocalTime();
        var when = local.Date == DateTime.Today
            ? local.ToString("HH:mm")
            : local.ToString("MM-dd HH:mm");
        var mins = Math.Max(1, (int)Math.Round(s.Duration.TotalMinutes));
        return $"{when} · {L.F("{0} 分钟", mins)} · {L.F("{0} 条", s.Lines.Count)}";
    }

    private void ShowTemplatePicker()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        var templates = Model.Templates;
        if (templates.Count == 0) return;

        var names = templates.Select(t => t.BuiltIn ? L.T(t.Name) : t.Name).ToArray();
        var currentId = NoteTemplates.Find(Model.Settings.DefaultTemplateId, Model.MyTemplates).Id;
        var checkedIdx = -1;
        for (var i = 0; i < templates.Count; i++)
        {
            if (templates[i].Id == currentId)
            {
                checkedIdx = i;
                break;
            }
        }
        if (checkedIdx < 0) checkedIdx = 0;

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("选择纪要模板"))!
            .SetSingleChoiceItems(names, checkedIdx, (sender, args) =>
            {
                if (args.Which >= 0 && args.Which < templates.Count)
                {
                    Model.Settings.DefaultTemplateId = templates[args.Which].Id;
                    Model.SaveSettings();
                    RenderReadyState();
                }
                (sender as AndroidX.AppCompat.App.AlertDialog)?.Dismiss();
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void OnStartClicked(bool quick = false)
    {
        if (Model.IsListening || PreparingRecording || !IsAdded) return;

        if (!Model.ModelsReady)
        {
            Model.Say(L.T("请先完成识别模型下载"));
            (Activity as MainActivity)?.OpenSetup();
            return;
        }

        if (PocketRecorder.Active)
        {
            Model.Say(L.T("便携录音正在进行中，请先停止后再开始会议"));
            return;
        }

        var ctx = RequireContext();
        if (MeetingForegroundService.IsBackgroundTaskRunning)
        {
            var taskTitle = MeetingForegroundService.ActiveBackgroundTaskTitle ?? L.T("后台导入");
            activeDialog?.Dismiss();
            activeDialog = new MaterialAlertDialogBuilder(ctx)
                .SetTitle(L.T("后台导入进行中"))!
                .SetMessage(L.F("正在执行「{0}」。要取消当前后台任务并立即开始会议吗？", taskTitle))!
                .SetPositiveButton(L.T("取消导入并开始"), (_, _) => CancelBackgroundAndStart(quick))!
                .SetNegativeButton(L.T("继续导入"), (_, _) => { })!
                .Show();
            return;
        }

        quickPermissionRequest = quick;
        var hasAudio = ContextCompat.CheckSelfPermission(ctx, Manifest.Permission.RecordAudio) == Permission.Granted;
        var hasNotif = !OperatingSystem.IsAndroidVersionAtLeast(33) ||
            ContextCompat.CheckSelfPermission(ctx, Manifest.Permission.PostNotifications) == Permission.Granted;

        var prefs = ctx.GetSharedPreferences(PermPrefsName, FileCreationMode.Private)!;

        if (hasAudio)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && !hasNotif && !prefs.GetBoolean(KeyAskedPostNotifications, false))
            {
                prefs.Edit()!.PutBoolean(KeyAskedPostNotifications, true)!.Apply();
                permissionLauncher?.Launch(new[] { Manifest.Permission.PostNotifications });
                return;
            }
            BeginStartMeeting();
            return;
        }

        var askedAudioBefore = prefs.GetBoolean(KeyAskedRecordAudio, false);
        if (askedAudioBefore && !ShouldShowRequestPermissionRationale(Manifest.Permission.RecordAudio))
        {
            ShowPermissionSettingsDialog();
            return;
        }

        var toRequest = new List<string> { Manifest.Permission.RecordAudio };
        var editor = prefs.Edit()!.PutBoolean(KeyAskedRecordAudio, true)!;
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && !hasNotif &&
            (!prefs.GetBoolean(KeyAskedPostNotifications, false) ||
            ShouldShowRequestPermissionRationale(Manifest.Permission.PostNotifications)))
        {
            toRequest.Add(Manifest.Permission.PostNotifications);
            editor.PutBoolean(KeyAskedPostNotifications, true);
        }
        editor.Apply();

        permissionLauncher?.Launch(toRequest.ToArray());
    }

    private void HandlePermissionResult()
    {
        if (!IsAdded || Context == null) return;
        var hasAudio = ContextCompat.CheckSelfPermission(Context, Manifest.Permission.RecordAudio) == Permission.Granted;
        if (hasAudio)
        {
            BeginStartMeeting();
            return;
        }

        if (!ShouldShowRequestPermissionRationale(Manifest.Permission.RecordAudio))
        {
            ShowPermissionSettingsDialog();
        }
        else
        {
            Model.Say(L.T("录制会议语音需要开启麦克风权限。"));
        }
    }

    private void ShowPermissionSettingsDialog()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("需要麦克风权限"))!
            .SetMessage(L.T("录制会议语音需要开启麦克风权限，请在系统设置中允许后重试。"))!
            .SetPositiveButton(L.T("前往设置"), (_, _) => OpenAppSettings())!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void OpenAppSettings()
    {
        if (!IsAdded) return;
        var ctx = RequireContext();
        var intent = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings);
        intent.SetData(Uri.FromParts("package", ctx.PackageName, null));
        try { StartActivity(intent); }
        catch { }
    }

    private bool cancelingBackground;

    private async void CancelBackgroundAndStart(bool quick)
    {
        if (cancelingBackground || !IsAdded || Context == null) return;
        cancelingBackground = true;
        try
        {
            var ctx = RequireContext();
            MeetingForegroundService.CancelBackgroundTasks(ctx);
            for (var i = 0; i < 20; i++)
            {
                if (!MeetingForegroundService.IsBackgroundTaskRunning) break;
                await Task.Delay(100);
            }
            if (!IsAdded || Context == null || !isStarted) return;
            if (MeetingForegroundService.IsBackgroundTaskRunning)
            {
                Model.Say(L.T("后台任务正在停止，请稍后再试"));
                return;
            }
            OnStartClicked(quick);
        }
        finally
        {
            cancelingBackground = false;
        }
    }

    private async void BeginStartMeeting()
    {
        if (!IsAdded || Context == null || Model.IsListening || startingMeeting) return;
        startingMeeting = true;
        RenderReadyState();

        try
        {
            await Model.StartMeeting(RequireContext(), quickPermissionRequest);
            ScheduleStartWatchdog();
        }
        catch (Exception e)
        {
            Log.Debug($"live: start meeting failed ({e.GetType().Name})");
            startingMeeting = false;
            if (isStarted) RenderReadyState();
        }
    }

    private void ScheduleStartWatchdog()
    {
        if (watchdogRunnable == null)
        {
            watchdogRunnable = new Java.Lang.Runnable(() =>
            {
                if (!isStarted || !startingMeeting) return;
                if (Model.IsListening)
                {
                    startingMeeting = false;
                    SyncAll();
                }
                else if (!MeetingForegroundService.IsBusy)
                {
                    startingMeeting = false;
                    RenderReadyState();
                }
                else if (watchdogRunnable != null)
                {
                    tickHandler.PostDelayed(watchdogRunnable, 400);
                }
            });
        }
        tickHandler.RemoveCallbacks(watchdogRunnable);
        tickHandler.PostDelayed(watchdogRunnable, 400);
    }

    private void CancelStartWatchdog()
    {
        if (watchdogRunnable != null)
        {
            tickHandler.RemoveCallbacks(watchdogRunnable);
            watchdogRunnable.Dispose();
            watchdogRunnable = null;
        }
    }

    // MARK: Active Meeting State

    private void RenderActiveState()
    {
        if (!IsAdded || Context == null) return;

        var dp = Resources.DisplayMetrics?.Density ?? 1f;
        var paused = Model.IsPaused;

        if (liveOnAirPill != null)
        {
            var bg = MakeRounded(paused ? ColorWarnSoft : ColorNightRaised, 16 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(paused ? ColorWarnBorder : ColorNightBorder));
            liveOnAirPill.Background = bg;
        }
        if (liveBackToRecordsBtn != null)
        {
            var backLabel = $"{L.T("返回")} · {L.T("记录")}";
            liveBackToRecordsBtn.ContentDescription = backLabel;
            liveBackToRecordsBtn.TooltipText = backLabel;
        }
        if (liveDot != null)
        {
            liveDot.Background = MakeCircle(paused ? ColorWarn : ColorOnAir);
            if (paused) liveDot.Alpha = 1f;
        }
        if (liveStateText != null)
        {
            liveStateText.Text = paused ? L.T("已暂停") : L.T("收听中");
            liveStateText.SetTextColor(new Color(paused ? ColorWarnText : ColorNightText));
        }
        if (livePauseBtn != null)
        {
            livePauseBtn.Text = paused ? L.T("继续") : L.T("暂停");
            livePauseBtn.ContentDescription = livePauseBtn.Text;
            livePauseBtn.BackgroundTintList = ColorStateList.ValueOf(
                new Color(paused ? ColorWarnSoft : ColorNightPill));
            livePauseBtn.StrokeColor = ColorStateList.ValueOf(
                new Color(paused ? ColorWarn : ColorNightBorder));
            livePauseBtn.SetTextColor(new Color(paused ? ColorWarnText : ColorNightText));
        }
        if (dotAnimator != null)
        {
            if (paused && dotAnimator.IsRunning) dotAnimator.Pause();
            else if (!paused && dotAnimator.IsPaused) dotAnimator.Resume();
        }

        if (liveTranslateLabel != null) liveTranslateLabel.Text = L.T("翻译");
        if (liveStopBtn != null)
        {
            liveStopBtn.Text = L.T("结束");
            liveStopBtn.ContentDescription = liveStopBtn.Text;
        }
        if (liveKeepGoingBtn != null) liveKeepGoingBtn.Text = L.T("继续记录");
        if (liveEndNowBtn != null) liveEndNowBtn.Text = L.T("立即结束");
        if (liveTabLines != null) liveTabLines.Text = L.T("逐字稿");
        if (liveTabNotes != null) liveTabNotes.Text = L.T("纪要");
        RenderLiveActionButtons();
        if (liveLinesEmptyHint != null) liveLinesEmptyHint.Text = L.T("会议开始后，听到的对话会一句句出现在这里。");
        if (liveDraftWho != null) liveDraftWho.Text = L.T("正在说…");

        RenderQuickControlPills();
        RenderTranslatePill();
        RenderClock();
        RenderMicSilenced();
        RenderEndBanner();
        if (liveTabFocus != null) liveTabFocus.Text = L.T("实时重点");
        SelectSubTab(selectedTab);
        SyncLines(scrollIfNearBottom: true);
        RenderNotes();
        RenderDraftBar(paused ? new MeetingController.Subtitle("", "", false) : (Model.CurrentSubtitle ?? new MeetingController.Subtitle("", "", false)));
    }

    private void RenderQuickControlPills()
    {
        if (!IsAdded || Context == null) return;
        var dp = Resources.DisplayMetrics?.Density ?? 1f;

        if (liveMicBtn != null)
        {
            var muted = Model.IsMicMuted;
            var micFg = muted ? ColorDanger : ColorNightText;
            AndroidIcons.SetIconText(liveMicBtn, muted ? Resource.Drawable.ic_mic_off : Resource.Drawable.ic_mic, 15, micFg, muted ? L.T("已闭麦") : L.T("闭麦"));
            liveMicBtn.ContentDescription = muted ? L.T("已闭麦") : L.T("闭麦");
            var bg = MakeRounded(muted ? ColorDangerSoft : ColorNightPill, 999 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(muted ? ColorDangerBorder : ColorNightBorder));
            liveMicBtn.Background = bg;
            liveMicBtn.SetTextColor(new Color(micFg));
        }

        if (liveOverlayBtn != null)
        {
            var showing = FloatingSubtitleOverlay.IsShowing;
            var label = showing ? L.T("悬浮字幕") + " · " + L.T("开") : L.T("悬浮字幕");
            var ovFg = showing ? ColorPrimary : ColorNightMuted;
            AndroidIcons.SetIconText(liveOverlayBtn, Resource.Drawable.ic_captions, 14, ovFg, label);
            liveOverlayBtn.ContentDescription = label;
            var bg = MakeRounded(showing ? ColorPrimarySoft : ColorNightRaised, 999 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(showing ? ColorPrimary : ColorNightBorder));
            liveOverlayBtn.Background = bg;
            liveOverlayBtn.SetTextColor(new Color(ovFg));
        }
    }

    private void RenderTranslatePill()
    {
        if (liveTranslatePill == null || liveTranslateLabel == null || !IsAdded || Context == null) return;
        var dp = Resources.DisplayMetrics?.Density ?? 1f;
        var on = Model.Settings.TranslationOn;

        var bg = MakeRounded(ColorNightRaised, 16 * dp);
        bg.SetStroke((int)Math.Max(1, dp), new Color(ColorNightBorder));
        liveTranslatePill.Background = bg;

        liveTranslateLabel.SetTextColor(new Color(on ? ColorNightText : ColorNightMuted));

        if (liveTranslateSwitch != null)
        {
            updatingUi = true;
            liveTranslateSwitch.Checked = on;
            updatingUi = false;
        }
    }

    private void SelectSubTab(LiveTab tab)
    {
        selectedTab = tab;
        var dp = Resources.DisplayMetrics!.Density;
        void SetTab(TextView? label, View? pane, LiveTab target)
        {
            var selected = tab == target;
            if (label != null)
            {
                label.Selected = selected;
                label.Background = selected ? MakeRounded(ColorNightPill, 8 * dp) : null;
                label.SetTextColor(new Color(selected ? ColorNightText : ColorNightMuted));
            }
            if (pane != null) pane.Visibility = selected ? ViewStates.Visible : ViewStates.Gone;
        }
        SetTab(liveTabLines, liveLinesPane, LiveTab.Lines);
        SetTab(liveTabFocus, liveFocusPane, LiveTab.Focus);
        SetTab(liveTabNotes, liveNotesPane, LiveTab.Notes);
        RenderFocus();
        if (tab == LiveTab.Notes && notesDirty)
            RenderNotes();
    }

    private void RenderMicSilenced()
    {
        if (liveMicSilencedBadge == null || liveMicSilencedText == null || !IsAdded) return;
        var dp = Resources.DisplayMetrics!.Density;
        if (Model.IsMicMuted)
        {
            var bg = MakeRounded(ColorDangerSoft, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorDangerBorder));
            liveMicSilencedBadge.Background = bg;
            if (liveMicSilencedDot != null) liveMicSilencedDot.Background = MakeCircle(ColorDanger);
            liveMicSilencedText.SetTextColor(new Color(ColorDanger));
            liveMicSilencedText.Text = L.T("麦克风已闭麦，点此取消闭麦");
            liveMicSilencedBadge.Visibility = ViewStates.Visible;
        }
        else if (Model.IsMicSilenced)
        {
            var bg = MakeRounded(ColorWarnSoft, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorWarnBorder));
            liveMicSilencedBadge.Background = bg;
            if (liveMicSilencedDot != null) liveMicSilencedDot.Background = MakeCircle(ColorWarn);
            liveMicSilencedText.SetTextColor(new Color(ColorWarnText));
            liveMicSilencedText.Text = L.T("麦克风被系统静音");
            liveMicSilencedBadge.Visibility = ViewStates.Visible;
        }
        else
        {
            liveMicSilencedBadge.Visibility = ViewStates.Gone;
        }
    }

    private void RenderEndBanner()
    {
        if (liveEndBanner == null || liveEndBannerText == null) return;
        if (pendingEnd == null)
        {
            liveEndBanner.Visibility = ViewStates.Gone;
            return;
        }

        var left = Math.Max(0, (int)(pendingEnd.Deadline - DateTime.Now).TotalSeconds);
        var why = pendingEnd.Reason is MeetingEndWatch.Reason.AppLeft a
            ? L.F("看起来 {0} 的会议已经结束", a.Name)
            : L.T("已经有一阵没人说话了");
        liveEndBannerText.Text = L.F("{0}，{1} 秒后自动结束本场记录。", why, left);
        liveEndBanner.Visibility = ViewStates.Visible;
    }

    private void RenderClock()
    {
        if (liveClockText == null) return;
        var seconds = Model.Meeting?.IsListening == true
            ? Model.Meeting.ElapsedSeconds
            : 0;
        liveClockText.Text = TranscriptExport.Clock(seconds);
    }

    private void RenderDraftBar(MeetingController.Subtitle sub)
    {
        if (liveDraftBar == null || liveDraftSrc == null || liveDraftDst == null) return;

        var wasNearBottom = autoFollow || IsNearBottom();
        var src = sub.Partial?.Trim() ?? "";
        var dst = Model.Settings.TranslationOn ? (sub.PartialTranslation?.Trim() ?? "") : "";
        var visible = sub.Live && (src.Length > 0 || dst.Length > 0);

        if (!visible)
        {
            liveDraftBar.Visibility = ViewStates.Gone;
            if (linesAdapter != null && liveLinesEmptyHint != null)
            {
                liveLinesEmptyHint.Visibility = linesAdapter.ItemCount == 0 ? ViewStates.Visible : ViewStates.Gone;
            }
            return;
        }

        liveDraftBar.Visibility = ViewStates.Visible;
        liveDraftSrc.Text = src;
        liveDraftSrc.Visibility = src.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        liveDraftDst.Text = dst;
        liveDraftDst.Visibility = dst.Length > 0 ? ViewStates.Visible : ViewStates.Gone;

        if (liveLinesEmptyHint != null) liveLinesEmptyHint.Visibility = ViewStates.Gone;
        if (wasNearBottom && linesAdapter is { ItemCount: > 0 } && liveLinesRecycler != null)
        {
            liveLinesRecycler.ScrollToPosition(linesAdapter.ItemCount - 1);
        }
    }

    private void SyncLines(bool scrollIfNearBottom, bool runInBackground = false)
    {
        if (linesAdapter == null || liveLinesRecycler == null || linesLayoutManager == null) return;

        var wasNearBottom = scrollIfNearBottom && (autoFollow || IsNearBottom());
        var prevCount = linesAdapter.ItemCount;
        var liveId = Model.LiveSessionId;
        var showDst = Model.Settings.TranslationOn;
        var primaryColor = ColorPrimary;
        var fallbackColor = ColorSpeakerFallback;
        var lang = L.Language;
        var requestVersion = ++lineSyncVersion;

        if (!runInBackground || liveId == null)
        {
            var session = liveId is { } id ? Model.Store.Snapshot(id) : null;
            var items = BuildLineItems(session, showDst, primaryColor, fallbackColor);
            ApplyLineItems(items, diff: null, expectedGen: adapterGeneration, wasNearBottom, prevCount);
            return;
        }

        var oldSnapshot = linesAdapter.SnapshotItems();
        var expectedGen = adapterGeneration;
        _ = Task.Run(() =>
        {
            var session = Model.Store.Snapshot(liveId);
            var items = BuildLineItems(session, showDst, primaryColor, fallbackColor);
            var diff = DiffUtil.CalculateDiff(new LiveLineAdapter.LineDiffCallback(oldSnapshot, items));
            Model.Ui(() =>
            {
                if (!isStarted || !IsAdded || View == null || requestVersion != lineSyncVersion || L.Language != lang)
                    return;
                var stillNearBottom = scrollIfNearBottom && (autoFollow || IsNearBottom());
                ApplyLineItems(items, expectedGen == adapterGeneration ? diff : null, expectedGen, stillNearBottom, linesAdapter?.ItemCount ?? prevCount);
            });
        });
    }

    private void ApplyLineItems(List<LiveLineItem> items, DiffUtil.DiffResult? diff, long expectedGen, bool wasNearBottom, int prevCount)
    {
        if (linesAdapter == null || liveLinesRecycler == null) return;
        if (diff != null && expectedGen == adapterGeneration)
            linesAdapter.SubmitWithDiff(items, diff);
        else
            linesAdapter.Submit(items);
        adapterGeneration++;

        var hasDraft = liveDraftBar?.Visibility == ViewStates.Visible;
        if (liveLinesEmptyHint != null)
        {
            liveLinesEmptyHint.Visibility = items.Count == 0 && !hasDraft ? ViewStates.Visible : ViewStates.Gone;
        }

        if (wasNearBottom && items.Count > 0 && items.Count >= prevCount)
        {
            liveLinesRecycler.ScrollToPosition(items.Count - 1);
        }
    }

    private List<LiveLineItem> BuildLineItems(Session? session, bool showDst, int primaryColor, int fallbackColor)
    {
        if (session == null || session.Lines.Count == 0) return [];

        var numbers = SpeakerLabels.Numbers(session);
        var names = SpeakerLabels.Names(session);
        var displayMode = Model.SpeakerDisplayFor(session);
        var localStart = session.StartedAt.ToLocalTime();

        var items = new List<LiveLineItem>(session.Lines.Count);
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
                ? primaryColor
                : number is { } num
                    ? AndroidTokenHelpers.SpeakerColor(RequireContext(), num)
                    : fallbackColor;
            var renamable = !isMe && line.Voice != null && number != null;
            var dst = showDst ? (Model.Meeting?.Shown(line.Id) ?? line.Dst) : null;
            var fixes = line.Fixes;
            var fixesKey = fixes is { Count: > 0 }
                ? string.Join("|", fixes.Select(f => $"{f.From}>{f.To}"))
                : "";

            items.Add(new LiveLineItem(
                line.Id,
                NotesPrompt.ClockAt(localStart, line.T),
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
                dst,
                line.Starred == true));
        }

        return items;
    }

    private void OnLineStarClicked(LiveLineItem item)
    {
        if (!IsAdded || Model.LiveSessionId is not { } sid) return;
        Model.Store.ToggleLineStar(sid, item.Id);
        SyncLines(scrollIfNearBottom: false);
    }

    private void RenderLiveActionButtons()
    {
        if (!IsAdded || Context == null) return;
        var snap = Model.LiveSessionId is { } sid ? Model.Store.Snapshot(sid) : null;
        var hasNotes = !string.IsNullOrWhiteSpace(snap?.UserNotes);
        var snapCount = snap?.Snapshots?.Count ?? 0;

        if (liveSnapshotBtn != null)
        {
            var label = L.T("拍照");
            liveSnapshotBtn.Text = label + (snapCount > 0 ? $" {snapCount}" : "");
            liveSnapshotBtn.ContentDescription = label;
            liveSnapshotBtn.SetTextColor(new Color(snapCount > 0 ? ColorPrimary : ColorNightText));
        }
        if (liveVideoBtn != null)
        {
            var label = L.T("录像");
            liveVideoBtn.Text = label;
            liveVideoBtn.ContentDescription = label;
            liveVideoBtn.SetTextColor(new Color(ColorNightText));
        }
        if (liveGalleryBtn != null)
        {
            var label = L.T("相册");
            liveGalleryBtn.Text = label;
            liveGalleryBtn.ContentDescription = label;
            liveGalleryBtn.SetTextColor(new Color(ColorNightText));
        }
        if (liveScratchpadBtn != null)
        {
            var label = L.T("随手记");
            liveScratchpadBtn.Text = label + (hasNotes ? " •" : "");
            liveScratchpadBtn.ContentDescription = label;
            liveScratchpadBtn.SetTextColor(new Color(hasNotes ? ColorOnAir : ColorNightText));
        }
        RenderCaptureBarVisibility();
    }

    private void ShowLiveScratchpadDialog()
    {
        if (!IsAdded || Model.Meeting?.CapturePosition() is not { } mark) return;
        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        var wrap = new LinearLayout(ctx) { Orientation = Android.Widget.Orientation.Vertical };
        wrap.SetPadding((int)(20 * dp), (int)(12 * dp), (int)(20 * dp), (int)(4 * dp));
        var hint = new TextView(ctx)
        {
            Text = L.T("记下你的重点或待确认问题，AI 整理纪要时会优先纳入。"),
            TextSize = 12.5f,
        };
        hint.SetTextColor(new Color(ColorMuted));
        wrap.AddView(hint);

        // Quick-tag strip matching desktop ScratchpadWindow.
        var tagsRow = new LinearLayout(ctx)
        {
            Orientation = Android.Widget.Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(10 * dp),
            },
        };

        var input = new EditText(ctx)
        {
            Hint = L.T("输入随手记…"),
            TextSize = 14f,
            Gravity = GravityFlags.Top | GravityFlags.Start,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(10 * dp),
            },
        };
        input.SetMinLines(4);
        input.SetMaxLines(8);
        input.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink)));
        input.SetPadding((int)(12 * dp), (int)(10 * dp), (int)(12 * dp), (int)(10 * dp));
        input.Background = MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground), 10 * dp);

        void AppendTag(string prefix)
        {
            var cur = input.Text ?? "";
            var sep = cur.Length == 0 || cur.EndsWith('\n') ? "" : "\n";
            var next = cur + sep + prefix + " ";
            input.Text = next;
            input.SetSelection(next.Length);
        }

        foreach (var (label, prefix) in new[]
        {
            (L.T("+ 待办"), L.T("- 【待办】")),
            (L.T("+ 风险"), L.T("- 【风险】")),
            (L.T("+ 待确认"), L.T("- 【待确认】")),
        })
        {
            var chip = new TextView(ctx)
            {
                Text = label,
                TextSize = 12f,
                Clickable = true,
                Focusable = true,
            };
            chip.SetTypeface(null, TypefaceStyle.Bold);
            chip.SetTextColor(new Color(ColorPrimary));
            var chipBg = MakeRounded(ColorPrimarySoft, 12 * dp);
            chipBg.SetStroke((int)Math.Max(1, dp), new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft_border)));
            chip.Background = chipBg;
            chip.SetPadding((int)(10 * dp), (int)(5 * dp), (int)(10 * dp), (int)(5 * dp));
            chip.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = (int)(8 * dp),
            };
            var p = prefix;
            chip.Click += (_, _) => AppendTag(p);
            tagsRow.AddView(chip);
        }

        wrap.AddView(tagsRow);
        wrap.AddView(input);

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle($"{L.T("随手记")} · {TranscriptExport.Clock(mark.Seconds)}")!
            .SetView(wrap)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("保存"), (_, _) =>
            {
                Model.Store.AppendTimedNote(mark.Id, mark.Seconds, input.Text);
                RenderLiveActionButtons();
            })!
            .Show();
    }

    private bool IsNearBottom()
    {
        if (liveLinesRecycler == null || linesLayoutManager == null || linesAdapter == null) return true;
        if (linesScrollState != RecyclerView.ScrollStateIdle) return false;
        var count = linesAdapter.ItemCount;
        if (count == 0) return true;
        if (!liveLinesRecycler.CanScrollVertically(1)) return true;

        var lastVisible = linesLayoutManager.FindLastCompletelyVisibleItemPosition();
        if (lastVisible == RecyclerView.NoPosition)
            lastVisible = linesLayoutManager.FindLastVisibleItemPosition();
        return lastVisible >= count - 2;
    }

    private void RenderNotes()
    {
        if (!IsAdded || Context == null || liveNotesContainer == null) return;

        var n = Model.Notes;
        if (liveNotesStateText != null)
        {
            var nextState = n.Status switch
            {
                NotesEngine.State.Updating => L.T("纪要整理中…"),
                NotesEngine.State.RateLimited => L.T("请求太多，稍后再试"),
                NotesEngine.State.InvalidKey => L.T("AI 服务的 key 不可用"),
                NotesEngine.State.Failed => L.T("纪要这次没刷新"),
                _ => "",
            };
            if (!string.Equals(liveNotesStateText.Text, nextState, StringComparison.Ordinal))
                liveNotesStateText.Text = nextState;
            var nextVis = string.IsNullOrEmpty(nextState) ? ViewStates.Gone : ViewStates.Visible;
            if (liveNotesStateText.Visibility != nextVis)
                liveNotesStateText.Visibility = nextVis;
        }

        if (selectedTab != LiveTab.Notes)
        {
            notesDirty = true;
            return;
        }

        var shownId = n.ShownId;
        var notesRevision = shownId != null ? Model.Store.GetNotesRevision(shownId) : 0L;
        var shownSession = shownId != null ? Model.Store.Snapshot(shownId) : null;
        var startedAt = shownSession?.StartedAt ?? DateTime.UtcNow;
        var names = shownSession != null ? SpeakerLabels.Names(shownSession) : new Dictionary<int, string>();
        var template = Model.TemplateFor(shownSession);
        var displayMode = Model.SpeakerDisplayFor(shownSession);
        var autoDisabled = shownSession?.AutomaticNotesDisabled == true;
        var namesKey = names.Count > 0
            ? string.Join(",", names.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))
            : "";

        var renderKey = string.Join("|",
            shownId ?? "",
            notesRevision,
            n.Status,
            n.Notes.IsEmpty,
            n.Notes.Covered,
            n.Notes.UpdatedAt?.Ticks ?? 0L,
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(n.Notes),
            L.Language,
            AndroidTheme.IsDark(RequireContext()),
            template.Id,
            template.BuiltIn,
            displayMode,
            Model.Ai.HasKey,
            autoDisabled,
            Model.LiveNotes,
            Model.NotesInterval,
            namesKey);

        notesDirty = false;
        if (string.Equals(renderKey, lastNotesRenderKey, StringComparison.Ordinal))
            return;
        lastNotesRenderKey = renderKey;

        LiveNotesViewBuilder.Populate(
            RequireContext(),
            liveNotesContainer,
            n.Notes,
            startedAt,
            names,
            template.BuiltIn,
            Model.Ai.HasKey,
            autoDisabled,
            Model.LiveNotes,
            Model.NotesInterval,
            displayMode);
    }

    private void OnSpeakerClicked(LiveLineItem item)
    {
        if (!IsAdded || !item.Renamable || item.Voice is not int voice || item.SpeakerNumber is not int number)
            return;
        if (Model.LiveSessionId is not { } sessionId)
            return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        var body = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(8 * dp), (int)(20 * dp), (int)(4 * dp));

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("例如：张三、Daniel"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);

        var currentName = Model.Store.Snapshot(sessionId) is { } snap ? SpeakerLabels.NameOf(snap, voice) ?? "" : "";
        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = currentName,
            InputType = global::Android.Text.InputTypes.ClassText | global::Android.Text.InputTypes.TextVariationPersonName,
        };
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        var helper = new TextView(ctx)
        {
            Text = L.T("这场会议里这个人说的话都会显示这个名字，纪要里也会用它。")
                + " " + L.T("输入与已有发言人相同的名字会自动合并。"),
            TextSize = 12.5f,
        };
        helper.SetTextColor(new Color(ColorMuted));
        helper.SetLineSpacing(0f, 1.3f);
        helper.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(helper);

        var canEnroll = Model.CanEnrollVoice(sessionId, voice);
        var rememberCheck = new CheckBox(ctx)
        {
            Text = L.T("记住 TA 的声音（下次开会自动识别）"),
            Checked = canEnroll && !string.IsNullOrEmpty(currentName) && Model.Voices.HasName(currentName),
            Enabled = canEnroll,
            TextSize = 13f,
            Alpha = canEnroll ? 1f : 0.55f,
        };
        rememberCheck.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ink)));
        rememberCheck.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(10 * dp),
        };
        body.AddView(rememberCheck);

        if (!canEnroll)
        {
            var enrollHint = new TextView(ctx)
            {
                Text = L.T("历史会议未保存声纹特征，新版录制的会议可一键记住声纹"),
                TextSize = 11.5f,
            };
            enrollHint.SetTextColor(new Color(ColorFaint));
            enrollHint.SetLineSpacing(0f, 1.25f);
            enrollHint.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(2 * dp),
            };
            body.AddView(enrollHint);
        }

        activeDialog?.Dismiss();
        var builder = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.F("给「发言人 {0}」起个名字", number))!
            .SetView(body)!
            .SetPositiveButton(L.T("保存"), (_, _) =>
            {
                var name = input.Text?.Trim() ?? "";
                Model.RenameVoice(sessionId, voice, name);
                if (canEnroll && rememberCheck.Checked && name.Length > 0 && Model.EnrollVoice(sessionId, voice, name))
                    Model.Say(L.F("已记住「{0}」的声纹", name));
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!;

        if (item.HasName)
        {
            builder.SetNeutralButton(L.F("恢复为发言人 {0}", number), (_, _) =>
                Model.RenameVoice(sessionId, voice, ""));
        }

        activeDialog = builder.Show();
    }

    private void OnGlossaryLineClicked(string summary)
    {
        if (!IsAdded || string.IsNullOrEmpty(summary)) return;
        Model.Say(summary);
    }

    private void StartTickAndPulse()
    {
        if (tickRunnable == null)
        {
            tickRunnable = new Java.Lang.Runnable(() =>
            {
                if (!isStarted || !Model.IsListening) return;
                RenderClock();
                if (pendingEnd != null) RenderEndBanner();
                tickHandler.PostDelayed(tickRunnable!, 1000);
            });
            tickHandler.PostDelayed(tickRunnable, 1000);
        }

        if (liveDot != null && dotAnimator == null)
        {
            dotAnimator = ObjectAnimator.OfFloat(liveDot, "alpha", 1f, 0.28f)!;
            dotAnimator.SetDuration(900);
            dotAnimator.RepeatMode = ValueAnimatorRepeatMode.Reverse;
            dotAnimator.RepeatCount = ValueAnimator.Infinite;
            dotAnimator.Start();
            if (Model.IsPaused)
            {
                dotAnimator.Pause();
                liveDot.Alpha = 1f;
            }
        }
    }

    private void StopTickAndPulse()
    {
        CancelStartWatchdog();
        if (tickRunnable != null)
        {
            tickHandler.RemoveCallbacks(tickRunnable);
            tickRunnable.Dispose();
            tickRunnable = null;
        }

        if (dotAnimator != null)
        {
            dotAnimator.Cancel();
            dotAnimator.Dispose();
            dotAnimator = null;
        }

        if (liveDot != null) liveDot.Alpha = 1f;
    }

    private static GradientDrawable MakeRounded(int color, float radiusPx)
    {
        var d = new GradientDrawable();
        d.SetColor(color);
        d.SetCornerRadius(radiusPx);
        return d;
    }

    private static GradientDrawable MakeCircle(int color)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(color);
        return d;
    }

    // MARK: Inner Types

    private sealed record LiveLineItem(
        string Id,
        string Time,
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
        public bool Equals(LiveLineItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Time == other.Time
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

        public override int GetHashCode() => HashCode.Combine(Id, Time, Who, SpeakerColor, Src, FixesKey, Dst, Starred);
    }

    private sealed class LiveLineAdapter(
        Action<LiveLineItem> onSpeakerClick,
        Action<string> onGlossaryClick,
        Action<LiveLineItem> onStarClick) : RecyclerView.Adapter
    {
        private List<LiveLineItem> items = [];

        public override int ItemCount => items.Count;

        public List<LiveLineItem> SnapshotItems() => items;

        public void Submit(List<LiveLineItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new LineDiffCallback(items, next));
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public void SubmitWithDiff(List<LiveLineItem> next, DiffUtil.DiffResult diff)
        {
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_live_line, parent, false)!;
            return new LineViewHolder(view,
                pos => { if (pos >= 0 && pos < items.Count) onSpeakerClick(items[pos]); },
                onGlossaryClick,
                pos => { if (pos >= 0 && pos < items.Count) onStarClick(items[pos]); });
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is LineViewHolder vh && position >= 0 && position < items.Count)
            {
                vh.Bind(items[position]);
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
            private readonly TextView starBtn;
            private readonly GlossaryTextView srcText;
            private readonly TextView dstText;
            private readonly GradientDrawable accentBarBg;
            private readonly GradientDrawable speakerPillBg;
            private readonly GradientDrawable speakerBadgeBg;

            public LineViewHolder(View itemView, Action<int> onSpeakerPosClick, Action<string> onGlossaryClick, Action<int> onStarPosClick)
                : base(itemView)
            {
                accentBar = itemView.FindViewById<View>(Resource.Id.lineAccentBar)!;
                speakerPill = itemView.FindViewById<LinearLayout>(Resource.Id.lineSpeakerPill)!;
                speakerBadge = itemView.FindViewById<TextView>(Resource.Id.lineSpeakerBadge)!;
                speakerText = itemView.FindViewById<TextView>(Resource.Id.lineSpeakerText)!;
                speakerEditMark = itemView.FindViewById<TextView>(Resource.Id.lineSpeakerEditMark)!;
                timeText = itemView.FindViewById<TextView>(Resource.Id.lineTimeText)!;
                starBtn = itemView.FindViewById<TextView>(Resource.Id.lineStarBtn)!;
                srcText = itemView.FindViewById<GlossaryTextView>(Resource.Id.lineSrcText)!;
                dstText = itemView.FindViewById<TextView>(Resource.Id.lineDstText)!;

                var dp = itemView.Resources!.DisplayMetrics!.Density;
                (accentBarBg, speakerPillBg, speakerBadgeBg) = AndroidTokenHelpers.InitSpeakerChrome(accentBar, speakerPill, speakerBadge, dp);

                speakerPill.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onSpeakerPosClick(pos);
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
            }

            public void Bind(LiveLineItem item)
            {
                var ctx = ItemView.Context!;
                AndroidTokenHelpers.BindSpeakerChrome(
                    ctx, accentBarBg, speakerPillBg, speakerBadgeBg, speakerBadge, speakerText, speakerEditMark,
                    item.SpeakerColor, 0x28, item.IsMe, item.SpeakerNumber, item.Voice, item.Who);
                speakerPill.Clickable = item.Renamable;
                speakerPill.Focusable = item.Renamable;
                speakerEditMark.Visibility = item.Renamable ? ViewStates.Visible : ViewStates.Gone;

                timeText.Text = item.Time;
                starBtn.Text = item.Starred ? "★" : "☆";
                starBtn.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, item.Starred ? Resource.Color.flora_warn : Resource.Color.flora_night_faint)));

                srcText.SetTranscriptText(item.Src, item.Fixes);
                var hasFixes = !string.IsNullOrEmpty(srcText.FixesSummary);
                srcText.Clickable = hasFixes;
                srcText.Focusable = hasFixes;

                var hasDst = !string.IsNullOrEmpty(item.Dst);
                srcText.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, hasDst ? Resource.Color.flora_night_text : Resource.Color.flora_night_text_strong)));
                srcText.TextSize = hasDst ? 14.5f : 15f;

                if (hasDst)
                {
                    dstText.Text = item.Dst;
                    dstText.Visibility = ViewStates.Visible;
                }
                else
                {
                    dstText.Text = "";
                    dstText.Visibility = ViewStates.Gone;
                }
            }
        }

        internal sealed class LineDiffCallback(List<LiveLineItem> oldList, List<LiveLineItem> newList)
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

    private sealed class ScrollStateTracker(Action<int> onChanged, Action<int, int> onScrolled) : RecyclerView.OnScrollListener
    {
        public override void OnScrollStateChanged(RecyclerView recyclerView, int newState)
        {
            base.OnScrollStateChanged(recyclerView, newState);
            onChanged(newState);
        }

        public override void OnScrolled(RecyclerView recyclerView, int dx, int dy)
        {
            base.OnScrolled(recyclerView, dx, dy);
            onScrolled(dx, dy);
        }
    }

    private sealed class PermissionResultCallback(LiveFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result) => owner.HandlePermissionResult();
    }

    private sealed class SnapshotPickerCallback(LiveFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result) => owner.CompleteCapture(result as ActivityResult);
    }
}
