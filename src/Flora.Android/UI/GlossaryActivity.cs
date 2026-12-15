using System.Text;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.MaterialSwitch;
using Google.Android.Material.TextField;
using Flora.App.Core;
using Flora.App.Platform;
using Flora.Localization;
using Orientation = Android.Widget.Orientation;
using PopupMenu = AndroidX.AppCompat.Widget.PopupMenu;
using Uri = Android.Net.Uri;

namespace Flora.App.UI;

/// Full glossary manager: global correction/AI-check toggles, SAF TSV import/export,
/// group filtering with per-group template scoping, term CRUD, and live "Try It" verification.
[Activity(
    Name = "app.echonote.mobile.UI.GlossaryActivity",
    Exported = false,
    Theme = "@style/Theme.Flora",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("app.echonote.mobile.UI.GlossaryActivity")]
public sealed class GlossaryActivity : AppCompatActivity
{
    private const string StateFilterGroup = "glossary_filter_group";
    private const string StateSearchQuery = "glossary_search_query";
    private const string StateTryExpanded = "glossary_try_expanded";
    private const string StateTryInput = "glossary_try_input";

    private const string FilterAll = "__all__";
    private const string FilterGeneral = "__general__";
    private const int SearchDebounceMs = 100;
    private const int MaxImportBytes = 10 * 1024 * 1024;

    private int ColorInk => AndroidTheme.ColorOf(this, Resource.Color.flora_ink);
    private int ColorMuted => AndroidTheme.ColorOf(this, Resource.Color.flora_muted);
    private int ColorFaint => AndroidTheme.ColorOf(this, Resource.Color.flora_faint);
    private int ColorLine => AndroidTheme.ColorOf(this, Resource.Color.flora_line);
    private int ColorGround => AndroidTheme.ColorOf(this, Resource.Color.flora_ground);
    private int ColorPrimary => AndroidTheme.ColorOf(this, Resource.Color.flora_primary);
    private int ColorPrimarySoft => AndroidTheme.ColorOf(this, Resource.Color.flora_primary_soft);
    private int ColorPrimaryStroke => AndroidTheme.ColorOf(this, Resource.Color.flora_primary_soft_border);
    private int ColorWarnSoft => AndroidTheme.ColorOf(this, Resource.Color.flora_warn_bg);
    private int ColorDanger => AndroidTheme.ColorOf(this, Resource.Color.flora_danger);

    private AndroidAppModel Model => FloraApplication.CurrentModel;

    public static Intent CreateIntent(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new Intent(context, typeof(GlossaryActivity));
    }

    private readonly Handler uiHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? searchDebounceRunnable;

    private ActivityResultLauncher? importLauncher;
    private AndroidX.AppCompat.App.AlertDialog? activeDialog;
    private AndroidX.AppCompat.App.AlertDialog? subDialog;
    private PopupMenu? activePopup;

    // Top bar & switches
    private ImageButton? backBtn;
    private TextView? titleText;
    private TextView? countText;
    private MaterialButton? addBtn;
    private ImageButton? moreBtn;
    private TextView? onTitle;
    private TextView? onSub;
    private MaterialSwitch? onSwitch;
    private View? aiCheckRow;
    private TextView? aiCheckTitle;
    private TextView? aiCheckSub;
    private MaterialSwitch? aiCheckSwitch;

    // Filter & list
    private LinearLayout? searchBox;
    private TextInputEditText? searchInput;
    private ImageButton? searchClearBtn;
    private LinearLayout? groupRow;
    private LinearLayout? scopeBar;
    private TextView? scopeText;
    private MaterialButton? scopeBtn;
    private RecyclerView? recycler;
    private LinearLayoutManager? layoutManager;
    private GlossaryTermAdapter? adapter;
    private View? emptyView;
    private TextView? emptyTitleText;
    private TextView? emptyHintText;

    // Try-it footer
    private View? tryHeader;
    private TextView? tryTitle;
    private TextView? tryPreview;
    private ImageView? tryChevron;
    private View? tryBody;
    private TextInputLayout? tryInputLayout;
    private TextInputEditText? tryInput;
    private TextView? tryOffHint;
    private LinearLayout? tryResultBox;
    private TextView? tryResultLabel;
    private TextView? tryResultText;
    private TextView? tryFixesText;

    private string selectedGroupFilter = FilterAll;
    private string searchQuery = "";
    private bool isTryExpanded;
    private string tryDraft = "";
    private string? groupsRenderKey;
    private bool isStarted;
    private bool isImporting;
    private bool suppressFieldEvents;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_glossary);

        importLauncher = RegisterForActivityResult(
            new ActivityResultContracts.StartActivityForResult(),
            new OpenDocumentResultCallback(this));

        if (savedInstanceState != null)
        {
            selectedGroupFilter = savedInstanceState.GetString(StateFilterGroup, FilterAll) ?? FilterAll;
            searchQuery = (savedInstanceState.GetString(StateSearchQuery, "") ?? "").Trim();
            isTryExpanded = savedInstanceState.GetBoolean(StateTryExpanded, false);
            tryDraft = savedInstanceState.GetString(StateTryInput, "") ?? "";
        }

        BindViews();
        StyleControls();
        SetupInsets();
        ConfigureStatusBar();
        SetupRecycler();
        RestoreInputs();
        WireEvents();
    }

    protected override void OnStart()
    {
        base.OnStart();
        isStarted = true;
        SubscribeEvents(true);
        RefreshAll();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (isStarted) RefreshAll();
    }

    protected override void OnStop()
    {
        isStarted = false;
        SubscribeEvents(false);
        CancelSearchDebounce();
        base.OnStop();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutString(StateFilterGroup, selectedGroupFilter);
        outState.PutString(StateSearchQuery, searchQuery);
        outState.PutBoolean(StateTryExpanded, isTryExpanded);
        outState.PutString(StateTryInput, tryInput?.Text ?? tryDraft);
    }

    protected override void OnDestroy()
    {
        SubscribeEvents(false);
        CancelSearchDebounce();
        activePopup?.Dismiss();
        activePopup = null;
        subDialog?.Dismiss();
        subDialog = null;
        activeDialog?.Dismiss();
        activeDialog = null;
        base.OnDestroy();
    }

    private void BindViews()
    {
        backBtn = FindViewById<ImageButton>(Resource.Id.glossaryBackBtn);
        titleText = FindViewById<TextView>(Resource.Id.glossaryTitleText);
        countText = FindViewById<TextView>(Resource.Id.glossaryCountText);
        addBtn = FindViewById<MaterialButton>(Resource.Id.glossaryAddBtn);
        moreBtn = FindViewById<ImageButton>(Resource.Id.glossaryMoreBtn);
        onTitle = FindViewById<TextView>(Resource.Id.glossaryOnTitle);
        onSub = FindViewById<TextView>(Resource.Id.glossaryOnSub);
        onSwitch = FindViewById<MaterialSwitch>(Resource.Id.glossaryOnSwitch);
        aiCheckRow = FindViewById<View>(Resource.Id.glossaryAiCheckRow);
        aiCheckTitle = FindViewById<TextView>(Resource.Id.glossaryAiCheckTitle);
        aiCheckSub = FindViewById<TextView>(Resource.Id.glossaryAiCheckSub);
        aiCheckSwitch = FindViewById<MaterialSwitch>(Resource.Id.glossaryAiCheckSwitch);

        searchBox = FindViewById<LinearLayout>(Resource.Id.glossarySearchBox);
        searchInput = FindViewById<TextInputEditText>(Resource.Id.glossarySearchInput);
        searchClearBtn = FindViewById<ImageButton>(Resource.Id.glossarySearchClearBtn);
        groupRow = FindViewById<LinearLayout>(Resource.Id.glossaryGroupRow);
        scopeBar = FindViewById<LinearLayout>(Resource.Id.glossaryScopeBar);
        scopeText = FindViewById<TextView>(Resource.Id.glossaryScopeText);
        scopeBtn = FindViewById<MaterialButton>(Resource.Id.glossaryScopeBtn);
        recycler = FindViewById<RecyclerView>(Resource.Id.glossaryRecycler);
        emptyView = FindViewById<View>(Resource.Id.glossaryEmptyView);
        emptyTitleText = FindViewById<TextView>(Resource.Id.glossaryEmptyTitle);
        emptyHintText = FindViewById<TextView>(Resource.Id.glossaryEmptyHint);

        tryHeader = FindViewById<View>(Resource.Id.glossaryTryHeader);
        tryTitle = FindViewById<TextView>(Resource.Id.glossaryTryTitle);
        tryPreview = FindViewById<TextView>(Resource.Id.glossaryTryPreview);
        tryChevron = FindViewById<ImageView>(Resource.Id.glossaryTryChevron);
        tryBody = FindViewById<View>(Resource.Id.glossaryTryBody);
        tryInputLayout = FindViewById<TextInputLayout>(Resource.Id.glossaryTryInputLayout);
        tryInput = FindViewById<TextInputEditText>(Resource.Id.glossaryTryInput);
        tryOffHint = FindViewById<TextView>(Resource.Id.glossaryTryOffHint);
        tryResultBox = FindViewById<LinearLayout>(Resource.Id.glossaryTryResultBox);
        tryResultLabel = FindViewById<TextView>(Resource.Id.glossaryTryResultLabel);
        tryResultText = FindViewById<TextView>(Resource.Id.glossaryTryResultText);
        tryFixesText = FindViewById<TextView>(Resource.Id.glossaryTryFixesText);
    }

    private void StyleControls()
    {
        var dp = Resources!.DisplayMetrics!.Density;
        if (searchBox != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            searchBox.Background = bg;
        }
        if (tryResultBox != null)
        {
            var bg = LiveNotesViewBuilder.MakeRounded(ColorGround, 10 * dp);
            bg.SetStroke((int)Math.Max(1, dp), new Color(ColorLine));
            tryResultBox.Background = bg;
        }
    }

    private void SetupInsets()
    {
        var root = FindViewById<View>(Resource.Id.glossaryRoot);
        var topBar = FindViewById<View>(Resource.Id.glossaryTopBar);
        var coordinator = FindViewById<View>(Resource.Id.glossaryCoordinator);
        var tryContainer = FindViewById<View>(Resource.Id.glossaryTryContainer);
        if (root == null) return;

        ViewCompat.SetOnApplyWindowInsetsListener(root, new GlossaryInsetsListener(
            topBar, coordinator, tryContainer));
        ViewCompat.RequestApplyInsets(root);
    }

    private void ConfigureStatusBar() => AndroidTheme.ApplyStatusBar(this);

    private void SetupRecycler()
    {
        if (recycler == null) return;
        layoutManager = new LinearLayoutManager(this);
        adapter = new GlossaryTermAdapter(
            OnTermCardClicked,
            OnTermGroupClicked,
            OnTermEnabledChanged,
            OnTermDeleteClicked);
        recycler.SetLayoutManager(layoutManager);
        recycler.SetAdapter(adapter);
        if (recycler.GetItemAnimator() is SimpleItemAnimator animator)
            animator.SupportsChangeAnimations = false;
    }

    private void RestoreInputs()
    {
        suppressFieldEvents = true;
        if (searchInput != null && !string.IsNullOrEmpty(searchQuery))
            searchInput.Text = searchQuery;
        if (tryInput != null && !string.IsNullOrEmpty(tryDraft))
            tryInput.Text = tryDraft;
        suppressFieldEvents = false;
        UpdateSearchClearVisibility();
    }

    private void WireEvents()
    {
        if (backBtn != null) backBtn.Click += (_, _) => Finish();
        if (addBtn != null) addBtn.Click += (_, _) => ShowTermEditorDialog(existing: null);
        if (moreBtn != null) moreBtn.Click += (_, _) => ShowOverflowMenu();

        if (onSwitch != null)
        {
            onSwitch.CheckedChange += (_, args) =>
            {
                if (suppressFieldEvents) return;
                Model.Settings.GlossaryOn = args.IsChecked;
                Model.SaveSettings();
                SyncSwitchState();
                RefreshTryIt();
            };
        }

        if (aiCheckSwitch != null)
        {
            aiCheckSwitch.CheckedChange += (_, args) =>
            {
                if (suppressFieldEvents) return;
                Model.Settings.GlossaryAiCheck = args.IsChecked;
                Model.SaveSettings();
            };
        }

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
                    RefreshTermList();
                    args.Handled = true;
                }
            };
        }

        if (scopeBtn != null)
        {
            scopeBtn.Click += (_, _) =>
            {
                if (IsCustomGroupFilter(selectedGroupFilter))
                    ShowGroupScopeDialog(selectedGroupFilter);
            };
        }

        if (tryHeader != null) tryHeader.Click += (_, _) => ToggleTryCard();
        if (tryInput != null)
        {
            tryInput.TextChanged += (_, _) =>
            {
                if (suppressFieldEvents) return;
                tryDraft = tryInput.Text ?? "";
                RefreshTryIt();
            };
        }
    }

    private void SubscribeEvents(bool subscribe)
    {
        if (subscribe)
        {
            L.Changed += OnLanguageChanged;
            Model.StateChanged += OnModelStateChanged;
            Model.Glossary.Changed += OnGlossaryChanged;
        }
        else
        {
            L.Changed -= OnLanguageChanged;
            Model.StateChanged -= OnModelStateChanged;
            Model.Glossary.Changed -= OnGlossaryChanged;
        }
    }

    private void OnLanguageChanged() => Model.Ui(() =>
    {
        if (!IsAlive()) return;
        groupsRenderKey = null;
        RefreshAll();
    });

    private void OnModelStateChanged() => Model.Ui(() =>
    {
        if (IsAlive()) RefreshAll();
    });

    private void OnGlossaryChanged() => Model.Ui(() =>
    {
        if (!IsAlive()) return;
        groupsRenderKey = null;
        RefreshAll();
    });

    private bool IsAlive() => isStarted && !IsDestroyed && !IsFinishing;

    private void RefreshAll()
    {
        if (IsDestroyed || IsFinishing) return;

        var allTerms = Model.Glossary.Terms;
        RenderLocalizedCopy(allTerms.Count);
        SyncSwitchState();
        RefreshGroupChips();
        RefreshScopeBar();
        RefreshTermList(allTerms);
        SyncTryCardVisibility();
        RefreshTryIt();
    }

    private void RenderLocalizedCopy(int totalCount)
    {
        if (backBtn != null) backBtn.ContentDescription = L.T("返回");
        if (titleText != null) titleText.Text = L.T("词库管理");
        if (countText != null) countText.Text = L.F("共 {0} 个词条", totalCount);
        if (addBtn != null) addBtn.Text = L.T("＋ 添加词条");
        if (moreBtn != null) moreBtn.ContentDescription = L.T("更多操作");

        if (onTitle != null) onTitle.Text = L.T("识别后按词库纠正");
        if (onSub != null) onSub.Text = L.T("人名、产品名、行业术语：识别、翻译和纪要都按这里的写法来。");
        if (aiCheckTitle != null) aiCheckTitle.Text = L.T("疑似认错时让 AI 核对");
        if (aiCheckSub != null)
            aiCheckSub.Text = L.T("一句话里有读音接近词条、但没到自动替换程度的字时，让大模型判断要不要改。只采纳改成词库写法的改动；会消耗你的大模型额度，默认关闭。");

        if (searchInput != null) searchInput.Hint = L.T("搜索词条");
        if (searchClearBtn != null) searchClearBtn.ContentDescription = L.T("清除搜索");
        if (scopeBtn != null) scopeBtn.Text = L.T("设置适用模板");

        if (tryTitle != null) tryTitle.Text = L.T("试一试");
        if (tryInputLayout != null) tryInputLayout.Hint = L.T("输入一句识别出来的话，看看会被改成什么");
        if (tryOffHint != null) tryOffHint.Text = L.T("当前词库纠错已关闭，此处仅预览词库替换效果");
        if (tryResultLabel != null) tryResultLabel.Text = L.T("修正结果");
    }

    private void SyncSwitchState()
    {
        var glossaryOn = Model.Settings.GlossaryOn;
        suppressFieldEvents = true;
        if (onSwitch != null) onSwitch.Checked = glossaryOn;
        if (aiCheckSwitch != null)
        {
            aiCheckSwitch.Checked = Model.Settings.GlossaryAiCheck;
            aiCheckSwitch.Enabled = glossaryOn;
        }
        suppressFieldEvents = false;

        if (aiCheckRow != null) aiCheckRow.Alpha = glossaryOn ? 1f : 0.55f;
    }

    // MARK: Group Chips & Template Scoping

    private static bool IsCustomGroupFilter(string filter) =>
        filter != FilterAll && filter != FilterGeneral;

    private void RefreshGroupChips()
    {
        if (groupRow == null) return;

        var groups = Model.Glossary.Groups;
        if (IsCustomGroupFilter(selectedGroupFilter) && !groups.Contains(selectedGroupFilter, StringComparer.Ordinal))
            selectedGroupFilter = FilterAll;

        var validTemplateIds = Model.Templates.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        int ScopedCount(string group) =>
            Model.Glossary.TemplatesOf(group).Count(validTemplateIds.Contains);

        var key = string.Join("|",
            L.Language,
            selectedGroupFilter,
            string.Join("|", groups.Select(g => $"{g}:{ScopedCount(g)}")));
        if (key == groupsRenderKey) return;
        groupsRenderKey = key;

        groupRow.RemoveAllViews();
        var dp = Resources!.DisplayMetrics!.Density;

        AddGroupChip(dp, L.T("全部"), selectedGroupFilter == FilterAll, isLast: false,
            onClick: () => SelectGroupFilter(FilterAll));

        AddGroupChip(dp, L.T("通用"), selectedGroupFilter == FilterGeneral, isLast: groups.Count == 0,
            onClick: () => SelectGroupFilter(FilterGeneral));

        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var scopedCount = ScopedCount(group);
            var label = scopedCount > 0 ? $"{group} · {scopedCount}" : group;
            var chip = AddGroupChip(dp, label, selectedGroupFilter == group, isLast: i == groups.Count - 1,
                onClick: () => SelectGroupFilter(group));
            chip.LongClick += (_, e) =>
            {
                e.Handled = true;
                ShowGroupScopeDialog(group);
            };
        }
    }

    private TextView AddGroupChip(float dp, string label, bool selected, bool isLast, Action onClick)
    {
        var pill = new TextView(this)
        {
            Text = label,
            TextSize = 12.5f,
            Clickable = true,
            Focusable = true,
        };
        pill.SetSingleLine(true);
        pill.Ellipsize = TextUtils.TruncateAt.End;
        pill.SetMaxWidth((int)(180 * dp));
        pill.Gravity = GravityFlags.Center;
        pill.SetMinHeight((int)(34 * dp));
        pill.SetPadding((int)(12 * dp), (int)(6 * dp), (int)(12 * dp), (int)(6 * dp));

        var bg = LiveNotesViewBuilder.MakeRounded(selected ? ColorPrimarySoft : AndroidTheme.ColorOf(this, Resource.Color.flora_surface), 17 * dp);
        bg.SetStroke((int)Math.Max(1, dp), new Color(selected ? ColorPrimary : ColorLine));
        pill.Background = bg;
        pill.SetTextColor(new Color(selected ? ColorPrimary : ColorMuted));
        if (selected) pill.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);

        pill.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent)
        {
            RightMargin = isLast ? 0 : (int)(8 * dp),
        };

        pill.Click += (_, _) => onClick();
        groupRow!.AddView(pill);
        return pill;
    }

    private void SelectGroupFilter(string filter)
    {
        if (selectedGroupFilter == filter) return;
        selectedGroupFilter = filter;
        groupsRenderKey = null;
        RefreshGroupChips();
        RefreshScopeBar();
        RefreshTermList();
    }

    private void RefreshScopeBar()
    {
        if (scopeBar == null || scopeText == null) return;
        if (!IsCustomGroupFilter(selectedGroupFilter))
        {
            scopeBar.Visibility = ViewStates.Gone;
            return;
        }

        scopeBar.Visibility = ViewStates.Visible;
        scopeText.Text = L.F("适用范围：{0}", FormatGroupScopeSummary(selectedGroupFilter));
    }

    private string FormatGroupScopeSummary(string group)
    {
        var ids = Model.Glossary.TemplatesOf(group);
        if (ids.Count == 0) return L.T("所有会议");
        var templates = Model.Templates;
        var names = ids
            .Select(id => templates.FirstOrDefault(t => t.Id == id) is { } t ? (t.BuiltIn ? L.T(t.Name) : t.Name) : null)
            .Where(n => n != null)
            .ToList();
        return names.Count == 0 ? L.T("所有会议") : L.F("只在：{0}", string.Join("、", names));
    }

    private void ShowGroupScopeDialog(string group)
    {
        if (IsDestroyed || IsFinishing || string.IsNullOrWhiteSpace(group)) return;
        var templates = Model.Templates;
        if (templates.Count == 0) return;

        var currentIds = Model.Glossary.TemplatesOf(group);
        var defaultId = Model.Settings.DefaultTemplateId;
        var labels = templates.Select(t =>
        {
            var name = t.BuiltIn ? L.T(t.Name) : t.Name;
            return t.Id == defaultId ? L.F("{0}（默认）", name) : name;
        }).ToArray();
        var checkedItems = templates.Select(t => currentIds.Contains(t.Id)).ToArray();

        activeDialog?.Dismiss();
        activeDialog = new MaterialAlertDialogBuilder(this)
            .SetTitle(L.F("「{0}」在哪些会议里用", group))!
            .SetMultiChoiceItems(labels, checkedItems, (_, args) =>
            {
                if (args.Which >= 0 && args.Which < checkedItems.Length)
                    checkedItems[args.Which] = args.IsChecked;
            })!
            .SetPositiveButton(L.T("保存"), (_, _) =>
            {
                var chosen = templates
                    .Where((_, idx) => checkedItems[idx])
                    .Select(t => t.Id)
                    .ToList();
                Model.Glossary.SetTemplates(group, chosen);
                ShowToast(L.F("已更新「{0}」的适用模板", group));
            })!
            .SetNeutralButton(L.T("所有会议都用"), (_, _) =>
            {
                Model.Glossary.SetTemplates(group, []);
                ShowToast(L.F("已更新「{0}」的适用模板", group));
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show();
    }

    // MARK: Search & Term List

    private void OnSearchTextChanged()
    {
        if (suppressFieldEvents) return;
        searchQuery = searchInput?.Text?.Trim() ?? "";
        UpdateSearchClearVisibility();

        CancelSearchDebounce();
        if (searchQuery.Length == 0)
        {
            RefreshTermList();
            return;
        }

        searchDebounceRunnable = new Java.Lang.Runnable(() =>
        {
            searchDebounceRunnable = null;
            if (IsAlive()) RefreshTermList();
        });
        uiHandler.PostDelayed(searchDebounceRunnable, SearchDebounceMs);
    }

    private void ClearSearch()
    {
        CancelSearchDebounce();
        searchQuery = "";
        if (searchInput != null)
        {
            suppressFieldEvents = true;
            searchInput.Text = "";
            suppressFieldEvents = false;
        }
        UpdateSearchClearVisibility();
        RefreshTermList();
    }

    private void UpdateSearchClearVisibility()
    {
        if (searchClearBtn == null) return;
        searchClearBtn.Visibility = string.IsNullOrEmpty(searchInput?.Text)
            ? ViewStates.Gone
            : ViewStates.Visible;
    }

    private void CancelSearchDebounce()
    {
        if (searchDebounceRunnable == null) return;
        uiHandler.RemoveCallbacks(searchDebounceRunnable);
        searchDebounceRunnable = null;
    }

    private void RefreshTermList(IReadOnlyList<GlossaryTerm>? cachedAll = null)
    {
        if (IsDestroyed || IsFinishing || adapter == null) return;

        var all = cachedAll ?? Model.Glossary.Terms;
        var q = searchQuery;

        var filtered = all
            .Where(t => MatchesGroupFilter(t) && MatchesSearch(t, q))
            .OrderBy(t => t.Text, StringComparer.CurrentCulture)
            .Select(t => new GlossaryTermItem(
                t.Id,
                t.Text,
                t.Group,
                t.Misheard.Count > 0 ? L.F("常被听成 {0}", string.Join("、", t.Misheard)) : "",
                t.Translations.Count > 0 ? L.F("译法：{0}", GlossaryTerm.FormatTranslations(t.Translations)) : "",
                t.Note,
                t.ExactOnly,
                t.Enabled,
                L.Language))
            .ToList();

        adapter.Submit(filtered);

        if (emptyView != null && emptyTitleText != null && emptyHintText != null)
        {
            var isEmpty = filtered.Count == 0;
            emptyView.Visibility = isEmpty ? ViewStates.Visible : ViewStates.Gone;
            if (recycler != null)
                recycler.Visibility = isEmpty ? ViewStates.Gone : ViewStates.Visible;

            if (isEmpty)
            {
                if (all.Count == 0)
                {
                    emptyTitleText.Text = L.T("还没有词条");
                    emptyHintText.Text = L.T("还没有词条。把常被认错的人名、产品名、术语加进来，以后的会议都会自动纠正。");
                }
                else
                {
                    emptyTitleText.Text = L.T("没有匹配的词条");
                    emptyHintText.Text = L.T("试试其他关键词，或切换分组筛选。");
                }
            }
        }
    }

    private bool MatchesGroupFilter(GlossaryTerm term) => selectedGroupFilter switch
    {
        FilterAll => true,
        FilterGeneral => string.IsNullOrEmpty(term.Group),
        _ => string.Equals(term.Group, selectedGroupFilter, StringComparison.Ordinal),
    };

    private static bool MatchesSearch(GlossaryTerm term, string query)
    {
        if (query.Length == 0) return true;
        if (term.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (term.Misheard.Any(m => m.Contains(query, StringComparison.OrdinalIgnoreCase))) return true;
        if (term.Translations.Values.Any(v => v.Contains(query, StringComparison.OrdinalIgnoreCase))) return true;
        if (GlossaryTerm.FormatTranslations(term.Translations).Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (term.Note.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (term.Group.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // MARK: Term Item Callbacks & Add/Edit/Delete Dialogs

    private void OnTermCardClicked(GlossaryTermItem item)
    {
        var term = Model.Glossary.Terms.FirstOrDefault(t => t.Id == item.Id);
        if (term != null)
            ShowTermEditorDialog(term);
    }

    private void OnTermGroupClicked(GlossaryTermItem item)
    {
        if (!string.IsNullOrEmpty(item.Group))
            ShowGroupScopeDialog(item.Group);
    }

    private void OnTermEnabledChanged(GlossaryTermItem item, bool enabled)
    {
        var term = Model.Glossary.Terms.FirstOrDefault(t => t.Id == item.Id);
        if (term == null || term.Enabled == enabled) return;
        term.Enabled = enabled;
        Model.Glossary.Save(term);
    }

    private void OnTermDeleteClicked(GlossaryTermItem item)
    {
        var term = Model.Glossary.Terms.FirstOrDefault(t => t.Id == item.Id);
        if (term != null)
            ConfirmDeleteTerm(term);
    }

    private void ConfirmDeleteTerm(GlossaryTerm term)
    {
        if (IsDestroyed || IsFinishing) return;
        subDialog?.Dismiss();
        var dialog = new MaterialAlertDialogBuilder(this)
            .SetTitle(L.F("删除词条「{0}」？", term.Text))!
            .SetMessage(L.T("之后的会议不再按它纠正和翻译，已经记下的内容不受影响。"))!
            .SetPositiveButton(L.T("删除"), (_, _) =>
            {
                Model.Glossary.Remove(term.Id);
                ShowToast(L.T("已删除词条"));
            })!
            .SetNegativeButton(L.T("取消"), (_, _) => { })!
            .Show()!;

        subDialog = dialog;
        if (dialog.GetButton((int)DialogButtonType.Positive) is { } posBtn)
            posBtn.SetTextColor(new Color(ColorDanger));
    }

    private void ShowTermEditorDialog(GlossaryTerm? existing)
    {
        if (IsDestroyed || IsFinishing) return;
        var isNew = existing == null;
        var dp = Resources!.DisplayMetrics!.Density;
        var existingGroups = Model.Glossary.Groups.ToArray();

        var scroll = new ScrollView(this);
        var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
        body.SetPadding((int)(20 * dp), (int)(10 * dp), (int)(20 * dp), (int)(6 * dp));

        var textLayout = CreateInputLayout(L.T("正确写法"), L.T("比如：伊丽静、Kubernetes、网关"), dp);
        var textInput = CreateEditText(textLayout, existing?.Text ?? "", singleLine: true);
        textLayout.AddView(textInput);
        body.AddView(textLayout);

        var misheardLayout = CreateInputLayout(
            L.T("常被听成"),
            L.T("比如：毕丽静、伊利静"),
            dp,
            topMarginDp: 12,
            helper: L.T("识别成这些写法时，一律改成正确写法。多个用逗号分隔。"));
        var misheardInput = CreateEditText(
            misheardLayout,
            existing != null ? string.Join("，", existing.Misheard) : "",
            singleLine: false,
            maxLines: 3);
        misheardLayout.AddView(misheardInput);
        body.AddView(misheardLayout);

        var trLayout = CreateInputLayout(
            L.T("译法"),
            L.T("比如：gateway; ja=ゲートウェイ"),
            dp,
            topMarginDp: 12,
            helper: L.T("翻译时固定这样译。直接写的是英文译法，其他语言写成「ja=…」，用分号隔开。"));
        var trInput = CreateEditText(
            trLayout,
            existing != null ? GlossaryTerm.FormatTranslations(existing.Translations) : "",
            singleLine: false,
            maxLines: 3);
        trLayout.AddView(trInput);
        body.AddView(trLayout);

        var groupLayout = CreateInputLayout(
            L.T("分组"),
            null,
            dp,
            topMarginDp: 12,
            helper: L.T("留空就是通用词条，所有会议都用。填写分组名后，可在筛选栏设置适用模板。"));
        if (existingGroups.Length > 0)
            groupLayout.EndIconMode = TextInputLayout.EndIconDropdownMenu;

        var initialGroup = existing != null
            ? existing.Group
            : IsCustomGroupFilter(selectedGroupFilter)
                ? selectedGroupFilter
                : "";
        var groupInput = new MaterialAutoCompleteTextView(groupLayout.Context!)
        {
            InputType = InputTypes.ClassText,
            Threshold = 1,
            TextSize = 16f,
        };
        groupInput.SetSingleLine(true);
        groupInput.SetMinimumHeight((int)(56 * dp));
        groupInput.SetPadding((int)(16 * dp), (int)(16 * dp), (int)(16 * dp), (int)(16 * dp));
        groupInput.SetTextColor(new Color(ColorInk));
        groupInput.SetText(initialGroup, false);
        if (existingGroups.Length > 0)
        {
            groupInput.Adapter = new ArrayAdapter<string>(
                this,
                Android.Resource.Layout.SimpleDropDownItem1Line,
                existingGroups);
            groupInput.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(groupInput.Text))
                    groupInput.ShowDropDown();
            };
        }
        groupLayout.AddView(groupInput);
        body.AddView(groupLayout);

        var noteLayout = CreateInputLayout(
            L.T("说明"),
            L.T("比如：支付请求的入口服务（写纪要时 AI 会参考）"),
            dp,
            topMarginDp: 12);
        var noteInput = CreateEditText(noteLayout, existing?.Note ?? "", singleLine: false, maxLines: 3);
        noteLayout.AddView(noteInput);
        body.AddView(noteLayout);

        var enabledSwitch = CreateDialogSwitchRow(body, L.T("启用这个词条"), existing?.Enabled ?? true, dp, topMarginDp: 14);
        var exactSwitch = CreateDialogSwitchRow(body, L.T("只替换列出的写法，不按读音猜"), existing?.ExactOnly ?? false, dp, topMarginDp: 8);

        var exactHelper = new TextView(this)
        {
            Text = L.T("默认还会按读音纠正：两个字的词要读音完全相同，三个字以上可以有 zh/z、n/l、前后鼻音这类口音差别。"),
            TextSize = 12f,
        };
        exactHelper.SetTextColor(new Color(ColorMuted));
        exactHelper.SetLineSpacing(0f, 1.3f);
        exactHelper.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(4 * dp),
        };
        body.AddView(exactHelper);

        scroll.AddView(body);

        textInput.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(textInput.Text))
                textLayout.Error = null;
        };

        activeDialog?.Dismiss();
        var builder = new MaterialAlertDialogBuilder(this)
            .SetTitle(isNew ? L.T("新词条") : L.T("编辑词条"))!
            .SetView(scroll)!
            .SetPositiveButton(L.T("保存"), (_, _) => { })!
            .SetNegativeButton(L.T("取消"), (_, _) => { });

        if (!isNew)
        {
            builder.SetNeutralButton(L.T("删除"), (_, _) => ConfirmDeleteTerm(existing!));
        }

        var dialog = builder.Show()!;
        activeDialog = dialog;

        if (!isNew && dialog.GetButton((int)DialogButtonType.Neutral) is { } neutralBtn)
            neutralBtn.SetTextColor(new Color(ColorDanger));

        var saveBtn = dialog.GetButton((int)DialogButtonType.Positive);
        if (saveBtn != null)
        {
            saveBtn.Click += (_, _) =>
            {
                var rightText = textInput.Text?.Trim() ?? "";
                if (rightText.Length == 0)
                {
                    textLayout.Error = L.T("请输入正确写法");
                    textInput.RequestFocus();
                    return;
                }

                var term = new GlossaryTerm
                {
                    Id = existing?.Id ?? Guid.NewGuid().ToString("N")[..12],
                    Text = rightText,
                    Misheard = GlossaryTerm.ParseList(misheardInput.Text ?? ""),
                    Translations = GlossaryTerm.ParseTranslations(trInput.Text ?? ""),
                    Group = (groupInput.Text ?? "").Trim(),
                    Note = (noteInput.Text ?? "").Trim(),
                    ExactOnly = exactSwitch.Checked,
                    Enabled = enabledSwitch.Checked,
                };

                Model.Glossary.Save(term);

                if (selectedGroupFilter != FilterAll)
                {
                    var matchesCurrent = string.IsNullOrEmpty(term.Group)
                        ? selectedGroupFilter == FilterGeneral
                        : string.Equals(term.Group, selectedGroupFilter, StringComparison.Ordinal);
                    if (!matchesCurrent)
                    {
                        selectedGroupFilter = string.IsNullOrEmpty(term.Group) ? FilterGeneral : term.Group;
                        groupsRenderKey = null;
                    }
                }

                dialog.Dismiss();
                RefreshAll();
                ShowToast(L.T("已保存，之后识别、翻译和纪要都会用上"));
            };
        }
    }

    private TextInputLayout CreateInputLayout(
        string hint,
        string? placeholder,
        float dp,
        int topMarginDp = 0,
        string? helper = null)
    {
        var layout = new TextInputLayout(this)
        {
            Hint = hint,
            PlaceholderText = placeholder,
            HelperText = helper,
            BoxBackgroundMode = TextInputLayout.BoxBackgroundOutline,
        };
        layout.SetBoxCornerRadii(10 * dp, 10 * dp, 10 * dp, 10 * dp);
        layout.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(topMarginDp * dp),
        };
        return layout;
    }

    private TextInputEditText CreateEditText(
        TextInputLayout parent,
        string initial,
        bool singleLine,
        int maxLines = 1)
    {
        var edit = new TextInputEditText(parent.Context!)
        {
            Text = initial,
            InputType = singleLine
                ? InputTypes.ClassText
                : InputTypes.ClassText | InputTypes.TextFlagMultiLine,
        };
        edit.SetTextColor(new Color(ColorInk));
        if (singleLine)
        {
            edit.SetSingleLine(true);
        }
        else
        {
            edit.SetMaxLines(maxLines);
        }
        return edit;
    }

    private MaterialSwitch CreateDialogSwitchRow(
        LinearLayout parent,
        string label,
        bool initialChecked,
        float dp,
        int topMarginDp)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(topMarginDp * dp),
        };

        var title = new TextView(this)
        {
            Text = label,
            TextSize = 14f,
        };
        title.SetTextColor(new Color(ColorInk));
        title.LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
        {
            RightMargin = (int)(12 * dp),
        };
        row.AddView(title);

        var sw = new MaterialSwitch(this) { Checked = initialChecked };
        row.AddView(sw);
        parent.AddView(row);
        return sw;
    }

    // MARK: Try-It Verification Card

    private void ToggleTryCard()
    {
        isTryExpanded = !isTryExpanded;
        if (!isTryExpanded && tryInput != null)
            HideKeyboard(tryInput);
        SyncTryCardVisibility();
        RefreshTryIt();
    }

    private void SyncTryCardVisibility()
    {
        if (tryBody != null)
            tryBody.Visibility = isTryExpanded ? ViewStates.Visible : ViewStates.Gone;

        if (tryChevron != null)
        {
            tryChevron.SetImageResource(isTryExpanded
                ? Resource.Drawable.ic_chevron_down
                : Resource.Drawable.ic_chevron_up);
            tryChevron.ContentDescription = isTryExpanded ? L.T("收起") : L.T("展开");
        }
    }

    private void RefreshTryIt()
    {
        var text = tryInput?.Text ?? tryDraft;
        var trimmed = text.Trim();

        if (tryOffHint != null)
        {
            tryOffHint.Visibility = isTryExpanded && !Model.Settings.GlossaryOn
                ? ViewStates.Visible
                : ViewStates.Gone;
        }

        if (trimmed.Length == 0)
        {
            if (tryPreview != null)
                tryPreview.Text = isTryExpanded ? "" : L.T("输入一句识别出来的话，看看会被改成什么");
            if (tryResultLabel != null) tryResultLabel.Visibility = ViewStates.Gone;
            if (tryResultText != null)
            {
                tryResultText.Text = "";
                tryResultText.Visibility = ViewStates.Gone;
            }
            if (tryFixesText != null)
            {
                tryFixesText.Text = L.T("比如输入「我和毕丽静都没想到」，看它会不会被改对。");
                tryFixesText.SetTextColor(new Color(ColorMuted));
            }
            return;
        }

        var (fixedText, fixes) = Model.Glossary.FixWithDetails(text);

        if (tryPreview != null)
        {
            tryPreview.Text = isTryExpanded
                ? ""
                : fixes.Count > 0
                    ? L.F("命中 {0} 处", fixes.Count) + " · " + fixedText
                    : L.T("没有需要改的。");
        }

        if (tryResultLabel != null) tryResultLabel.Visibility = ViewStates.Visible;
        if (tryResultText != null)
        {
            tryResultText.Text = fixedText;
            tryResultText.Visibility = ViewStates.Visible;
        }

        if (tryFixesText != null)
        {
            if (fixes.Count == 0)
            {
                tryFixesText.Text = L.T("没有需要改的。");
                tryFixesText.SetTextColor(new Color(ColorMuted));
            }
            else
            {
                tryFixesText.Text = L.F("命中 {0} 处", fixes.Count)
                    + " · "
                    + string.Join("；", fixes.Select(f => L.F("{0} → {1}", f.From, f.To)));
                tryFixesText.SetTextColor(new Color(ColorPrimary));
            }
        }
    }

    // MARK: Import & Export (SAF + AndroidExportHelper)

    private void ShowOverflowMenu()
    {
        if (moreBtn == null) return;
        activePopup?.Dismiss();
        var menu = new PopupMenu(this, moreBtn);
        var importItem = menu.Menu.Add(0, 1, 0, isImporting ? L.T("导入中…") : L.T("导入词库"));
        importItem?.SetEnabled(!isImporting);
        menu.Menu.Add(0, 2, 1, L.T("导出词库"));
        menu.MenuItemClick += (_, args) =>
        {
            switch (args.Item?.ItemId)
            {
                case 1:
                    LaunchImportPicker();
                    break;
                case 2:
                    ExportGlossary();
                    break;
            }
        };
        activePopup = menu;
        menu.Show();
    }

    private void LaunchImportPicker()
    {
        if (IsDestroyed || IsFinishing || isImporting || importLauncher == null) return;

        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[]
        {
            "text/tab-separated-values",
            "text/plain",
            "text/csv",
            "text/*",
            "*/*",
        });

        try
        {
            importLauncher.Launch(intent);
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("无法打开文件选择器"));
        }
    }

    private void HandleOpenDocumentResult(ActivityResult result)
    {
        if (IsDestroyed || IsFinishing || result.ResultCode != (int)Android.App.Result.Ok) return;
        var uri = result.Data?.Data;
        if (uri == null) return;
        _ = ImportGlossaryFromUriAsync(uri);
    }

    private async Task ImportGlossaryFromUriAsync(Uri uri)
    {
        if (IsDestroyed || IsFinishing || isImporting) return;

        var appCtx = ApplicationContext ?? this;
        isImporting = true;

        try
        {
            var outcome = await Task.Run(() =>
            {
                if (QueryDocumentSize(appCtx, uri) is long declaredSize && declaredSize > MaxImportBytes)
                    throw new InvalidDataException("Glossary file exceeds 10 MB limit.");

                using var input = appCtx.ContentResolver?.OpenInputStream(uri)
                    ?? throw new IOException("Unable to open selected document stream.");
                var bytes = ReadBoundedBytes(input, MaxImportBytes);
                var text = DecodeTextStrippingBom(bytes);

                if (text.IndexOf('\0') >= 0)
                    throw new InvalidDataException("Binary file is not supported.");

                if (string.IsNullOrWhiteSpace(text))
                    return (Empty: true, Added: 0, Updated: 0);

                var (added, updated) = Model.Glossary.Import(text);
                return (Empty: false, Added: added, Updated: updated);
            });

            if (IsDestroyed || IsFinishing) return;

            if (outcome.Empty)
            {
                ShowToast(L.T("文件内容为空，未导入任何词条"));
                return;
            }

            groupsRenderKey = null;
            if (isStarted) RefreshAll();
            ShowToast(L.F("导入完成：新增 {0} 个，更新 {1} 个", outcome.Added, outcome.Updated));
        }
        catch (InvalidDataException)
        {
            Log.Debug("glossary import: unsupported or oversized file");
            if (!IsDestroyed && !IsFinishing)
                ShowToast(L.T("导入失败：请选择不超过 10 MB 的文本或 TSV 文件"));
        }
        catch (Exception ex)
        {
            Log.Debug($"glossary import: failed ({ex.GetType().Name})");
            if (!IsDestroyed && !IsFinishing)
                ShowToast(L.T("导入失败"));
        }
        finally
        {
            isImporting = false;
        }
    }

    private static long? QueryDocumentSize(Context ctx, Uri uri)
    {
        try
        {
            using var cursor = ctx.ContentResolver?.Query(uri, [IOpenableColumns.Size], null, null, null);
            if (cursor != null && cursor.MoveToFirst())
            {
                var col = cursor.GetColumnIndex(IOpenableColumns.Size);
                if (col >= 0 && !cursor.IsNull(col))
                    return cursor.GetLong(col);
            }
        }
        catch
        {
            // Fall back to bounded stream read when provider omits size metadata.
        }
        return null;
    }

    private static byte[] ReadBoundedBytes(Stream input, int maxBytes)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Glossary file exceeds maximum supported size.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static string DecodeTextStrippingBom(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        using var ms = new MemoryStream(bytes, start, bytes.Length - start, writable: false);
        using var reader = new StreamReader(
            ms,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().TrimStart('\uFEFF');
    }

    private void ExportGlossary()
    {
        if (IsDestroyed || IsFinishing) return;
        try
        {
            var tsv = Model.Glossary.Export();
            AndroidExportHelper.ShareTextFile(this, "flora-glossary.tsv", tsv, "text/tab-separated-values");
        }
        catch (ActivityNotFoundException)
        {
            ShowToast(L.T("打开分享面板失败"));
        }
        catch (Exception ex)
        {
            Log.Debug($"glossary export: failed ({ex.GetType().Name})");
            ShowToast(L.T("导出失败"));
        }
    }

    // MARK: Helpers

    private void HideKeyboard(View target)
    {
        var imm = GetSystemService(InputMethodService) as InputMethodManager;
        imm?.HideSoftInputFromWindow(target.WindowToken, HideSoftInputFlags.None);
    }

    private void ShowToast(string message)
    {
        if (IsDestroyed || IsFinishing || string.IsNullOrWhiteSpace(message)) return;
        Toast.MakeText(this, message, ToastLength.Short)?.Show();
    }

    // MARK: Inner Types

    private sealed record GlossaryTermItem(
        string Id,
        string Text,
        string Group,
        string MisheardText,
        string TranslationsText,
        string Note,
        bool ExactOnly,
        bool Enabled,
        string Language)
    {
        public bool Equals(GlossaryTermItem? other)
        {
            if (other is null) return false;
            return Id == other.Id
                && Text == other.Text
                && Group == other.Group
                && MisheardText == other.MisheardText
                && TranslationsText == other.TranslationsText
                && Note == other.Note
                && ExactOnly == other.ExactOnly
                && Enabled == other.Enabled
                && Language == other.Language;
        }

        public override int GetHashCode() =>
            HashCode.Combine(Id, Text, Group, MisheardText, TranslationsText, Note, ExactOnly, HashCode.Combine(Enabled, Language));
    }

    private sealed class GlossaryTermAdapter(
        Action<GlossaryTermItem> onCardClick,
        Action<GlossaryTermItem> onGroupClick,
        Action<GlossaryTermItem, bool> onToggleEnabled,
        Action<GlossaryTermItem> onDeleteClick) : RecyclerView.Adapter
    {
        private List<GlossaryTermItem> items = [];

        public override int ItemCount => items.Count;

        public void Submit(List<GlossaryTermItem> next)
        {
            var diff = DiffUtil.CalculateDiff(new TermDiffCallback(items, next));
            items = next;
            diff.DispatchUpdatesTo(this);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var view = LayoutInflater.From(parent.Context)!.Inflate(Resource.Layout.item_glossary_term, parent, false)!;
            return new TermViewHolder(
                view,
                pos => { if (pos >= 0 && pos < items.Count) onCardClick(items[pos]); },
                pos => { if (pos >= 0 && pos < items.Count) onGroupClick(items[pos]); },
                (pos, enabled) => { if (pos >= 0 && pos < items.Count) onToggleEnabled(items[pos], enabled); },
                pos => { if (pos >= 0 && pos < items.Count) onDeleteClick(items[pos]); });
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is TermViewHolder vh && position >= 0 && position < items.Count)
                vh.Bind(items[position]);
        }

        private sealed class TermViewHolder : RecyclerView.ViewHolder
        {
            private readonly MaterialCardView card;
            private readonly TextView textView;
            private readonly View badgesRow;
            private readonly TextView groupBadge;
            private readonly TextView exactBadge;
            private readonly TextView disabledBadge;
            private readonly MaterialSwitch enabledSwitch;
            private readonly ImageButton deleteBtn;
            private readonly TextView misheardView;
            private readonly TextView translationsView;
            private readonly TextView noteView;
            private bool isBinding;

            public TermViewHolder(
                View itemView,
                Action<int> onPosClick,
                Action<int> onGroupPosClick,
                Action<int, bool> onTogglePos,
                Action<int> onDeletePosClick)
                : base(itemView)
            {
                card = itemView.FindViewById<MaterialCardView>(Resource.Id.glossaryItemCard)!;
                textView = itemView.FindViewById<TextView>(Resource.Id.glossaryItemText)!;
                badgesRow = itemView.FindViewById<View>(Resource.Id.glossaryItemBadgesRow)!;
                groupBadge = itemView.FindViewById<TextView>(Resource.Id.glossaryItemGroupBadge)!;
                exactBadge = itemView.FindViewById<TextView>(Resource.Id.glossaryItemExactBadge)!;
                disabledBadge = itemView.FindViewById<TextView>(Resource.Id.glossaryItemDisabledBadge)!;
                enabledSwitch = itemView.FindViewById<MaterialSwitch>(Resource.Id.glossaryItemEnabledSwitch)!;
                deleteBtn = itemView.FindViewById<ImageButton>(Resource.Id.glossaryItemDeleteBtn)!;
                misheardView = itemView.FindViewById<TextView>(Resource.Id.glossaryItemMisheard)!;
                translationsView = itemView.FindViewById<TextView>(Resource.Id.glossaryItemTranslations)!;
                noteView = itemView.FindViewById<TextView>(Resource.Id.glossaryItemNote)!;

                var dp = itemView.Resources!.DisplayMetrics!.Density;
                var ctx = itemView.Context!;
                var groupBg = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft), 8 * dp);
                groupBg.SetStroke((int)Math.Max(1, dp), new Color(AndroidTheme.ColorOf(ctx, Resource.Color.flora_primary_soft_border)));
                groupBadge.Background = groupBg;
                exactBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_warn_bg), 8 * dp);
                disabledBadge.Background = LiveNotesViewBuilder.MakeRounded(AndroidTheme.ColorOf(ctx, Resource.Color.flora_ground), 8 * dp);

                card.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onPosClick(pos);
                };

                groupBadge.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onGroupPosClick(pos);
                };

                enabledSwitch.CheckedChange += (_, args) =>
                {
                    if (isBinding) return;
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onTogglePos(pos, args.IsChecked);
                };

                deleteBtn.Click += (_, _) =>
                {
                    var pos = BindingAdapterPosition;
                    if (pos != RecyclerView.NoPosition) onDeletePosClick(pos);
                };
            }

            public void Bind(GlossaryTermItem item)
            {
                isBinding = true;
                try
                {
                    var ctx = ItemView.Context!;
                    textView.Text = item.Text;
                    textView.SetTextColor(new Color(AndroidTheme.ColorOf(ctx, item.Enabled ? Resource.Color.flora_ink : Resource.Color.flora_muted)));
                    enabledSwitch.Checked = item.Enabled;
                    deleteBtn.ContentDescription = L.T("删除");

                    var hasGroup = !string.IsNullOrEmpty(item.Group);
                    groupBadge.Text = item.Group;
                    groupBadge.Visibility = hasGroup ? ViewStates.Visible : ViewStates.Gone;

                    exactBadge.Text = L.T("仅精确匹配");
                    exactBadge.Visibility = item.ExactOnly ? ViewStates.Visible : ViewStates.Gone;

                    disabledBadge.Text = L.T("已停用");
                    disabledBadge.Visibility = !item.Enabled ? ViewStates.Visible : ViewStates.Gone;

                    badgesRow.Visibility = hasGroup || item.ExactOnly || !item.Enabled
                        ? ViewStates.Visible
                        : ViewStates.Gone;

                    BindOptionalLine(misheardView, item.MisheardText);
                    BindOptionalLine(translationsView, item.TranslationsText);
                    BindOptionalLine(noteView, item.Note);
                }
                finally
                {
                    isBinding = false;
                }
            }

            private static void BindOptionalLine(TextView view, string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    view.Text = "";
                    view.Visibility = ViewStates.Gone;
                }
                else
                {
                    view.Text = value;
                    view.Visibility = ViewStates.Visible;
                }
            }
        }

        private sealed class TermDiffCallback(List<GlossaryTermItem> oldList, List<GlossaryTermItem> newList)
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

    private sealed class OpenDocumentResultCallback(GlossaryActivity owner)
        : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            if (result is ActivityResult activityResult)
                owner.HandleOpenDocumentResult(activityResult);
        }
    }

    private sealed class GlossaryInsetsListener(
        View? topBar,
        View? coordinator,
        View? tryContainer)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        private readonly int topPadLeft = topBar?.PaddingLeft ?? 0;
        private readonly int topPadTop = topBar?.PaddingTop ?? 0;
        private readonly int topPadRight = topBar?.PaddingRight ?? 0;
        private readonly int topPadBottom = topBar?.PaddingBottom ?? 0;

        private readonly int coordPadLeft = coordinator?.PaddingLeft ?? 0;
        private readonly int coordPadTop = coordinator?.PaddingTop ?? 0;
        private readonly int coordPadRight = coordinator?.PaddingRight ?? 0;
        private readonly int coordPadBottom = coordinator?.PaddingBottom ?? 0;

        private readonly int tryPadLeft = tryContainer?.PaddingLeft ?? 0;
        private readonly int tryPadTop = tryContainer?.PaddingTop ?? 0;
        private readonly int tryPadRight = tryContainer?.PaddingRight ?? 0;
        private readonly int tryPadBottom = tryContainer?.PaddingBottom ?? 0;

        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets == null) return insets;
            var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
            var ime = insets.GetInsets(WindowInsetsCompat.Type.Ime());
            if (bars == null) return insets;

            topBar?.SetPadding(topPadLeft + bars.Left, topPadTop + bars.Top, topPadRight + bars.Right, topPadBottom);
            coordinator?.SetPadding(coordPadLeft + bars.Left, coordPadTop, coordPadRight + bars.Right, coordPadBottom);

            var bottomInset = Math.Max(bars.Bottom, ime?.Bottom ?? 0);
            tryContainer?.SetPadding(tryPadLeft + bars.Left, tryPadTop, tryPadRight + bars.Right, tryPadBottom + bottomInset);
            return insets;
        }
    }
}
