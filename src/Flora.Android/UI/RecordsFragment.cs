using System.Globalization;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.BottomSheet;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.ProgressIndicator;
using Google.Android.Material.TextField;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Audio;
using Flora.Localization;
using Flora.Speech;
using Fragment = AndroidX.Fragment.App.Fragment;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;
using Uri = Android.Net.Uri;

namespace Flora.App.UI;

/// Meeting library tab: full-text search, archive scope filtering, custom groups,
/// SAF session package import (.zip/.json), and reserved audio/video import entry point.
[Register("app.echonote.mobile.UI.RecordsFragment")]
public sealed class RecordsFragment : Fragment
{
    private const string StateScope = "records_scope";
    private const string StateGroup = "records_group";
    private const string StateQuery = "records_query";

    private const int ScopeActive = 0;
    private const int ScopeAll = 1;
    private const int ScopeArchived = 2;

    private const string GroupFilterAll = "";
    private const string GroupFilterUngrouped = "__ungrouped__";
    private const int SearchDebounceMs = 120;
    private const int LiveStoreThrottleMs = 450;
    private const int MaxImportPackageBytes = 32 * 1024 * 1024;

    private int ColorInk => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_ink);
    private int ColorMuted => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_muted);
    private int ColorFaint => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_faint);
    private int ColorLine => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_line);
    private int ColorGround => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_ground);
    private int ColorSurface => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_surface);
    private int ColorTabTrack => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_surface_alt);
    private int ColorPrimary => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_primary);
    private int ColorPrimarySoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_primary_soft);
    private int ColorOnAir => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_on_air);
    private int ColorOnAirSoft => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_on_air_soft);
    private int ColorWarn => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_warn);
    private int ColorDanger => AndroidTheme.ColorOf(RequireContext(), Resource.Color.flora_danger);

    private AndroidAppModel Model => FloraApplication.CurrentModel;

    /// Reserved hook for Plan 04 Task 2 (`AndroidMediaDecoder` offline audio/video import).
    public Action? OnImportMediaClicked { get; set; }

    private readonly Handler uiHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? searchDebounceRunnable;
    private Java.Lang.Runnable? storeRefreshRunnable;
    private long lastListRefreshMs;

    private ActivityResultLauncher? importPackageLauncher;
    private ActivityResultLauncher? importMediaLauncher;
    private AndroidX.AppCompat.App.AlertDialog? activeDialog;
    private BottomSheetDialog? activeBottomSheet;
    private AndroidX.AppCompat.App.AlertDialog? mediaImportDialog;
    private TextView? mediaImportFileText;
    private TextView? mediaImportStatusText;
    private TextView? mediaImportPercentText;
    private LinearProgressIndicator? mediaImportProgressBar;
    private Button? mediaImportCancelBtn;
    private PopupMenu? activePopup;

    // Views
    private TextView? headerTitleText;
    private TextView? headerCountText;
    private MaterialButton? todosBtn;
    private MaterialButton? importBtn;
    private LinearLayout? searchBox;
    private TextInputEditText? searchInput;
    private ImageButton? searchClearBtn;
    private LinearLayout? groupChip;
    private ImageView? groupChipIcon;
    private TextView? groupChipText;
    private ImageView? groupChipChevron;
    private ImageButton? groupClearBtn;
    private LinearLayout? scopeChip;
    private ImageView? scopeChipIcon;
    private TextView? scopeChipText;
    private ImageView? scopeChipChevron;
    private RecyclerView? recycler;
    private LinearLayoutManager? layoutManager;
    private SessionCardAdapter? adapter;
    private LinearLayout? mergeBar;
    private TextView? mergeCountText;
    private MaterialButton? mergeConfirmBtn;
    private MaterialButton? mergeCancelBtn;
    private View? emptyView;
    private TextView? emptyTitleText;
    private TextView? emptyHintText;

    private int archiveScope = ScopeActive;
    private string selectedGroupId = GroupFilterAll;
    private string searchQuery = "";
    private bool isStarted;
    private bool isImportingPackage;
    private bool suppressSearchChange;
    private bool mergeMode;
    private readonly HashSet<string> mergeCheckedIds = new(StringComparer.Ordinal);
    private List<SessionCardItem> currentItems = [];
    private int listRefreshVersion;
    private long adapterGeneration;
    private int lastSessionTotalCount = -1;
    private string? lastLiveSessionId;
    private int lastListScope = -1;
    private string lastListGroup = GroupFilterAll;
    private string lastListQuery = "";
    private string lastListLang = "";
    private bool lastMergeMode;

    public override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState != null)
        {
            archiveScope = Math.Clamp(savedInstanceState.GetInt(StateScope, ScopeActive), ScopeActive, ScopeArchived);
            selectedGroupId = savedInstanceState.GetString(StateGroup, GroupFilterAll) ?? GroupFilterAll;
            searchQuery = (savedInstanceState.GetString(StateQuery, "") ?? "").Trim();
        }

        importPackageLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new OpenDocumentResultCallback(this));
        importMediaLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new OpenMediaResultCallback(this));
    }

    public override View? OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState) =>
        inflater.Inflate(Resource.Layout.fragment_records, container, false);

    public override void OnViewCreated(View view, Bundle? savedInstanceState)
    {
        base.OnViewCreated(view, savedInstanceState);
        BindViews(view);
        StyleControls();
        SetupRecycler();
        WireEvents();

        if (!string.IsNullOrEmpty(searchQuery) && searchInput != null)
        {
            suppressSearchChange = true;
            searchInput.Text = searchQuery;
            suppressSearchChange = false;
        }
        UpdateSearchClearVisibility();
    }

    public override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        SubscribeEvents(true);
        RefreshAll();
        SyncMediaImportDialog();
    }

    public override void OnResume()
    {
        base.OnResume();
        if (isStarted)
        {
            RefreshAll();
            SyncMediaImportDialog();
        }
    }

    public override void OnStop()
    {
        isStarted = false;
        SubscribeEvents(false);
        CancelPendingRunnables();
        base.OnStop();
    }

    public override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateScope, archiveScope);
        outState.PutString(StateGroup, selectedGroupId);
        outState.PutString(StateQuery, searchQuery);
    }

    public override void OnDestroyView()
    {
        SubscribeEvents(false);
        CancelPendingRunnables();

        activePopup?.Dismiss();
        activePopup = null;
        activeBottomSheet?.Dismiss();
        activeBottomSheet = null;
        activeDialog?.Dismiss();
        activeDialog = null;
        DismissMediaImportDialog();

        headerTitleText = null;
        headerCountText = null;
        todosBtn = null;
        importBtn = null;
        searchBox = null;
        searchInput = null;
        searchClearBtn = null;
        groupChip = null;
        groupChipIcon = null;
        groupChipText = null;
        groupChipChevron = null;
        groupClearBtn = null;
        scopeChip = null;
        scopeChipIcon = null;
        scopeChipText = null;
        scopeChipChevron = null;
        recycler = null;
        layoutManager = null;
        adapter = null;
        mergeBar = null;
        mergeCountText = null;
        mergeConfirmBtn = null;
        mergeCancelBtn = null;
        emptyView = null;
        emptyTitleText = null;
        emptyHintText = null;

        base.OnDestroyView();
    }

    public void RefreshLocalization()
    {
        if (!IsAlive()) return;
        RefreshAll();
    }

    private void BindViews(View root)
    {
        headerTitleText = root.FindViewById<TextView>(Resource.Id.recordsHeaderTitle);
        headerCountText = root.FindViewById<TextView>(Resource.Id.recordsHeaderCount);
        todosBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsTodosBtn);
        importBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsImportBtn);
        searchBox = root.FindViewById<LinearLayout>(Resource.Id.recordsSearchBox);
        searchInput = root.FindViewById<TextInputEditText>(Resource.Id.recordsSearchInput);
        searchClearBtn = root.FindViewById<ImageButton>(Resource.Id.recordsSearchClearBtn);
        groupChip = root.FindViewById<LinearLayout>(Resource.Id.recordsGroupChip);
        groupChipIcon = root.FindViewById<ImageView>(Resource.Id.recordsGroupChipIcon);
        groupChipText = root.FindViewById<TextView>(Resource.Id.recordsGroupChipText);
        groupChipChevron = root.FindViewById<ImageView>(Resource.Id.recordsGroupChipChevron);
        groupClearBtn = root.FindViewById<ImageButton>(Resource.Id.recordsGroupClearBtn);
        scopeChip = root.FindViewById<LinearLayout>(Resource.Id.recordsScopeChip);
        scopeChipIcon = root.FindViewById<ImageView>(Resource.Id.recordsScopeChipIcon);
        scopeChipText = root.FindViewById<TextView>(Resource.Id.recordsScopeChipText);
        scopeChipChevron = root.FindViewById<ImageView>(Resource.Id.recordsScopeChipChevron);
        recycler = root.FindViewById<RecyclerView>(Resource.Id.recordsRecycler);
        mergeBar = root.FindViewById<LinearLayout>(Resource.Id.recordsMergeBar);
        mergeCountText = root.FindViewById<TextView>(Resource.Id.recordsMergeCountText);
        mergeConfirmBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsMergeConfirmBtn);
        mergeCancelBtn = root.FindViewById<MaterialButton>(Resource.Id.recordsMergeCancelBtn);
        emptyView = root.FindViewById<View>(Resource.Id.recordsEmptyView);
        emptyTitleText = root.FindViewById<TextView>(Resource.Id.recordsEmptyTitle);
        emptyHintText = root.FindViewById<TextView>(Resource.Id.recordsEmptyHint);
    }

    private void StyleControls()
    {
        var dp = Resources.DisplayMetrics!.Density;
        if (searchBox != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 12 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            searchBox.Background = bg;
        }
        if (groupClearBtn != null)
        {
            groupClearBtn.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 15 * dp);
            groupClearBtn.SetColorFilter(new Color(ColorPrimary));
        }
    }

    private void SetupRecycler()
    {
        if (recycler == null) return;
        layoutManager = new LinearLayoutManager(RequireContext());
        adapter = new SessionCardAdapter(OnSessionCardClicked, OnSessionMoreClicked, OnSessionCardLongPressed);
        recycler.SetLayoutManager(layoutManager);
        recycler.SetAdapter(adapter);
        if (recycler.GetItemAnimator() is SimpleItemAnimator animator)
        {
            animator.SupportsChangeAnimations = false;
        }
    }

    private void WireEvents()
    {
        if (todosBtn != null) todosBtn.Click += (_, _) => { if (IsAlive()) StartActivity(TodoCenterActivity.CreateIntent(RequireContext())); };
        if (importBtn != null) importBtn.Click += (_, _) => ShowImportMenu(importBtn);
        if (searchClearBtn != null) searchClearBtn.Click += (_, _) => ClearSearch();

        if (searchInput != null)
        {
            searchInput.TextChanged += (_, _) => OnSearchTextChanged();
            searchInput.EditorAction += (_, args) =>
            {
                if (args.ActionId == ImeAction.Search || args.ActionId == ImeAction.Done)
                {
                    HideKeyboard(searchInput);
                    CancelSearchDebounce();
                    RefreshSessionList();
                    args.Handled = true;
                }
            };
        }

        if (groupChip != null) groupChip.Click += (_, _) => ShowGroupBottomSheet();
        if (groupClearBtn != null) groupClearBtn.Click += (_, _) => SelectGroupFilter(GroupFilterAll);
        if (scopeChip != null) scopeChip.Click += (_, _) => ShowScopeMenu(scopeChip);
        if (mergeCancelBtn != null) mergeCancelBtn.Click += (_, _) => SetMergeMode(false);
        if (mergeConfirmBtn != null) mergeConfirmBtn.Click += (_, _) => ShowMergeConfirmDialog();
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.Store.Changed += OnStoreChanged;
            Model.StateChanged += OnModelStateChanged;
            MediaImportUpdated += OnMediaImportUpdated;
            MediaImportCompleted += OnMediaImportCompleted;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.Store.Changed -= OnStoreChanged;
            Model.StateChanged -= OnModelStateChanged;
            MediaImportUpdated -= OnMediaImportUpdated;
            MediaImportCompleted -= OnMediaImportCompleted;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshLocalization();
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshAll();
    });

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!IsAlive()) return;

        // Live meetings emit frequent store ticks; coalesce rapid ticks and update only the active card.
        var now = SystemClock.UptimeMillis();
        var elapsed = now - lastListRefreshMs;
        if (!Model.IsListening)
        {
            CancelStoreRefresh();
            RefreshAll();
            return;
        }
        if (elapsed >= LiveStoreThrottleMs)
        {
            CancelStoreRefresh();
            RefreshLiveTick();
            return;
        }

        if (storeRefreshRunnable != null) return;
        storeRefreshRunnable = new Java.Lang.Runnable(() =>
        {
            storeRefreshRunnable = null;
            if (IsAlive()) RefreshLiveTick();
        });
        uiHandler.PostDelayed(storeRefreshRunnable, Math.Max(50, LiveStoreThrottleMs - elapsed));
    });

    private void RefreshLiveTick()
    {
        if (!IsAlive() || adapter == null) return;
        lastListRefreshMs = SystemClock.UptimeMillis();

        var liveId = Model.Store.LiveId ?? Model.LiveSessionId;
        var allCount = Model.Store.All.Count;
        var lang = L.Language;
        var liveIndex = !string.IsNullOrEmpty(liveId) ? currentItems.FindIndex(c => c.Id == liveId) : -1;

        var canIncremental = !string.IsNullOrEmpty(liveId)
            && liveIndex >= 0
            && searchQuery.Length == 0
            && !mergeMode
            && !lastMergeMode
            && lastLiveSessionId == liveId
            && lastListScope == archiveScope
            && lastListGroup == selectedGroupId
            && lastListQuery.Length == 0
            && lastListLang == lang
            && allCount == lastSessionTotalCount;

        if (!canIncremental)
        {
            RefreshAll();
            return;
        }

        var store = Model.Store;
        var targetId = liveId!;
        var reqVer = ++listRefreshVersion;
        _ = Task.Run(() =>
        {
            var archived = store.IsArchived(targetId);
            var groupId = store.GroupOf(targetId);
            var groupName = groupId != null
                ? store.Groups.FirstOrDefault(g => g.Id == groupId)?.Name
                : null;
            var raw = store.Get(targetId);
            var updated = raw != null
                ? BuildCardItem(raw, targetId, groupName, archived, lang, "", showCheck: false, isChecked: false)
                : null;
            Model.Ui(() =>
            {
                if (!IsAlive() || adapter == null || reqVer != listRefreshVersion || L.Language != lang)
                    return;
                if (updated == null)
                {
                    RefreshAll();
                    return;
                }
                var idx = currentItems.FindIndex(c => c.Id == targetId);
                if (idx < 0)
                {
                    RefreshAll();
                    return;
                }
                if (!currentItems[idx].Equals(updated))
                {
                    currentItems[idx] = updated;
                    adapter.UpdateItem(idx, updated);
                    adapterGeneration++;
                }
            });
        });
    }

    private bool IsAlive() =>
        isStarted
        && IsAdded
        && View != null
        && Activity is { IsDestroyed: false, IsFinishing: false };

    private void RefreshAll()
    {
        if (!IsAlive()) return;
        lastListRefreshMs = SystemClock.UptimeMillis();
        RenderLocalizedLabels();
        RenderFilterChips();
        RefreshSessionList();
    }

    private void RenderLocalizedLabels()
    {
        if (headerTitleText != null) headerTitleText.Text = L.T("会议记录");
        if (importBtn != null)
        {
            importBtn.Text = isImportingPackage ? L.T("导入中…") : L.T("导入");
            importBtn.Enabled = !isImportingPackage;
        }
        if (searchInput != null) searchInput.Hint = L.T("搜索标题或内容");
        if (searchClearBtn != null) searchClearBtn.ContentDescription = L.T("清除搜索");
        if (groupClearBtn != null) groupClearBtn.ContentDescription = L.T("清除分组筛选");
    }

    private void SelectScope(int nextScope)
    {
        if (archiveScope == nextScope) return;
        archiveScope = nextScope;
        RenderFilterChips();
        RefreshSessionList();
    }

    private void RenderFilterChips()
    {
        var dp = Resources.DisplayMetrics!.Density;
        var groups = Model.Store.Groups;
        if (selectedGroupId != GroupFilterAll
            && selectedGroupId != GroupFilterUngrouped
            && !groups.Any(g => g.Id == selectedGroupId))
        {
            selectedGroupId = GroupFilterAll;
        }

        var groupFiltered = selectedGroupId != GroupFilterAll;
        var groupLabel = selectedGroupId switch
        {
            GroupFilterAll => L.T("全部会议"),
            GroupFilterUngrouped => L.T("未分组"),
            _ => groups.FirstOrDefault(g => g.Id == selectedGroupId)?.Name ?? L.T("全部会议"),
        };

        if (groupChip != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(groupFiltered ? ColorPrimarySoft : ColorSurface, 18 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(groupFiltered ? ColorPrimary : ColorLine));
            groupChip.Background = bg;
        }
        if (groupChipIcon != null) groupChipIcon.SetColorFilter(new Color(groupFiltered ? ColorPrimary : ColorMuted));
        if (groupChipText != null)
        {
            groupChipText.Text = groupLabel;
            groupChipText.SetTextColor(new Color(groupFiltered ? ColorPrimary : ColorInk));
        }
        if (groupChipChevron != null) groupChipChevron.SetColorFilter(new Color(groupFiltered ? ColorPrimary : ColorMuted));
        if (groupClearBtn != null) groupClearBtn.Visibility = groupFiltered ? ViewStates.Visible : ViewStates.Gone;

        var scopeFiltered = archiveScope != ScopeActive;
        var scopeLabel = archiveScope switch
        {
            ScopeAll => L.T("全部"),
            ScopeArchived => L.T("已归档"),
            _ => L.T("未归档"),
        };
        if (scopeChip != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(scopeFiltered ? ColorPrimarySoft : ColorSurface, 18 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(scopeFiltered ? ColorPrimary : ColorLine));
            scopeChip.Background = bg;
        }
        if (scopeChipIcon != null) scopeChipIcon.SetColorFilter(new Color(scopeFiltered ? ColorPrimary : ColorMuted));
        if (scopeChipText != null)
        {
            scopeChipText.Text = scopeLabel;
            scopeChipText.SetTextColor(new Color(scopeFiltered ? ColorPrimary : ColorMuted));
        }
        if (scopeChipChevron != null) scopeChipChevron.SetColorFilter(new Color(scopeFiltered ? ColorPrimary : ColorMuted));
    }

    private void ShowImportMenu(View anchor)
    {
        if (!IsAlive()) return;
        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        menu.Menu.Add(0, 1, 0, L.T("导入音视频"));
        menu.Menu.Add(0, 2, 1, L.T("导入 B 站链接"));
        menu.Menu.Add(0, 3, 2, L.T("导入会话"));
        menu.MenuItemClick += (_, args) =>
        {
            if (args.Item?.ItemId == 1) OnImportMediaButtonClicked();
            else if (args.Item?.ItemId == 2) ShowImportBilibiliLinkDialog();
            else if (args.Item?.ItemId == 3) LaunchImportPackagePicker();
        };
        activePopup = menu;
        menu.Show();
    }

    private void ShowScopeMenu(View anchor)
    {
        if (!IsAlive()) return;
        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        menu.Menu.Add(0, ScopeActive, 0, (archiveScope == ScopeActive ? "✓ " : "") + L.T("未归档"));
        menu.Menu.Add(0, ScopeAll, 1, (archiveScope == ScopeAll ? "✓ " : "") + L.T("全部"));
        menu.Menu.Add(0, ScopeArchived, 2, (archiveScope == ScopeArchived ? "✓ " : "") + L.T("已归档"));
        menu.MenuItemClick += (_, args) =>
        {
            if (args.Item != null) SelectScope(args.Item.ItemId);
        };
        activePopup = menu;
        menu.Show();
    }

    private void ShowGroupBottomSheet()
    {
        if (!IsAlive()) return;
        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);

        activeBottomSheet?.Dismiss();
        var sheet = new BottomSheetDialog(ctx);

        // Compute session counts under current archive scope so badges stay accurate.
        var allSessions = Model.Store.All;
        var scopedTotal = 0;
        var ungroupedCount = 0;
        var perGroupCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in allSessions)
        {
            var archived = Model.Store.IsArchived(raw.Id);
            if (!MatchesScope(archiveScope, archived)) continue;
            scopedTotal++;
            var gid = Model.Store.GroupOf(raw.Id);
            if (string.IsNullOrEmpty(gid)) ungroupedCount++;
            else perGroupCount[gid] = perGroupCount.TryGetValue(gid, out var c) ? c + 1 : 1;
        }

        var root = new LinearLayout(ctx)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        var sheetBg = new GradientDrawable();
        sheetBg.SetColor(ColorSurface);
        sheetBg.SetCornerRadii([20 * dp, 20 * dp, 20 * dp, 20 * dp, 0, 0, 0, 0]);
        root.Background = sheetBg;
        root.SetPadding(0, Dp(10), 0, Dp(18));

        // Drag handle pill
        var handle = new View(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(38), Dp(4))
            {
                Gravity = GravityFlags.CenterHorizontal,
                BottomMargin = Dp(12),
            },
            Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_line_strong), 2 * dp),
        };
        root.AddView(handle);

        // Sheet Header: Title + New Group button
        var headerRow = new LinearLayout(ctx)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        headerRow.SetGravity(GravityFlags.CenterVertical);
        headerRow.SetPadding(Dp(18), Dp(2), Dp(16), Dp(12));

        var sheetTitle = new TextView(ctx)
        {
            Text = L.T("会议分组"),
            TextSize = 17f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        sheetTitle.SetTypeface(null, TypefaceStyle.Bold);
        sheetTitle.SetTextColor(new Color(ColorInk));
        headerRow.AddView(sheetTitle);

        var newBtn = new TextView(ctx)
        {
            Text = "+ " + L.T("新建分组"),
            TextSize = 13f,
            Clickable = true,
            Focusable = true,
        };
        newBtn.SetTypeface(null, TypefaceStyle.Bold);
        newBtn.SetTextColor(new Color(ColorPrimary));
        newBtn.SetPadding(Dp(12), Dp(6), Dp(12), Dp(6));
        newBtn.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 10 * dp);
        newBtn.Click += (_, _) =>
        {
            sheet.Dismiss();
            ShowGroupNameDialog(editGroup: null, moveSessionId: null);
        };
        headerRow.AddView(newBtn);
        root.AddView(headerRow);

        var topDivider = new View(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))),
        };
        topDivider.SetBackgroundColor(new Color(ColorLine));
        root.AddView(topDivider);

        // Scrollable group list capped at 60% screen height
        var maxScrollHeight = (int)(Resources.DisplayMetrics.HeightPixels * 0.58f);
        var scroll = new ScrollView(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        var list = new LinearLayout(ctx)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        list.SetPadding(Dp(12), Dp(10), Dp(12), Dp(6));

        void AddRow(string label, int count, bool selected, SessionGroup? customGroup, Action onPick)
        {
            var row = new LinearLayout(ctx)
            {
                Orientation = Orientation.Horizontal,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
                {
                    BottomMargin = Dp(4),
                },
            };
            row.SetGravity(GravityFlags.CenterVertical);
            row.SetMinimumHeight(Dp(48));
            row.SetPadding(Dp(12), Dp(8), Dp(8), Dp(8));
            if (selected)
                row.Background = LiveNotesViewBuilder.MakeRounded(ColorPrimarySoft, 12 * dp);
            else
                row.Background = LiveNotesViewBuilder.MakeRounded(Color.Transparent, 12 * dp);

            var icon = new ImageView(ctx)
            {
                LayoutParameters = new LinearLayout.LayoutParams(Dp(19), Dp(19)) { RightMargin = Dp(12) },
            };
            icon.SetImageResource(Resource.Drawable.ic_records_folder);
            icon.SetColorFilter(new Color(selected ? ColorPrimary : ColorMuted));
            row.AddView(icon);

            var nameView = new TextView(ctx)
            {
                Text = label,
                TextSize = 14.5f,
                LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
            };
            nameView.SetSingleLine(true);
            nameView.Ellipsize = TextUtils.TruncateAt.End;
            nameView.SetTextColor(new Color(selected ? ColorPrimary : ColorInk));
            if (selected) nameView.SetTypeface(null, TypefaceStyle.Bold);
            row.AddView(nameView);

            var countBadge = new TextView(ctx)
            {
                Text = count.ToString(CultureInfo.InvariantCulture),
                TextSize = 12f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    LeftMargin = Dp(8),
                    RightMargin = customGroup != null ? Dp(4) : Dp(6),
                },
            };
            countBadge.SetPadding(Dp(8), Dp(2), Dp(8), Dp(2));
            countBadge.SetTextColor(new Color(selected ? ColorPrimary : ColorMuted));
            countBadge.Background = LiveNotesViewBuilder.MakeRounded(selected ? ColorSurface : ColorGround, 10 * dp);
            row.AddView(countBadge);

            if (selected)
            {
                var check = new ImageView(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(Dp(18), Dp(18)) { RightMargin = Dp(4) },
                };
                check.SetImageResource(Resource.Drawable.ic_records_check);
                check.SetColorFilter(new Color(ColorPrimary));
                row.AddView(check);
            }

            if (customGroup != null)
            {
                var more = new ImageButton(ctx)
                {
                    LayoutParameters = new LinearLayout.LayoutParams(Dp(34), Dp(34)),
                    ContentDescription = L.T("重命名分组"),
                };
                more.SetBackgroundColor(Color.Transparent);
                more.SetImageResource(Resource.Drawable.ic_more_vert);
                more.SetColorFilter(new Color(ColorMuted));
                more.SetPadding(Dp(7), Dp(7), Dp(7), Dp(7));
                more.SetScaleType(ImageView.ScaleType.FitCenter);
                more.Click += (_, _) =>
                {
                    var captured = customGroup;
                    ShowGroupActionsMenuInSheet(more, captured, sheet);
                };
                row.AddView(more);
            }

            row.Click += (_, _) =>
            {
                sheet.Dismiss();
                onPick();
            };
            list.AddView(row);
        }

        AddRow(L.T("全部会议"), scopedTotal, selectedGroupId == GroupFilterAll, customGroup: null,
            onPick: () => SelectGroupFilter(GroupFilterAll));
        AddRow(L.T("未分组"), ungroupedCount, selectedGroupId == GroupFilterUngrouped, customGroup: null,
            onPick: () => SelectGroupFilter(GroupFilterUngrouped));

        var midDivider = new View(ctx)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1)))
            {
                TopMargin = Dp(6),
                BottomMargin = Dp(10),
                LeftMargin = Dp(6),
                RightMargin = Dp(6),
            },
        };
        midDivider.SetBackgroundColor(new Color(ColorLine));
        list.AddView(midDivider);

        var sectionLabel = new TextView(ctx)
        {
            Text = L.T("我的分组"),
            TextSize = 12f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = Dp(10),
                BottomMargin = Dp(6),
            },
        };
        sectionLabel.SetTypeface(null, TypefaceStyle.Bold);
        sectionLabel.SetTextColor(new Color(ColorMuted));
        list.AddView(sectionLabel);

        var groups = Model.Store.Groups;
        if (groups.Count == 0)
        {
            var hint = new TextView(ctx)
            {
                Text = L.T("还没有自定义分组，点击右上角「新建分组」整理会议。"),
                TextSize = 13f,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
            };
            hint.SetTextColor(new Color(ColorFaint));
            hint.SetPadding(Dp(10), Dp(6), Dp(10), Dp(12));
            list.AddView(hint);
        }
        else
        {
            foreach (var group in groups)
            {
                var captured = group;
                var cnt = perGroupCount.TryGetValue(captured.Id, out var c) ? c : 0;
                AddRow(captured.Name, cnt, selectedGroupId == captured.Id, customGroup: captured,
                    onPick: () => SelectGroupFilter(captured.Id));
            }
        }

        scroll.AddView(list);
        root.AddView(scroll);

        sheet.SetContentView(root);
        if (sheet.Behavior != null)
        {
            sheet.Behavior.SkipCollapsed = true;
            sheet.Behavior.State = BottomSheetBehavior.StateExpanded;
        }
        root.Post(() =>
        {
            if (scroll.Height > maxScrollHeight)
            {
                var lp = scroll.LayoutParameters;
                if (lp != null)
                {
                    lp.Height = maxScrollHeight;
                    scroll.LayoutParameters = lp;
                }
            }
        });

        activeBottomSheet = sheet;
        sheet.Show();
        (root.Parent as View)?.SetBackgroundColor(Color.Transparent);
    }

    private void ShowGroupActionsMenuInSheet(View anchor, SessionGroup group, BottomSheetDialog sheet)
    {
        if (!IsAlive()) return;
        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        menu.Menu.Add(0, 1, 0, L.T("重命名分组"));
        menu.Menu.Add(0, 2, 1, L.T("删除分组"));

        menu.MenuItemClick += (_, args) =>
        {
            sheet.Dismiss();
            var latestGroup = Model.Store.Groups.FirstOrDefault(g => g.Id == group.Id);
            if (latestGroup == null)
            {
                ShowToast(L.T("会议或分组已变更，请重新选择。"));
                RefreshAll();
                return;
            }

            if (args.Item?.ItemId == 1)
                ShowGroupNameDialog(editGroup: latestGroup, moveSessionId: null);
            else if (args.Item?.ItemId == 2)
                OnDeleteGroupClicked(latestGroup);
        };

        activePopup = menu;
        menu.Show();
    }

    private void SelectGroupFilter(string groupId)
    {
        if (selectedGroupId == groupId) return;
        selectedGroupId = groupId;
        RenderFilterChips();
        RefreshSessionList();
    }

    private void OnSearchTextChanged()
    {
        if (suppressSearchChange) return;
        searchQuery = searchInput?.Text?.Trim() ?? "";
        UpdateSearchClearVisibility();

        CancelSearchDebounce();
        if (searchQuery.Length == 0)
        {
            RefreshSessionList();
            return;
        }

        searchDebounceRunnable = new Java.Lang.Runnable(() =>
        {
            searchDebounceRunnable = null;
            if (IsAlive()) RefreshSessionList();
        });
        uiHandler.PostDelayed(searchDebounceRunnable, SearchDebounceMs);
    }

    private void ClearSearch()
    {
        CancelSearchDebounce();
        searchQuery = "";
        if (searchInput != null)
        {
            suppressSearchChange = true;
            searchInput.Text = "";
            suppressSearchChange = false;
        }
        UpdateSearchClearVisibility();
        RefreshSessionList();
    }

    private void UpdateSearchClearVisibility()
    {
        if (searchClearBtn == null) return;
        var hasText = !string.IsNullOrEmpty(searchInput?.Text);
        searchClearBtn.Visibility = hasText ? ViewStates.Visible : ViewStates.Gone;
    }

    private void RefreshSessionList()
    {
        if (!IsAlive() || adapter == null) return;

        UpdateMergeBar();

        var store = Model.Store;
        var allSessions = store.All.ToList();
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.Ordinal);
        var liveId = store.LiveId ?? Model.LiveSessionId;
        var query = searchQuery;
        var scope = archiveScope;
        var groupFilter = selectedGroupId;
        var isMergeMode = mergeMode;
        var checkedIds = isMergeMode ? mergeCheckedIds.ToHashSet(StringComparer.Ordinal) : null;
        var lang = L.Language;
        var totalCount = allSessions.Count;
        var reqVer = ++listRefreshVersion;
        var oldSnapshot = adapter.SnapshotItems();
        var expectedGen = adapterGeneration;

        _ = Task.Run(() =>
        {
            var filtered = new List<SessionCardItem>();
            foreach (var raw in allSessions)
            {
                var archived = store.IsArchived(raw.Id);
                if (!MatchesScope(scope, archived)) continue;

                var groupId = store.GroupOf(raw.Id);
                if (!MatchesGroup(groupFilter, groupId)) continue;

                var isLive = raw.Id == liveId;
                var groupName = groupId != null && groupNames.TryGetValue(groupId, out var name) ? name : null;
                var showCheck = isMergeMode && !isLive;
                var isChecked = showCheck && checkedIds != null && checkedIds.Contains(raw.Id);

                var card = BuildCardItem(raw, liveId, groupName, archived, lang, query, showCheck, isChecked);
                if (card != null) filtered.Add(card);
            }

            var diff = DiffUtil.CalculateDiff(new SessionCardAdapter.CardDiffCallback(oldSnapshot, filtered));
            Model.Ui(() =>
            {
                if (!IsAlive() || adapter == null || reqVer != listRefreshVersion || L.Language != lang)
                    return;

                lastSessionTotalCount = totalCount;
                lastLiveSessionId = liveId;
                lastListScope = scope;
                lastListGroup = groupFilter;
                lastListQuery = query;
                lastListLang = lang;
                lastMergeMode = isMergeMode;

                currentItems = filtered;
                if (expectedGen == adapterGeneration)
                    adapter.SubmitWithDiff(filtered, diff);
                else
                    adapter.Submit(filtered);
                adapterGeneration++;

                if (headerCountText != null)
                {
                    headerCountText.Text = L.F("{0} 场会议", filtered.Count);
                }

                UpdateEmptyState(filtered.Count == 0, query);
            });
        });
    }

    private SessionCardItem? BuildCardItem(
        Session raw,
        string? liveId,
        string? groupName,
        bool archived,
        string lang,
        string query,
        bool showCheck,
        bool isChecked)
    {
        var isLive = raw.Id == liveId;
        if (query.Length == 0 && Model.Store.GetSummary(raw.Id) is { } summary)
        {
            var localizedTitle = summary.Renamed && !string.IsNullOrWhiteSpace(summary.Title)
                ? summary.Title
                : (summary.DisplayTitle is { Length: > 0 } dt ? dt : LocalizedDisplayTitle(raw));
            var localStart = summary.StartedAt.ToLocalTime();
            var when = LocalizedWhen(localStart);
            var clock = TranscriptExport.Clock(summary.Duration.TotalSeconds);
            var countPart = summary.SpeakerCount > 0
                ? L.F("发言人 · {0} 人", summary.SpeakerCount)
                : L.F("{0} 句", summary.LineCount);
            var meta = $"{when} · {clock} · {countPart}";
            var preview = summary.Preview?.Trim() ?? "";
            return new SessionCardItem(
                summary.Id,
                localizedTitle,
                meta,
                preview,
                groupName,
                isLive,
                archived,
                lang,
                showCheck,
                isChecked);
        }

        var session = Model.Store.Snapshot(raw.Id) ?? raw;
        var title = LocalizedDisplayTitle(session);
        if (query.Length > 0
            && !SessionSearch.Matches(session, query)
            && !title.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var startLocal = session.StartedAt.ToLocalTime();
        var whenText = LocalizedWhen(startLocal);
        var clockText = TranscriptExport.Clock(session.Duration.TotalSeconds);
        var speakerCount = SpeakerLabels.ShownCount(session.Lines);
        var countText = speakerCount > 0
            ? L.F("发言人 · {0} 人", speakerCount)
            : L.F("{0} 句", session.Lines.Count);
        var metaText = $"{whenText} · {clockText} · {countText}";
        var previewText = BuildPreviewText(session);
        return new SessionCardItem(
            session.Id,
            title,
            metaText,
            previewText,
            groupName,
            isLive,
            archived,
            lang,
            showCheck,
            isChecked);
    }

    private static bool MatchesScope(int scope, bool archived) => scope switch
    {
        ScopeAll => true,
        ScopeArchived => archived,
        _ => !archived,
    };

    private static bool MatchesGroup(string groupFilter, string? groupId) => groupFilter switch
    {
        GroupFilterAll => true,
        GroupFilterUngrouped => string.IsNullOrEmpty(groupId),
        _ => groupId == groupFilter,
    };

    private static string BuildPreviewText(Session session)
    {
        if (session.Notes is { IsEmpty: false } written)
        {
            var names = SpeakerLabels.Names(session);
            if (!string.IsNullOrWhiteSpace(written.Summary))
                return SpeakerLabels.WithNames(written.Summary.Trim(), names);

            var firstTopic = written.Topics.FirstOrDefault(t =>
                !string.IsNullOrWhiteSpace(t.Summary) || !string.IsNullOrWhiteSpace(t.Title));
            if (firstTopic != null)
            {
                var topicText = !string.IsNullOrWhiteSpace(firstTopic.Summary) ? firstTopic.Summary : firstTopic.Title;
                return SpeakerLabels.WithNames(topicText.Trim(), names);
            }
        }

        var firstLine = session.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Src));
        if (firstLine != null)
            return firstLine.Src.Trim();

        return "";
    }

    private void UpdateEmptyState(bool isEmpty, string query)
    {
        if (emptyView == null || recycler == null) return;
        emptyView.Visibility = isEmpty ? ViewStates.Visible : ViewStates.Gone;
        recycler.Visibility = isEmpty ? ViewStates.Gone : ViewStates.Visible;
        if (!isEmpty) return;

        if (emptyTitleText != null)
        {
            emptyTitleText.Text = query.Length > 0
                ? L.T("没有匹配的会议")
                : selectedGroupId != GroupFilterAll && selectedGroupId != GroupFilterUngrouped
                    ? L.T("这个分组还没有会议")
                    : archiveScope == ScopeArchived
                        ? L.T("暂无已归档会议")
                        : L.T("还没有会议记录");
        }

        if (emptyHintText != null)
        {
            emptyHintText.Text = query.Length > 0
                || archiveScope != ScopeActive
                || selectedGroupId != GroupFilterAll
                ? L.T("试试其他关键词，或调整分组与归档范围。")
                : L.T("在「会议」页签开始录音，或从上方导入会话。");
        }
    }

    // MARK: Navigation & Card Actions

    private void SetMergeMode(bool enabled, string? precheckId = null)
    {
        mergeMode = enabled;
        mergeCheckedIds.Clear();
        var liveId = Model.Store.LiveId ?? Model.LiveSessionId;
        if (enabled && !string.IsNullOrEmpty(precheckId) && precheckId != liveId)
            mergeCheckedIds.Add(precheckId);
        RefreshSessionList();
    }

    private void UpdateMergeBar()
    {
        if (mergeBar == null) return;
        var liveId = Model.Store.LiveId ?? Model.LiveSessionId;
        mergeCheckedIds.RemoveWhere(id => id == liveId || Model.Store.Get(id) == null);
        mergeBar.Visibility = mergeMode ? ViewStates.Visible : ViewStates.Gone;
        if (mergeCountText != null) mergeCountText.Text = L.F("已选 {0} 场", mergeCheckedIds.Count);
        if (mergeCancelBtn != null) mergeCancelBtn.Text = L.T("取消");
        if (mergeConfirmBtn != null)
        {
            mergeConfirmBtn.Text = L.T("合并");
            mergeConfirmBtn.Enabled = mergeCheckedIds.Count >= 2;
        }
    }

    private void ShowMergeConfirmDialog()
    {
        if (!IsAlive()) return;
        var liveId = Model.Store.LiveId ?? Model.LiveSessionId;
        var ids = mergeCheckedIds.Where(id => id != liveId && Model.Store.Get(id) != null).ToList();
        if (ids.Count < 2) return;

        SessionMergePreview preview;
        try { preview = Model.Store.ComputeMergePreview(ids); }
        catch
        {
            ShowToast(L.T("合并失败，请检查所选会议状态后重试。"));
            return;
        }

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;
        int Dp(float v) => (int)Math.Round(v * dp);

        var scroll = new ScrollView(ctx);
        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(20), Dp(12), Dp(20), Dp(4));
        scroll.AddView(body);

        var summary = new TextView(ctx)
        {
            Text = L.F("将按时间顺序拼接为 1 场完整会议（共 {0} 句逐字稿）。", preview.TotalLines),
            TextSize = 13f,
        };
        summary.SetTextColor(new Color(ColorMuted));
        body.AddView(summary);

        var listBox = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        listBox.Background = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
        listBox.SetPadding(Dp(12), Dp(8), Dp(12), Dp(8));
        var listLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        listLp.SetMargins(0, Dp(10), 0, Dp(10));
        listBox.LayoutParameters = listLp;
        for (var i = 0; i < preview.Sources.Count; i++)
        {
            var src = preview.Sources[i];
            var rowTv = new TextView(ctx)
            {
                Text = $"{i + 1}. {src.Title}（{src.StartedAt.ToLocalTime():MM-dd HH:mm} · {L.F("{0} 句", src.LineCount)}）",
                TextSize = 12.5f,
            };
            rowTv.SetTextColor(new Color(ColorInk));
            if (i > 0) rowTv.SetPadding(0, Dp(4), 0, 0);
            listBox.AddView(rowTv);
        }
        body.AddView(listBox);

        var titleLabel = new TextView(ctx) { Text = L.T("合并后的会议标题"), TextSize = 12f };
        titleLabel.SetTextColor(new Color(ColorMuted));
        titleLabel.SetTypeface(null, TypefaceStyle.Bold);
        body.AddView(titleLabel);

        var titleInput = new EditText(ctx) { Text = preview.SuggestedTitle, TextSize = 14f };
        titleInput.SetSingleLine(true);
        body.AddView(titleInput);

        var spNote = preview.TotalSpeakers == 0
            ? L.T("发言人处理：当前记录未包含多发言人标签。")
            : preview.MatchedSpeakerCount > 0
                ? L.F("发言人对齐：共 {0} 位发言人，其中 {1} 位已按姓名或声纹自动合并；其余未匹配发言人将各自保留独立编号，防止串号。", preview.TotalSpeakers, preview.MatchedSpeakerCount)
                : L.F("发言人防串号：共 {0} 位发言人，不同片段中未命名的发言人将自动错开编号，合并后可在「发言人」面板中随时改名合并。", preview.TotalSpeakers);
        var spTv = new TextView(ctx) { Text = spNote, TextSize = 12f };
        spTv.SetTextColor(new Color(ColorMuted));
        spTv.SetPadding(0, Dp(8), 0, Dp(8));
        body.AddView(spTv);

        var hasAi = Model.Ai.HasKey;
        var autoNotesCheck = new CheckBox(ctx)
        {
            Text = hasAi
                ? L.T("合并后立即生成完整 AI 纪要")
                : L.T("合并后立即生成完整 AI 纪要（需先在设置中配置 AI 服务）"),
            Checked = hasAi && ids.All(id => Model.Store.Get(id)?.AutomaticNotesDisabled == false),
            Enabled = hasAi,
            TextSize = 12.5f,
        };
        autoNotesCheck.SetTextColor(new Color(hasAi ? ColorInk : ColorMuted));
        body.AddView(autoNotesCheck);

        var warnTv = new TextView(ctx)
        {
            Text = L.T("提示：合并后原有多条片段将被删除且不可撤销；原局部纪要会清空，合并完成后可重新生成完整纪要。") +
                (ids.Any(id => Model.Store.Get(id)?.HasAudio == true)
                    ? "\n" + L.T("合并会删除原录音。需要保留时，请先导出 WAV。") : ""),
            TextSize = 12f,
        };
        warnTv.SetTextColor(new Color(ColorWarn));
        body.AddView(warnTv);

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.F("合并 {0} 场会议记录", preview.Sources.Count))!
            .SetView(scroll)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetPositiveButton(L.T("确认合并"), (_, _) =>
            {
                try
                {
                    var chosen = string.IsNullOrWhiteSpace(titleInput.Text) ? preview.SuggestedTitle : titleInput.Text.Trim();
                    var merged = Model.Store.MergeSessions(ids, chosen);
                    SetMergeMode(false);
                    RefreshAll();
                    if (autoNotesCheck.Checked && Model.Ai.HasKey && merged.Lines.Count > 0)
                    {
                        Model.Notes.Generate(merged.Id);
                        ShowToast(L.F("已合并 {0} 场会议，正在生成完整 AI 纪要…", ids.Count));
                        StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), merged.Id, ""));
                    }
                    else
                    {
                        ShowToast(L.F("已合并 {0} 场会议，可点击「生成纪要」整理完整纪要", ids.Count));
                    }
                }
                catch
                {
                    ShowToast(L.T("合并失败，请检查所选会议状态后重试。"));
                }
            })!
            .Create();
        activeDialog.Show();
    }

    private void OnSessionCardClicked(SessionCardItem item)
    {
        if (!IsAlive()) return;
        if (mergeMode)
        {
            if (item.IsLive)
            {
                ShowToast(L.T("录制中的会议无法合并"));
                return;
            }
            if (!mergeCheckedIds.Add(item.Id)) mergeCheckedIds.Remove(item.Id);
            RefreshSessionList();
            return;
        }
        StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), item.Id, searchQuery));
    }

    private void OnSessionCardLongPressed(SessionCardItem item)
    {
        if (mergeMode || !IsAlive()) return;
        var session = Model.Store.Snapshot(item.Id);
        if (session == null)
        {
            RefreshAll();
            return;
        }
        ShowSessionLongPressMenu(session);
    }

    private void ShowSessionLongPressMenu(Session session)
    {
        if (!IsAlive()) return;
        var isLive = session.Id == (Model.Store.LiveId ?? Model.LiveSessionId);
        var isArchived = Model.Store.IsArchived(session.Id);

        var actions = new List<(string Label, Action Run)>();
        if (!isLive)
        {
            actions.Add((L.T("多选合并"), () => SetMergeMode(true, precheckId: session.Id)));
        }
        actions.Add((L.T("打开会议"), () => StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), session.Id, searchQuery))));
        actions.Add((L.T("移动到分组"), () => ShowMoveToGroupDialog(session)));
        if (!isLive)
        {
            actions.Add((isArchived ? L.T("恢复") : L.T("归档"), () =>
                TryStoreAction(
                    () => Model.Store.SetArchived(session.Id, !isArchived),
                    invalidOpFallback: L.T("会议结束后可归档"))));
            actions.Add((L.T("删除整场会议"), () => ShowDeleteSessionDialog(session)));
        }

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(LocalizedDisplayTitle(session))!
            .SetItems(actions.Select(a => a.Label).ToArray(), (_, args) =>
            {
                if (args.Which >= 0 && args.Which < actions.Count)
                    actions[args.Which].Run();
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void OnSessionMoreClicked(View anchor, SessionCardItem item)
    {
        if (!IsAlive()) return;
        var session = Model.Store.Snapshot(item.Id);
        if (session == null)
        {
            RefreshAll();
            return;
        }

        activePopup?.Dismiss();
        var menu = new PopupMenu(RequireContext(), anchor);
        var isLive = session.Id == (Model.Store.LiveId ?? Model.LiveSessionId);
        var isArchived = Model.Store.IsArchived(session.Id);

        if (!isLive)
        {
            if (mergeMode && mergeCheckedIds.Count >= 2 && mergeCheckedIds.Contains(session.Id))
                menu.Menu.Add(0, 10, 0, L.F("合并已选的 {0} 场会议…", mergeCheckedIds.Count));
            else
                menu.Menu.Add(0, 11, 0, L.T("选择并合并会议…"));
            if (!Model.IsListening)
                menu.Menu.Add(0, 12, 1, L.T("继续此会议"));
        }
        menu.Menu.Add(0, 1, 2, L.T("移动到分组"));
        var archiveItem = menu.Menu.Add(0, 2, 3, isArchived ? L.T("恢复") : L.T("归档"))!;
        archiveItem.SetEnabled(!isLive);
        var deleteItem = menu.Menu.Add(0, 3, 4, L.T("删除"))!;
        deleteItem.SetEnabled(!isLive);

        menu.MenuItemClick += (_, args) =>
        {
            switch (args.Item?.ItemId)
            {
                case 10:
                    ShowMergeConfirmDialog();
                    break;
                case 11:
                    if (!mergeMode) SetMergeMode(true, precheckId: session.Id);
                    else { mergeCheckedIds.Add(session.Id); RefreshSessionList(); }
                    break;
                case 12:
                    if (!Model.IsListening)
                    {
                        (Activity as MainActivity)?.SelectTab(Resource.Id.nav_meeting);
                        _ = Model.ResumeMeeting(RequireContext(), session.Id);
                    }
                    break;
                case 1:
                    ShowMoveToGroupDialog(session);
                    break;
                case 2:
                    if (isLive)
                    {
                        ShowToast(L.T("会议结束后可归档"));
                        return;
                    }
                    TryStoreAction(
                        () => Model.Store.SetArchived(session.Id, !isArchived),
                        invalidOpFallback: L.T("会议结束后可归档"));
                    break;
                case 3:
                    if (isLive)
                    {
                        ShowToast(L.T("录制中的会议无法删除"));
                        return;
                    }
                    ShowDeleteSessionDialog(session);
                    break;
            }
        };

        activePopup = menu;
        menu.Show();
    }

    private void ShowMoveToGroupDialog(Session session)
    {
        if (!IsAlive()) return;

        var groups = Model.Store.Groups;
        var currentGroupId = Model.Store.GroupOf(session.Id);

        var labels = new List<string>(groups.Count + 2)
        {
            "＋ " + L.T("新建分组"),
            (currentGroupId == null ? "✓ " : "") + L.T("未分组"),
        };
        foreach (var group in groups)
        {
            labels.Add((currentGroupId == group.Id ? "✓ " : "") + group.Name);
        }

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("移动到分组"))!
            .SetItems(labels.ToArray(), (_, args) =>
            {
                var idx = args.Which;
                if (idx == 0)
                {
                    ShowGroupNameDialog(editGroup: null, moveSessionId: session.Id);
                }
                else if (idx == 1)
                {
                    TryStoreAction(() => Model.Store.MoveToGroup(session.Id, null));
                }
                else if (idx >= 2 && idx - 2 < groups.Count)
                {
                    TryStoreAction(() => Model.Store.MoveToGroup(session.Id, groups[idx - 2].Id));
                }
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    private void ShowDeleteSessionDialog(Session session)
    {
        if (!IsAlive()) return;
        activeDialog?.Dismiss();
        activeDialog = DeleteMeetingDialog.Show(RequireContext(), Model, session.Id, LocalizedDisplayTitle(session));
    }

    // MARK: Group Management

    private void OnDeleteGroupClicked(SessionGroup group)
    {
        if (!IsAlive()) return;

        // If the group still holds meetings (including archived ones), DeleteGroup throws InvalidOperationException.
        if (Model.Store.GroupHasMeetings(group.Id))
        {
            try
            {
                Model.Store.DeleteGroup(group.Id);
                if (selectedGroupId == group.Id) selectedGroupId = GroupFilterAll;
                RefreshAll();
            }
            catch (InvalidOperationException)
            {
                ShowGroupNotEmptyDialog();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                ShowStoreActionError(ex);
            }
            return;
        }

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("删除分组"))!
            .SetMessage(L.F("删除分组「{0}」？", group.Name))!
            .SetPositiveButton(L.T("删除"), (_, _) =>
            {
                try
                {
                    Model.Store.DeleteGroup(group.Id);
                    if (selectedGroupId == group.Id) selectedGroupId = GroupFilterAll;
                    RefreshAll();
                }
                catch (InvalidOperationException)
                {
                    ShowGroupNotEmptyDialog();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    ShowStoreActionError(ex);
                }
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();

        activeDialog = dialog;
        dialog?.GetButton((int)DialogButtonType.Positive)?.SetTextColor(new Color(ColorDanger));
    }

    private void ShowGroupNotEmptyDialog()
    {
        if (!IsAlive()) return;
        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(RequireContext())
            .SetTitle(L.T("删除分组"))!
            .SetMessage(L.T("请先移出或删除分组内的会议（含归档）。"))!
            .SetPositiveButton(L.T("知道了"), (_, _) => { })!
            .Show();
    }

    private void ShowGroupNameDialog(SessionGroup? editGroup, string? moveSessionId)
    {
        if (!IsAlive()) return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;
        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(10 * dp), (int)(20 * dp), (int)(4 * dp));

        var inputLayout = new TextInputLayout(ctx)
        {
            Hint = L.T("分组名称"),
            PlaceholderText = L.T("例如：项目周会、客户沟通"),
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        inputLayout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);

        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = editGroup?.Name ?? "",
            InputType = InputTypes.ClassText,
        };
        input.SetFilters([new InputFilterLengthFilter(80)]);
        input.SetSingleLine(true);
        input.SetSelectAllOnFocus(true);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        var errorText = new TextView(ctx)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        errorText.SetTextColor(new Color(ColorWarn));
        errorText.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(errorText);

        if (moveSessionId != null)
        {
            var helper = new TextView(ctx)
            {
                Text = L.T("新建后将会议移入此分组。"),
                TextSize = 12.5f,
            };
            helper.SetTextColor(new Color(ColorMuted));
            helper.LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = (int)(8 * dp),
            };
            body.AddView(helper);
        }

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(editGroup == null ? L.T("新建分组") : L.T("重命名分组"))!
            .SetView(body)!
            .SetPositiveButton(editGroup == null ? L.T("创建分组") : L.T("保存"), (_, _) => { })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show()!;

        activeDialog = dialog;

        // Override positive click after Show() so validation failures keep the dialog open inline.
        var saveBtn = dialog.GetButton((int)DialogButtonType.Positive);
        if (saveBtn != null)
        {
            saveBtn.Click += (_, _) =>
            {
                var value = input.Text?.Trim() ?? "";
                string? failure = value.Length == 0
                    ? L.T("请输入分组名称")
                    : Model.Store.Groups.Any(g =>
                        g.Id != editGroup?.Id && string.Equals(g.Name, value, StringComparison.OrdinalIgnoreCase))
                        ? L.T("分组名称已存在")
                        : null;

                if (failure == null)
                {
                    try
                    {
                        if (editGroup == null)
                        {
                            var created = Model.Store.CreateGroup(value, moveSessionId);
                            if (moveSessionId == null)
                                ShowToast(L.F("已创建分组「{0}」", created.Name));
                        }
                        else
                        {
                            Model.Store.RenameGroup(editGroup.Id, value);
                        }
                        dialog.Dismiss();
                        RefreshAll();
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        failure = ex is IOException or UnauthorizedAccessException
                            ? L.T("保存失败，请检查数据目录的写入权限后重试。")
                            : L.T("会议或分组已变更，请重新选择。");
                    }
                }

                errorText.Text = failure;
                errorText.Visibility = ViewStates.Visible;
            };
        }
    }

    // MARK: Import Session Package (.zip / session.json) & Offline Media Import

    private static readonly object mediaImportGate = new();
    private static MediaImportState? activeMediaImport;
    private static event Action? MediaImportUpdated;
    private static event Action<string>? MediaImportCompleted;

    private static bool HasActiveMediaImport()
    {
        lock (mediaImportGate) return activeMediaImport != null;
    }

    private void OnImportMediaButtonClicked()
    {
        if (OnImportMediaClicked != null)
        {
            OnImportMediaClicked.Invoke();
            return;
        }
        LaunchImportMediaFlow();
    }

    private void LaunchImportMediaFlow()
    {
        if (!CheckCanImportMedia() || importMediaLauncher == null) return;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "audio/*", "video/*" });

        try
        {
            importMediaLauncher.Launch(intent);
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("无法打开文件选择器"));
        }
    }

    private void HandleOpenMediaResult(ActivityResult result)
    {
        if (result.ResultCode != (int)Android.App.Result.Ok) return;
        var uri = result.Data?.Data;
        if (uri == null || !CheckCanImportMedia()) return;
        BeginMediaImport(uri);
    }

    private bool CheckCanImportMedia()
    {
        if (!IsAlive()) return false;
        if (Model.IsListening)
        {
            ShowToast(L.T("请先结束当前会议再导入音视频"));
            return false;
        }
        if (MeetingForegroundService.IsBusy || HasActiveMediaImport())
        {
            ShowToast(L.T("当前有后台任务正在处理，请稍后再试"));
            return false;
        }
        if (!Model.ModelsReady)
        {
            ShowToast(L.T("请先完成识别模型下载"));
            if (Activity is MainActivity main) main.OpenSetup();
            else StartActivity(new Intent(RequireContext(), typeof(SetupActivity)));
            return false;
        }
        return true;
    }

    /// Entry point for external Android Share / Open-With intents routed from `MainActivity`.
    /// Takes ownership of `preopenedAfd` / `preopenedFd` and always closes them if rejected or after decoding completes.
    public void ImportSharedMedia(AssetFileDescriptor? preopenedAfd, ParcelFileDescriptor? preopenedFd, string title)
    {
        if (preopenedAfd == null && preopenedFd == null) return;
        if (!CheckCanImportMedia())
        {
            DisposeAfdQuietly(preopenedAfd);
            DisposeFdQuietly(preopenedFd);
            return;
        }
        BeginMediaImport(uri: null, preopenedAfd: preopenedAfd, preopenedFd: preopenedFd, preopenedTitle: title);
    }

    /// Entry point for shared Bilibili links (ACTION_SEND text/plain) or manually pasted Bilibili URLs.
    public void ImportBilibiliLink(string linkOrShareText)
    {
        if (!BilibiliAudio.TryExtractReference(linkOrShareText, out _))
        {
            ShowToast(L.T("未检测到有效的 B 站视频链接"));
            return;
        }
        if (!CheckCanImportMedia()) return;
        BeginMediaImport(uri: null, bilibiliLinkText: linkOrShareText.Trim());
    }

    private void ShowImportBilibiliLinkDialog()
    {
        if (!CheckCanImportMedia()) return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;
        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(12 * dp), (int)(20 * dp), (int)(4 * dp));

        var inputLayout = new TextInputLayout(ctx)
        {
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
            Hint = L.T("粘贴 B 站视频链接或分享文案"),
        };
        inputLayout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);

        var initialText = TryReadClipboardBilibiliLink(ctx) ?? "";
        var input = new TextInputEditText(inputLayout.Context!)
        {
            Text = initialText,
            InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine,
        };
        input.SetMinLines(2);
        input.SetMaxLines(4);
        if (initialText.Length > 0)
            input.SetSelection(initialText.Length);
        inputLayout.AddView(input);
        body.AddView(inputLayout);

        var errorText = new TextView(ctx)
        {
            TextSize = 12.5f,
            Visibility = ViewStates.Gone,
        };
        errorText.SetTextColor(new Color(ColorWarn));
        errorText.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(errorText);

        var helper = new TextView(ctx)
        {
            Text = L.T("支持 B 站公开视频链接、b23.tv 短链或直接从 B 站分享到拾声。"),
            TextSize = 12.5f,
        };
        helper.SetTextColor(new Color(ColorMuted));
        helper.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(8 * dp),
        };
        body.AddView(helper);

        activeDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("导入 B 站视频"))!
            .SetView(body)!
            .SetPositiveButton(L.T("开始导入"), (_, _) => { })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show()!;

        activeDialog = dialog;

        var startBtn = dialog.GetButton((int)DialogButtonType.Positive);
        if (startBtn != null)
        {
            startBtn.Click += (_, _) =>
            {
                var value = input.Text?.Trim() ?? "";
                if (!BilibiliAudio.TryExtractReference(value, out _))
                {
                    errorText.Text = L.T("未检测到有效的 B 站视频链接");
                    errorText.Visibility = ViewStates.Visible;
                    return;
                }
                errorText.Visibility = ViewStates.Gone;
                HideKeyboard(input);
                dialog.Dismiss();
                ImportBilibiliLink(value);
            };
        }
    }

    private static string? TryReadClipboardBilibiliLink(Context ctx)
    {
        try
        {
            var clipboard = ctx.GetSystemService(Context.ClipboardService) as Android.Content.ClipboardManager;
            var clip = clipboard?.PrimaryClip;
            if (clip == null || clip.ItemCount <= 0) return null;
            var text = clip.GetItemAt(0)?.CoerceToText(ctx)?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(text) && BilibiliAudio.TryExtractReference(text, out _))
                return text;
        }
        catch
        {
            // Clipboard access can be restricted when unfocused; ignore cleanly.
        }
        return null;
    }

    private static void DisposeAfdQuietly(AssetFileDescriptor? afd)
    {
        if (afd == null) return;
        try { afd.Close(); } catch { }
        try { afd.Dispose(); } catch { }
    }

    private static void DisposeFdQuietly(ParcelFileDescriptor? fd)
    {
        if (fd == null) return;
        try { fd.Close(); } catch { }
        try { fd.Dispose(); } catch { }
    }

    private void BeginMediaImport(
        Uri? uri,
        AssetFileDescriptor? preopenedAfd = null,
        ParcelFileDescriptor? preopenedFd = null,
        string? preopenedTitle = null,
        string? bilibiliLinkText = null)
    {
        var appCtx = RequireContext().ApplicationContext!;
        var previewTitle = !string.IsNullOrWhiteSpace(bilibiliLinkText)
            ? L.T("导入 B 站视频")
            : !string.IsNullOrWhiteSpace(preopenedTitle)
                ? preopenedTitle.Trim()
                : uri != null
                    ? AndroidMediaDecoder.ResolveTitle(appCtx, uri)
                    : L.T("导入音视频");
        var state = new MediaImportState(previewTitle);

        lock (mediaImportGate)
        {
            if (activeMediaImport != null)
            {
                state.DisposeCts();
                DisposeAfdQuietly(preopenedAfd);
                DisposeFdQuietly(preopenedFd);
                ShowToast(L.T("当前有后台任务正在处理，请稍后再试"));
                return;
            }
            activeMediaImport = state;
        }

        SyncMediaImportDialog();

        var ownedAfd = preopenedAfd;
        var ownedFd = preopenedFd;
        var model = Model;
        var accepted = MeetingForegroundService.RunBackgroundTask(
            appCtx,
            !string.IsNullOrWhiteSpace(bilibiliLinkText) ? L.T("导入 B 站视频") : L.T("导入音视频"),
            async (fgsProgress, fgsToken) =>
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(fgsToken, state.Token);
                var ct = linkedCts.Token;
                var cacheDir = appCtx.CacheDir?.AbsolutePath ?? Path.GetTempPath();
                var tempWav = Path.Combine(cacheDir, $"flora-import-{Guid.NewGuid():N}.wav");
                string? tempDownloadedAudio = null;
                try
                {
                    ct.ThrowIfCancellationRequested();

                    var afdToOpen = Interlocked.Exchange(ref ownedAfd, null);
                    var fdToOpen = Interlocked.Exchange(ref ownedFd, null);

                    string title;
                    double duration;
                    double activeSec;
                    double lastActiveSec;

                    if (!string.IsNullOrWhiteSpace(bilibiliLinkText))
                    {
                        state.Update(L.T("正在解析 B 站视频…"), indeterminate: true, progress: 0, model);
                        fgsProgress.Report(-1);

                        var downloadProgress = new InlineProgress<double>(value =>
                        {
                            var clamped = Math.Clamp(value, 0.0, 1.0);
                            state.Update(L.T("正在下载 B 站音频…"), indeterminate: false, progress: clamped, model);
                            fgsProgress.Report(clamped);
                        });

                        var downloaded = await BilibiliAudio.DownloadAudioAsync(
                            bilibiliLinkText,
                            cacheDir,
                            downloadProgress,
                            ct);
                        tempDownloadedAudio = downloaded.FilePath;
                        state.SetTitle(downloaded.Title, model);
                        state.Update(L.T("正在解码音频…"), indeterminate: true, progress: 0, model);
                        fgsProgress.Report(-1);

                        (title, duration, activeSec, lastActiveSec) = AndroidMediaDecoder.DecodeToWav(
                            downloaded.FilePath,
                            downloaded.Title,
                            tempWav,
                            ct);
                        try { File.Delete(downloaded.FilePath); } catch { }
                        tempDownloadedAudio = null;
                    }
                    else
                    {
                        state.Update(L.T("正在准备识别模型…"), indeterminate: true, progress: 0, model);
                        fgsProgress.Report(-1);

                        // Stage 1: Decode the full audio track to a local 16 kHz mono WAV at full native speed
                        // and immediately close MediaCodec + source file descriptors before SenseVoice begins.
                        (title, duration, activeSec, lastActiveSec) = afdToOpen != null
                            ? AndroidMediaDecoder.DecodeToWav(afdToOpen, previewTitle, tempWav, ct)
                            : fdToOpen != null
                                ? AndroidMediaDecoder.DecodeToWav(fdToOpen, previewTitle, tempWav, ct)
                                : uri != null
                                    ? AndroidMediaDecoder.DecodeToWav(appCtx, uri, tempWav, ct)
                                    : throw new InvalidOperationException(L.T("文件没有可识别的音轨"));
                        if (afdToOpen != null) DisposeFdQuietly(fdToOpen);
                        state.SetTitle(title, model);

                        if (MediaImport.LooksPartiallyCached(duration, activeSec, lastActiveSec))
                        {
                            var shouldContinue = await ConfirmContinuePartiallyCachedAsync(model, duration, lastActiveSec, ct);
                            if (!shouldContinue)
                            {
                                state.RequestCancel();
                                throw new System.OperationCanceledException(ct);
                            }
                        }
                    }

                    if (!await model.EnsureEnginesAsync() || model.Recognizer == null)
                        throw new InvalidOperationException(L.T("识别模型加载失败"));
                    ct.ThrowIfCancellationRequested();

                    state.Update(L.T("正在识别音轨…"), indeterminate: false, progress: 0, model);
                    fgsProgress.Report(0);

                    var combinedProgress = new InlineProgress<double>(value =>
                    {
                        var clamped = Math.Clamp(value, 0.0, 1.0);
                        state.Update(L.T("正在识别音轨…"), indeterminate: false, progress: clamped, model);
                        fgsProgress.Report(clamped);
                    });

                    // Stage 2: Feed the already-decoded local WAV deterministically into MediaImport.
                    // Pass saveAudioWavPath: null because tempWav is already our complete local audio file.
                    Session recognized;
                    using (var source = new Pcm16WavSource(tempWav))
                    {
                        recognized = await MediaImport.Recognize(
                            title,
                            duration,
                            source,
                            model.Recognizer,
                            model.Models,
                            model.Settings.SpeakerVoices,
                            combinedProgress,
                            ct,
                            saveAudioWavPath: null);
                    }

                    recognized.TemplateId = model.Settings.DefaultTemplateId;
                    ct.ThrowIfCancellationRequested();

                    var importedId = model.Store.Import(recognized);
                    if (File.Exists(tempWav) && new FileInfo(tempWav).Length > 44)
                    {
                        var dst = Path.Combine(model.Store.SessionFolder(importedId), "audio.wav");
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                            try
                            {
                                File.Move(tempWav, dst, overwrite: true);
                            }
                            catch (IOException)
                            {
                                // Fallback across filesystems when atomic rename is unsupported.
                                File.Copy(tempWav, dst, overwrite: true);
                                try { File.Delete(tempWav); } catch { }
                            }
                            model.Store.SetHasAudio(importedId, true);
                        }
                        catch (Exception ex)
                        {
                            // Archiving failure never blocks an already-imported meeting; remove any partial file and keep paths out of logs.
                            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                            Log.Debug($"import: audio archive skipped ({ex.GetType().Name})");
                        }
                    }
                    Log.Debug($"import: media completed ({duration:F1}s, {recognized.Lines.Count} lines)");
                    CompleteMediaImportSuccess(model, state, importedId, LocalizedDisplayTitle(recognized));
                }
                catch (System.OperationCanceledException)
                {
                    Log.Debug("import: media canceled");
                    CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
                }
                catch (Exception ex) when (state.IsCanceled || fgsToken.IsCancellationRequested)
                {
                    Log.Debug($"import: media canceled ({ex.GetType().Name})");
                    CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
                }
                catch (Exception ex)
                {
                    Log.Debug($"import: media failed ({ex.GetType().Name})");
                    CompleteMediaImportOutcome(model, state, ResolveSafeImportErrorMessage(ex));
                }
                finally
                {
                    DisposeAfdQuietly(Interlocked.Exchange(ref ownedAfd, null));
                    DisposeFdQuietly(Interlocked.Exchange(ref ownedFd, null));
                    try { if (!string.IsNullOrEmpty(tempDownloadedAudio) && File.Exists(tempDownloadedAudio)) File.Delete(tempDownloadedAudio); } catch { }
                    try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
                    state.DisposeCts();
                }
            },
            onCancel: () =>
            {
                DisposeAfdQuietly(Interlocked.Exchange(ref ownedAfd, null));
                DisposeFdQuietly(Interlocked.Exchange(ref ownedFd, null));
                state.RequestCancel();
                CompleteMediaImportOutcome(model, state, L.T("已取消导入"));
            });
        if (!accepted)
        {
            DisposeAfdQuietly(Interlocked.Exchange(ref ownedAfd, null));
            DisposeFdQuietly(Interlocked.Exchange(ref ownedFd, null));
            state.DisposeCts();
            CompleteMediaImportOutcome(model, state, null);
        }
    }

    private Task<bool> ConfirmContinuePartiallyCachedAsync(
        AndroidAppModel model,
        double totalSeconds,
        double lastActiveSeconds,
        CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var totalClock = TranscriptExport.Clock(totalSeconds);
        var activeClock = TranscriptExport.Clock(lastActiveSeconds);

        model.Ui(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }
            if (!IsAlive() || Activity is not { IsFinishing: false, IsDestroyed: false } act)
            {
                model.Say(L.F("检测到后半段纯静音（仅前 {0} 有声），建议先保存完整视频后再导入", activeClock));
                tcs.TrySetResult(true);
                return;
            }

            activeDialog?.Dismiss();
            var dialog = new MaterialAlertDialogBuilder(act)
                .SetTitle(L.T("视频可能未完整缓存"))!
                .SetMessage(L.F("检测到该音视频后半段为纯静音（总长 {0}，仅前 {1} 有声），可能是微信等应用尚未完整缓存原视频，建议先在原应用中「保存视频」到相册后再导入。", totalClock, activeClock))!
                .SetCancelable(false)!
                .SetPositiveButton(L.T("取消导入"), (_, _) => tcs.TrySetResult(false))!
                .SetNegativeButton(L.T("仅识别前段"), (_, _) => tcs.TrySetResult(true))!
                .Create();
            activeDialog = dialog;

            var reg = ct.Register(() => model.Ui(() =>
            {
                try { dialog.Dismiss(); } catch { }
                tcs.TrySetCanceled(ct);
            }));
            dialog.DismissEvent += (_, _) =>
            {
                reg.Dispose();
                if (ReferenceEquals(activeDialog, dialog)) activeDialog = null;
                // If dismissed unexpectedly (e.g. Activity destroyed), fail safe by canceling instead of hanging.
                tcs.TrySetResult(false);
            };
            dialog.Show();
        });

        return tcs.Task;
    }

    private static string ResolveSafeImportErrorMessage(Exception ex)
    {
        if (ex is BilibiliAudioException bili)
            return bili.Message;

        if (ex is System.Net.Http.HttpRequestException)
            return L.T("B 站音频下载失败，请检查网络后重试");

        if (ex is InvalidOperationException)
        {
            var msg = ex.Message;
            if (msg == L.T("文件没有可识别的音轨")
                || msg == L.T("文件中未识别到语音")
                || msg == L.T("无法解码该音视频文件")
                || msg == L.T("识别模型加载失败")
                || msg == L.T("语音检测模型加载失败")
                || msg.StartsWith(L.T("识别出错："), StringComparison.Ordinal))
            {
                return msg;
            }
        }

        if (ex is Java.IO.FileNotFoundException
            or FileNotFoundException
            or Java.Lang.SecurityException
            or UnauthorizedAccessException)
        {
            return L.T("无法读取所选文件，请重新选择");
        }

        return L.T("导入失败");
    }

    private static void CompleteMediaImportSuccess(
        AndroidAppModel model,
        MediaImportState state,
        string importedId,
        string displayTitle)
    {
        if (!state.TryMarkCompleted()) return;
        ClearActiveMediaImport(state);
        model.Ui(() =>
        {
            model.Say(L.F("已导入「{0}」", displayTitle));
            MediaImportUpdated?.Invoke();
            MediaImportCompleted?.Invoke(importedId);
        });
    }

    private static void CompleteMediaImportOutcome(
        AndroidAppModel model,
        MediaImportState state,
        string? toastMessage)
    {
        if (!state.TryMarkCompleted()) return;
        ClearActiveMediaImport(state);
        model.Ui(() =>
        {
            if (!string.IsNullOrWhiteSpace(toastMessage)) model.Say(toastMessage);
            MediaImportUpdated?.Invoke();
        });
    }

    private static void ClearActiveMediaImport(MediaImportState state)
    {
        lock (mediaImportGate)
        {
            if (ReferenceEquals(activeMediaImport, state))
                activeMediaImport = null;
        }
    }

    private void OnMediaImportUpdated() => Model.Ui(() =>
    {
        if (IsAlive()) SyncMediaImportDialog();
    });

    private void OnMediaImportCompleted(string importedId) => Model.Ui(() =>
    {
        if (!IsAlive()) return;
        DismissMediaImportDialog();
        RevealImportedSession(importedId);
        StartActivity(SessionDetailActivity.CreateIntent(RequireContext(), importedId));
    });

    private void SyncMediaImportDialog()
    {
        if (!IsAlive()) return;

        MediaImportSnapshot? snapshot;
        lock (mediaImportGate)
        {
            snapshot = activeMediaImport?.Snapshot();
        }

        if (snapshot == null)
        {
            DismissMediaImportDialog();
            return;
        }

        EnsureMediaImportDialogCreated();
        if (mediaImportFileText != null) mediaImportFileText.Text = snapshot.FileTitle;
        if (mediaImportStatusText != null)
        {
            mediaImportStatusText.Text = snapshot.IsCanceling ? L.T("正在取消…") : snapshot.StatusText;
        }

        var permille = (int)Math.Round(Math.Clamp(snapshot.Progress, 0.0, 1.0) * 1000.0);
        if (mediaImportPercentText != null)
        {
            if (snapshot.IsIndeterminate)
            {
                mediaImportPercentText.Text = "";
                mediaImportPercentText.Visibility = ViewStates.Gone;
            }
            else
            {
                mediaImportPercentText.Text = $"{(int)Math.Round(Math.Clamp(snapshot.Progress, 0.0, 1.0) * 100.0)}%";
                mediaImportPercentText.Visibility = ViewStates.Visible;
            }
        }

        if (mediaImportProgressBar != null)
        {
            if (mediaImportProgressBar.Indeterminate != snapshot.IsIndeterminate)
            {
                // Material BaseProgressIndicator throws if Indeterminate changes while visible.
                mediaImportProgressBar.Visibility = ViewStates.Invisible;
                mediaImportProgressBar.Indeterminate = snapshot.IsIndeterminate;
                mediaImportProgressBar.Visibility = ViewStates.Visible;
            }
            if (!snapshot.IsIndeterminate)
            {
                mediaImportProgressBar.SetProgressCompat(permille, animated: permille > 0);
            }
        }

        if (mediaImportCancelBtn != null)
        {
            mediaImportCancelBtn.Enabled = !snapshot.IsCanceling;
            mediaImportCancelBtn.Text = L.T("取消");
        }
    }

    private void EnsureMediaImportDialogCreated()
    {
        if (mediaImportDialog is { IsShowing: true }) return;

        var ctx = RequireContext();
        var dp = Resources.DisplayMetrics!.Density;

        var body = new LinearLayout(ctx) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(22 * dp), (int)(12 * dp), (int)(22 * dp), (int)(6 * dp));

        var fileText = new TextView(ctx)
        {
            TextSize = 14.5f,
        };
        fileText.SetSingleLine(true);
        fileText.Ellipsize = TextUtils.TruncateAt.Middle;
        fileText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        fileText.SetTextColor(new Color(ColorInk));
        body.AddView(fileText);

        var statusRow = new LinearLayout(ctx) { Orientation = Orientation.Horizontal };
        statusRow.SetGravity(GravityFlags.CenterVertical);
        statusRow.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(12 * dp),
        };

        var statusText = new TextView(ctx)
        {
            TextSize = 13f,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        statusText.SetTextColor(new Color(ColorMuted));
        statusRow.AddView(statusText);

        var percentText = new TextView(ctx)
        {
            TextSize = 13f,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent,
                ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = (int)(12 * dp),
            },
        };
        percentText.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        percentText.SetTextColor(new Color(ColorPrimary));
        statusRow.AddView(percentText);
        body.AddView(statusRow);

        var progressBar = new LinearProgressIndicator(ctx)
        {
            Max = 1000,
            Indeterminate = true,
            TrackThickness = (int)(8 * dp),
            TrackCornerRadius = (int)(4 * dp),
            TrackColor = ColorPrimarySoft,
        };
        progressBar.SetIndicatorColor(ColorPrimary);
        progressBar.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(10 * dp),
        };
        body.AddView(progressBar);

        var dialog = new MaterialAlertDialogBuilder(ctx)
            .SetTitle(L.T("导入音视频"))!
            .SetView(body)!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .SetCancelable(false)!
            .Show()!;
        dialog.SetCanceledOnTouchOutside(false);

        var cancelBtn = dialog.GetButton((int)DialogButtonType.Negative);
        if (cancelBtn != null)
        {
            cancelBtn.Click += (_, _) =>
            {
                MediaImportState? current;
                lock (mediaImportGate) current = activeMediaImport;
                if (current == null)
                {
                    DismissMediaImportDialog();
                    return;
                }
                current.RequestCancel();
                SyncMediaImportDialog();
            };
        }

        mediaImportDialog = dialog;
        mediaImportFileText = fileText;
        mediaImportStatusText = statusText;
        mediaImportPercentText = percentText;
        mediaImportProgressBar = progressBar;
        mediaImportCancelBtn = cancelBtn;
    }

    private void DismissMediaImportDialog()
    {
        try { mediaImportDialog?.Dismiss(); } catch { }
        mediaImportDialog = null;
        mediaImportFileText = null;
        mediaImportStatusText = null;
        mediaImportPercentText = null;
        mediaImportProgressBar = null;
        mediaImportCancelBtn = null;
    }

    private void RevealImportedSession(string importedId)
    {
        if (archiveScope == ScopeArchived)
            archiveScope = ScopeActive;
        if (selectedGroupId != GroupFilterAll && selectedGroupId != GroupFilterUngrouped)
            selectedGroupId = GroupFilterAll;
        if (!string.IsNullOrEmpty(searchQuery))
        {
            searchQuery = "";
            if (searchInput != null)
            {
                suppressSearchChange = true;
                searchInput.Text = "";
                suppressSearchChange = false;
            }
            UpdateSearchClearVisibility();
        }

        RefreshAll();

        var index = currentItems.FindIndex(item => item.Id == importedId);
        if (index >= 0)
            layoutManager?.ScrollToPositionWithOffset(index, 0);
    }

    private void LaunchImportPackagePicker()
    {
        if (!IsAlive() || isImportingPackage || importPackageLauncher == null) return;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/zip", "application/json", "*/*" });

        try
        {
            importPackageLauncher.Launch(intent);
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("无法打开文件选择器"));
        }
    }

    private void HandleOpenDocumentResult(ActivityResult result)
    {
        if (result.ResultCode != (int)Android.App.Result.Ok) return;
        var uri = result.Data?.Data;
        if (uri == null) return;
        _ = ImportPackageFromUriAsync(uri);
    }

    private async Task ImportPackageFromUriAsync(Uri uri)
    {
        if (!IsAlive() || isImportingPackage) return;

        var appCtx = RequireContext().ApplicationContext!;
        var fileName = ResolveDocumentFileName(appCtx, uri);

        isImportingPackage = true;
        RenderLocalizedLabels();

        try
        {
            var ext = Path.GetExtension(fileName);
            if (!string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Unsupported session package format: {ext}");
            }

            var importedId = await Task.Run(() =>
            {
                using var input = appCtx.ContentResolver?.OpenInputStream(uri)
                    ?? throw new IOException("Unable to open selected document stream.");
                using var buffered = ReadBoundedPackageStream(input, MaxImportPackageBytes);
                return SessionPackage.ImportFromStream(Model.Store, buffered, fileName);
            });

            if (!IsAlive()) return;

            var imported = Model.Store.Snapshot(importedId);
            RevealImportedSession(importedId);

            ShowToast(L.F("已导入「{0}」", imported != null ? LocalizedDisplayTitle(imported) : fileName));
        }
        catch (InvalidDataException)
        {
            Log.Debug("import: invalid session package");
            if (IsAlive()) ShowToast(L.T("导入失败：请选择有效的 .zip 会话包或 session.json 文件"));
        }
        catch (Exception ex)
        {
            Log.Debug($"import: failed {ex.GetType().Name}");
            if (IsAlive()) ShowToast(L.T("导入失败"));
        }
        finally
        {
            isImportingPackage = false;
            if (IsAlive()) RenderLocalizedLabels();
        }
    }

    private static string ResolveDocumentFileName(Context ctx, Uri uri)
    {
        string? name = null;
        try
        {
            using var cursor = ctx.ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            if (cursor != null && cursor.MoveToFirst())
            {
                var col = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                if (col >= 0 && !cursor.IsNull(col))
                    name = cursor.GetString(col);
            }
        }
        catch
        {
            // Fall back to URI segment inspection.
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            var segment = uri.LastPathSegment;
            if (!string.IsNullOrWhiteSpace(segment))
            {
                var slash = segment.LastIndexOf('/');
                name = slash >= 0 && slash + 1 < segment.Length ? segment[(slash + 1)..] : segment;
            }
        }

        name = string.IsNullOrWhiteSpace(name) ? "session" : name.Trim();

        if (string.IsNullOrEmpty(Path.GetExtension(name)))
        {
            var mime = ctx.ContentResolver?.GetType(uri)?.ToLowerInvariant() ?? "";
            if (mime.Contains("zip")) name += ".zip";
            else if (mime.Contains("json")) name += ".json";
        }

        return name;
    }

    private static MemoryStream ReadBoundedPackageStream(Stream input, int maxBytes)
    {
        var buffered = new MemoryStream();
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException("Session package exceeds maximum supported size.");
                buffered.Write(buffer, 0, read);
            }
            buffered.Position = 0;
            return buffered;
        }
        catch
        {
            buffered.Dispose();
            throw;
        }
    }

    // MARK: Helpers

    private void TryStoreAction(Action action, string? invalidOpFallback = null)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException) when (!string.IsNullOrEmpty(invalidOpFallback))
        {
            ShowToast(invalidOpFallback!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            ShowStoreActionError(ex);
        }
    }

    private void ShowStoreActionError(Exception ex)
    {
        var msg = ex is IOException or UnauthorizedAccessException
            ? L.T("保存失败，请检查数据目录的写入权限后重试。")
            : L.T("会议或分组已变更，请重新选择。");
        ShowToast(msg);
    }

    private void CancelPendingRunnables()
    {
        listRefreshVersion++;
        CancelSearchDebounce();
        CancelStoreRefresh();
    }

    private void CancelSearchDebounce()
    {
        if (searchDebounceRunnable == null) return;
        uiHandler.RemoveCallbacks(searchDebounceRunnable);
        searchDebounceRunnable = null;
    }

    private void CancelStoreRefresh()
    {
        if (storeRefreshRunnable == null) return;
        uiHandler.RemoveCallbacks(storeRefreshRunnable);
        storeRefreshRunnable = null;
    }

    private void HideKeyboard(View target)
    {
        var imm = Context?.GetSystemService(Context.InputMethodService) as InputMethodManager;
        imm?.HideSoftInputFromWindow(target.WindowToken, HideSoftInputFlags.None);
    }

    private void ShowToast(string message)
    {
        if (!IsAlive() || string.IsNullOrWhiteSpace(message)) return;
        Toast.MakeText(RequireContext(), message, ToastLength.Long)?.Show();
    }

    private static string LocalizedWhen(DateTime localStart)
    {
        var culture = CultureInfo.GetCultureInfo(L.Language);
        if (L.Language is "zh-CN" or "zh-TW")
        {
            var pattern = localStart.Year == DateTime.Now.Year ? "M月d日 HH:mm" : "yyyy年M月d日 HH:mm";
            return localStart.ToString(pattern, culture);
        }
        return localStart.ToString("g", culture);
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

    // MARK: Inner Types

    private sealed record SessionCardItem(
        string Id,
        string Title,
        string Meta,
        string Preview,
        string? GroupName,
        bool IsLive,
        bool IsArchived,
        string Language,
        bool ShowCheck = false,
        bool IsChecked = false)
    {
        public bool Equals(SessionCardItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Title == other.Title
                && Meta == other.Meta
                && Preview == other.Preview
                && GroupName == other.GroupName
                && IsLive == other.IsLive
                && IsArchived == other.IsArchived
                && Language == other.Language
                && ShowCheck == other.ShowCheck
                && IsChecked == other.IsChecked;
        }

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Id);
            hc.Add(Title);
            hc.Add(Meta);
            hc.Add(Preview);
            hc.Add(GroupName);
            hc.Add(IsLive);
            hc.Add(IsArchived);
            hc.Add(Language);
            hc.Add(ShowCheck);
            hc.Add(IsChecked);
            return hc.ToHashCode();
        }
    }

    private sealed class SessionCardAdapter(
        Action<SessionCardItem> onCardClick,
        Action<View, SessionCardItem> onMoreClick,
        Action<SessionCardItem> onLongPress) : RecyclerView.Adapter
    {
        private List<SessionCardItem> items = [];

        public override int ItemCount => items.Count;

        public List<SessionCardItem> SnapshotItems() => new(items);

        public void Submit(List<SessionCardItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new CardDiffCallback(items, next));
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public void SubmitWithDiff(List<SessionCardItem> next, DiffUtil.DiffResult diff)
        {
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public void UpdateItem(int index, SessionCardItem item)
        {
            if (index < 0 || index >= items.Count) return;
            items[index] = item;
            NotifyItemChanged(index);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_session_card, parent, false)!;
            return new CardViewHolder(
                view,
                pos => { if (pos >= 0 && pos < items.Count) onCardClick(items[pos]); },
                (anchor, pos) => { if (pos >= 0 && pos < items.Count) onMoreClick(anchor, items[pos]); },
                pos => { if (pos >= 0 && pos < items.Count) onLongPress(items[pos]); });
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is CardViewHolder vh && position >= 0 && position < items.Count)
            {
                vh.Bind(items[position]);
            }
        }

        private sealed class CardViewHolder : RecyclerView.ViewHolder
        {
            private readonly MaterialCardView card;
            private readonly CheckBox checkBox;
            private readonly TextView titleText;
            private readonly TextView metaText;
            private readonly ImageButton moreBtn;
            private readonly TextView previewText;
            private readonly LinearLayout badgesRow;
            private readonly LinearLayout liveBadge;
            private readonly View liveDot;
            private readonly TextView liveText;
            private readonly TextView groupBadge;
            private readonly TextView archivedBadge;

            public CardViewHolder(
                View itemView,
                Action<int> onPosClick,
                Action<View, int> onMorePosClick,
                Action<int> onLongPress)
                : base(itemView)
            {
                card = itemView.FindViewById<MaterialCardView>(Resource.Id.sessionCard)!;
                checkBox = itemView.FindViewById<CheckBox>(Resource.Id.sessionCardCheck)!;
                titleText = itemView.FindViewById<TextView>(Resource.Id.sessionCardTitle)!;
                metaText = itemView.FindViewById<TextView>(Resource.Id.sessionCardMeta)!;
                moreBtn = itemView.FindViewById<ImageButton>(Resource.Id.sessionCardMoreBtn)!;
                previewText = itemView.FindViewById<TextView>(Resource.Id.sessionCardPreview)!;
                badgesRow = itemView.FindViewById<LinearLayout>(Resource.Id.sessionCardBadgesRow)!;
                liveBadge = itemView.FindViewById<LinearLayout>(Resource.Id.sessionCardLiveBadge)!;
                liveDot = itemView.FindViewById<View>(Resource.Id.sessionCardLiveDot)!;
                liveText = itemView.FindViewById<TextView>(Resource.Id.sessionCardLiveText)!;
                groupBadge = itemView.FindViewById<TextView>(Resource.Id.sessionCardGroupBadge)!;
                archivedBadge = itemView.FindViewById<TextView>(Resource.Id.sessionCardArchivedBadge)!;

                var dp = itemView.Resources!.DisplayMetrics!.Density;
                var ctx = itemView.Context!;
                liveBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_on_air_soft), 10 * dp);
                liveDot.Background = LiveNotesViewBuilder.MakeCircle(AndroidTheme.ColorOf(ctx, Resource.Color.flora_on_air));
                groupBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft), 10 * dp);
                archivedBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_surface_alt), 10 * dp);

                card.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onPosClick(pos);
                };

                card.LongClick += (_, args) =>
                {
                    args.Handled = true;
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onLongPress(pos);
                };

                moreBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onMorePosClick(moreBtn, pos);
                };
            }

            public void Bind(SessionCardItem item)
            {
                checkBox.Visibility = item.ShowCheck ? ViewStates.Visible : ViewStates.Gone;
                checkBox.Checked = item.IsChecked;
                titleText.Text = item.Title;
                metaText.Text = item.Meta;
                moreBtn.ContentDescription = L.T("更多操作");

                if (!string.IsNullOrWhiteSpace(item.Preview))
                {
                    previewText.Text = item.Preview;
                    previewText.Visibility = ViewStates.Visible;
                }
                else
                {
                    previewText.Text = "";
                    previewText.Visibility = ViewStates.Gone;
                }

                liveText.Text = L.T("收听中");
                liveBadge.Visibility = item.IsLive ? ViewStates.Visible : ViewStates.Gone;

                if (!string.IsNullOrEmpty(item.GroupName))
                {
                    groupBadge.Text = item.GroupName;
                    groupBadge.Visibility = ViewStates.Visible;
                }
                else
                {
                    groupBadge.Text = "";
                    groupBadge.Visibility = ViewStates.Gone;
                }

                archivedBadge.Text = L.T("已归档");
                archivedBadge.Visibility = item.IsArchived ? ViewStates.Visible : ViewStates.Gone;

                var anyBadge = item.IsLive || !string.IsNullOrEmpty(item.GroupName) || item.IsArchived;
                badgesRow.Visibility = anyBadge ? ViewStates.Visible : ViewStates.Gone;

                var dp = ItemView.Resources!.DisplayMetrics!.Density;
                var ctx = ItemView.Context!;
                card.StrokeColor = AndroidTheme.ColorOf(ctx, item.IsChecked ? Resource.Color.flora_primary : (item.IsLive ? Resource.Color.flora_on_air : Resource.Color.flora_line));
                card.StrokeWidth = (int)Math.Max(1, (item.IsChecked || item.IsLive ? 1.5f : 1f) * dp);
            }
        }

        internal sealed class CardDiffCallback(List<SessionCardItem> oldList, List<SessionCardItem> newList)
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

    private sealed class OpenDocumentResultCallback(RecordsFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is ActivityResult activityResult)
                owner.HandleOpenDocumentResult(activityResult);
        }
    }

    private sealed class OpenMediaResultCallback(RecordsFragment owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is ActivityResult activityResult)
                owner.HandleOpenMediaResult(activityResult);
        }
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed record MediaImportSnapshot(
        string FileTitle,
        string StatusText,
        bool IsIndeterminate,
        double Progress,
        bool IsCanceling);

    private sealed class MediaImportState(string fileTitle)
    {
        private readonly object gate = new();
        private readonly object ctsGate = new();
        private readonly CancellationTokenSource cts = new();
        private string fileTitle = fileTitle;
        private string statusText = L.T("正在准备识别模型…");
        private bool isIndeterminate = true;
        private double progress;
        private bool isCanceling;
        private bool ctsDisposed;
        private int completedFlag;
        private long lastUiNotifyMs;
        private int lastNotifiedPercent = -1;

        public CancellationToken Token => cts.Token;
        public bool IsCanceled { get { lock (gate) return isCanceling; } }

        public void SetTitle(string nextTitle, AndroidAppModel model)
        {
            if (string.IsNullOrWhiteSpace(nextTitle)) return;
            lock (gate)
            {
                if (fileTitle == nextTitle) return;
                fileTitle = nextTitle;
            }
            model.Ui(() => MediaImportUpdated?.Invoke());
        }

        public void Update(string nextStatus, bool indeterminate, double progress, AndroidAppModel model)
        {
            bool shouldNotify;
            lock (gate)
            {
                var modeChanged = isIndeterminate != indeterminate || statusText != nextStatus;
                statusText = nextStatus;
                isIndeterminate = indeterminate;
                this.progress = progress;

                var pct = indeterminate ? -1 : (int)Math.Round(Math.Clamp(progress, 0.0, 1.0) * 100.0);
                var now = SystemClock.ElapsedRealtime();
                shouldNotify = modeChanged
                    || pct != lastNotifiedPercent
                    || now - lastUiNotifyMs >= 150;
                if (shouldNotify)
                {
                    lastUiNotifyMs = now;
                    lastNotifiedPercent = pct;
                }
            }
            if (shouldNotify)
            {
                model.Ui(() => MediaImportUpdated?.Invoke());
            }
        }

        public void RequestCancel()
        {
            lock (gate)
            {
                isCanceling = true;
            }
            lock (ctsGate)
            {
                if (!ctsDisposed)
                {
                    try { cts.Cancel(); } catch { }
                }
            }
        }

        public bool TryMarkCompleted() => Interlocked.Exchange(ref completedFlag, 1) == 0;

        public void DisposeCts()
        {
            lock (ctsGate)
            {
                if (ctsDisposed) return;
                ctsDisposed = true;
                cts.Dispose();
            }
        }

        public MediaImportSnapshot Snapshot()
        {
            lock (gate)
            {
                return new MediaImportSnapshot(fileTitle, statusText, isIndeterminate, progress, isCanceling);
            }
        }
    }
}
