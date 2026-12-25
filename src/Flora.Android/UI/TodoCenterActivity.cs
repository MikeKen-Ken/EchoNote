using System.Text;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Flora.App.Core;
using Flora.Localization;
using ColorStateList = Android.Content.Res.ColorStateList;
using FileProvider = AndroidX.Core.Content.FileProvider;
using Orientation = Android.Widget.Orientation;
using Path = System.IO.Path;

namespace Flora.App.UI;

/// Cross-meeting action item center on Android: keyword search, owner filtering, completion toggle,
/// jump to source meeting, and .ics calendar export.
[Activity(
    Name = "app.echonote.mobile.UI.TodoCenterActivity",
    Exported = false,
    Theme = "@style/Theme.Flora",
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize)]
[Register("app.echonote.mobile.UI.TodoCenterActivity")]
public sealed class TodoCenterActivity : AppCompatActivity
{
    private const string StateFilterMode = "todo_filter_mode";
    private const string StateSelectedOwner = "todo_selected_owner";
    private const string StateSearchQuery = "todo_search_query";
    private const int SearchDebounceMs = 120;

    private int ColorInk => AndroidTheme.ColorOf(this, Resource.Color.flora_ink);
    private int ColorMuted => AndroidTheme.ColorOf(this, Resource.Color.flora_muted);
    private int ColorFaint => AndroidTheme.ColorOf(this, Resource.Color.flora_faint);
    private int ColorLine => AndroidTheme.ColorOf(this, Resource.Color.flora_line);
    private int ColorGround => AndroidTheme.ColorOf(this, Resource.Color.flora_ground);
    private int ColorSurface => AndroidTheme.ColorOf(this, Resource.Color.flora_surface);
    private int ColorPrimary => AndroidTheme.ColorOf(this, Resource.Color.flora_primary);
    private int ColorPrimarySoft => AndroidTheme.ColorOf(this, Resource.Color.flora_primary_soft);
    private int ColorWarnBg => AndroidTheme.ColorOf(this, Resource.Color.flora_warn_bg);
    private int ColorWarnInk => AndroidTheme.ColorOf(this, Resource.Color.flora_warn_text);

    private AndroidAppModel Model => FloraApplication.CurrentModel;

    private readonly Handler uiHandler = new(Looper.MainLooper!);
    private Java.Lang.Runnable? searchDebounceRunnable;

    private TextView? statsText;
    private MaterialButton? exportBtn;
    private EditText? searchInput;
    private ImageButton? searchClearBtn;
    private readonly TextView[] filterTabs = new TextView[3];
    private HorizontalScrollView? ownerScroll;
    private LinearLayout? ownerChipRow;
    private LinearLayout? listContainer;

    private int filterMode; // 0 = pending, 1 = all, 2 = done
    private string selectedOwner = "";
    private string searchQuery = "";
    private string? lastOwnersRenderKey;
    private bool suppressSearchChange;
    private bool skipNextStartRender;
    private List<TodoEntry> currentFiltered = [];

    public static Intent CreateIntent(Context context) => new(context, typeof(TodoCenterActivity));

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState != null)
        {
            filterMode = Math.Clamp(savedInstanceState.GetInt(StateFilterMode, 0), 0, 2);
            selectedOwner = savedInstanceState.GetString(StateSelectedOwner, "") ?? "";
            searchQuery = (savedInstanceState.GetString(StateSearchQuery, "") ?? "").Trim();
        }
        BuildUi();
        if (searchQuery.Length > 0 && searchInput != null)
        {
            suppressSearchChange = true;
            searchInput.Text = searchQuery;
            suppressSearchChange = false;
            UpdateSearchClearVisibility();
        }
        RenderList();
        skipNextStartRender = true;
    }

    protected override void OnStart()
    {
        base.OnStart();
        Model.Store.Changed += OnStoreChanged;
        if (skipNextStartRender)
        {
            skipNextStartRender = false;
        }
        else
        {
            RenderList();
        }
    }

    protected override void OnStop()
    {
        Model.Store.Changed -= OnStoreChanged;
        CancelSearchDebounce();
        base.OnStop();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutInt(StateFilterMode, filterMode);
        outState.PutString(StateSelectedOwner, selectedOwner);
        outState.PutString(StateSearchQuery, searchQuery);
    }

    protected override void OnDestroy()
    {
        Model.Store.Changed -= OnStoreChanged;
        CancelSearchDebounce();
        base.OnDestroy();
    }

    private void OnStoreChanged() => Model.Ui(() =>
    {
        if (!IsFinishing && !IsDestroyed) RenderList();
    });

    private int Dp(float value) => (int)Math.Round(value * Resources!.DisplayMetrics!.Density);

    private void BuildUi()
    {
        var dp = Resources!.DisplayMetrics!.Density;
        var root = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent),
        };
        root.SetBackgroundColor(new Color(ColorGround));

        // Top Bar
        var topBar = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        topBar.SetGravity(GravityFlags.CenterVertical);
        topBar.SetBackgroundColor(new Color(ColorSurface));
        topBar.SetPadding(Dp(8), Dp(10), Dp(14), Dp(10));

        var backBtn = new ImageButton(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(40), Dp(40)),
            ContentDescription = L.T("返回"),
        };
        backBtn.SetBackgroundColor(Color.Transparent);
        backBtn.SetImageResource(Resource.Drawable.ic_arrow_back);
        backBtn.Click += (_, _) => Finish();
        topBar.AddView(backBtn);

        var titleCol = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        titleCol.SetPadding(Dp(6), 0, Dp(8), 0);
        var title = new TextView(this) { Text = L.T("全局待办中心"), TextSize = 17f };
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.SetTextColor(new Color(ColorInk));
        statsText = new TextView(this) { TextSize = 12f };
        statsText.SetTextColor(new Color(ColorMuted));
        titleCol.AddView(title);
        titleCol.AddView(statsText);
        topBar.AddView(titleCol);

        exportBtn = new MaterialButton(this)
        {
            Text = L.T("导出 .ics"),
            TextSize = 12f,
            CornerRadius = Dp(16),
            InsetTop = 0,
            InsetBottom = 0,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(34)),
        };
        exportBtn.SetMinWidth(0);
        exportBtn.SetMinimumWidth(0);
        exportBtn.SetPadding(Dp(12), 0, Dp(12), 0);
        exportBtn.BackgroundTintList = ColorStateList.ValueOf(new Color(ColorPrimarySoft));
        exportBtn.SetTextColor(new Color(ColorPrimary));
        exportBtn.Click += (_, _) => ShareIcs(currentFiltered);
        topBar.AddView(exportBtn);

        root.AddView(topBar);

        // Keyword Search Bar
        var searchStrip = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        searchStrip.SetBackgroundColor(new Color(ColorSurface));
        searchStrip.SetPadding(Dp(16), Dp(2), Dp(16), Dp(8));

        var searchBox = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        searchBox.SetGravity(GravityFlags.CenterVertical);
        searchBox.SetPadding(Dp(10), Dp(2), Dp(6), Dp(2));
        var searchBg = LiveNotesViewBuilder.MakeRounded(ColorGround, 11 * dp);
        searchBg.SetStroke(Math.Max(1, Dp(1)), new Color(ColorLine));
        searchBox.Background = searchBg;

        var searchIcon = new ImageView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(18), Dp(18))
            {
                RightMargin = Dp(8),
            },
        };
        searchIcon.SetImageResource(Resource.Drawable.ic_search);
        searchIcon.SetColorFilter(new Color(ColorFaint));
        searchBox.AddView(searchIcon);

        var input = new EditText(this)
        {
            Hint = L.T("搜索待办、负责人或会议…"),
            TextSize = 13.5f,
            InputType = InputTypes.ClassText,
            ImeOptions = ImeAction.Search,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        input.SetSingleLine(true);
        input.SetBackgroundColor(Color.Transparent);
        input.SetTextColor(new Color(ColorInk));
        input.SetHintTextColor(new Color(ColorFaint));
        input.SetPadding(0, Dp(7), 0, Dp(7));
        input.TextChanged += (_, _) => OnSearchTextChanged();
        input.EditorAction += (_, args) =>
        {
            if (args.ActionId == ImeAction.Search || args.ActionId == ImeAction.Done)
            {
                HideKeyboard(input);
                CancelSearchDebounce();
                RenderList();
                args.Handled = true;
            }
        };
        searchInput = input;
        searchBox.AddView(input);

        searchClearBtn = new ImageButton(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(Dp(30), Dp(30)),
            ContentDescription = L.T("清除搜索"),
            Visibility = ViewStates.Gone,
        };
        searchClearBtn.SetBackgroundColor(Color.Transparent);
        searchClearBtn.SetImageResource(Resource.Drawable.ic_close);
        searchClearBtn.SetColorFilter(new Color(ColorMuted));
        searchClearBtn.Click += (_, _) => ClearSearch();
        searchBox.AddView(searchClearBtn);

        searchStrip.AddView(searchBox);
        root.AddView(searchStrip);

        // Status Filter Bar
        var filterRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        filterRow.SetBackgroundColor(new Color(ColorSurface));
        filterRow.SetPadding(Dp(16), Dp(2), Dp(16), Dp(8));
        string[] labels = [L.T("待完成"), L.T("全部"), L.T("已完成")];
        for (var i = 0; i < 3; i++)
        {
            var idx = i;
            var tab = new TextView(this)
            {
                Text = labels[i],
                TextSize = 13f,
                Gravity = GravityFlags.Center,
                Clickable = true,
                Focusable = true,
                LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
                {
                    RightMargin = Dp(8),
                },
            };
            tab.SetPadding(Dp(14), Dp(6), Dp(14), Dp(6));
            tab.Click += (_, _) => { filterMode = idx; RenderList(); };
            filterTabs[i] = tab;
            filterRow.AddView(tab);
        }
        root.AddView(filterRow);

        // Owner Filter Capsule Row (horizontally scrollable, shown when owners exist)
        ownerScroll = new HorizontalScrollView(this)
        {
            HorizontalScrollBarEnabled = false,
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        ownerScroll.SetBackgroundColor(new Color(ColorSurface));
        ownerScroll.SetClipToPadding(false);
        ownerScroll.SetPadding(Dp(16), 0, Dp(16), Dp(10));

        ownerChipRow = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent),
        };
        ownerScroll.AddView(ownerChipRow);
        root.AddView(ownerScroll);

        root.AddView(MakeDivider());

        var scroll = new ScrollView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f),
        };
        scroll.SetClipToPadding(false);
        listContainer = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent),
        };
        listContainer.SetPadding(Dp(14), Dp(12), Dp(14), Dp(28));
        scroll.AddView(listContainer);
        root.AddView(scroll);

        ViewCompat.SetOnApplyWindowInsetsListener(root, new InsetListener(topBar, Dp(10), scroll, Dp(12)));
        SetContentView(root);
    }

    private void OnSearchTextChanged()
    {
        if (suppressSearchChange) return;
        searchQuery = (searchInput?.Text ?? "").Trim();
        UpdateSearchClearVisibility();
        CancelSearchDebounce();
        if (searchQuery.Length == 0)
        {
            RenderList();
            return;
        }

        searchDebounceRunnable = new Java.Lang.Runnable(() =>
        {
            searchDebounceRunnable = null;
            if (!IsFinishing && !IsDestroyed) RenderList();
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
        RenderList();
    }

    private void UpdateSearchClearVisibility()
    {
        if (searchClearBtn != null)
            searchClearBtn.Visibility = searchQuery.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    private void CancelSearchDebounce()
    {
        if (searchDebounceRunnable == null) return;
        uiHandler.RemoveCallbacks(searchDebounceRunnable);
        searchDebounceRunnable = null;
    }

    private void HideKeyboard(View target)
    {
        var imm = GetSystemService(Context.InputMethodService) as InputMethodManager;
        imm?.HideSoftInputFromWindow(target.WindowToken, HideSoftInputFlags.None);
    }

    private void RenderOwnerChips(IReadOnlyList<string> owners, float dp)
    {
        if (ownerScroll == null || ownerChipRow == null) return;
        if (owners.Count == 0)
        {
            selectedOwner = "";
            ownerScroll.Visibility = ViewStates.Gone;
            if (lastOwnersRenderKey != "")
            {
                ownerChipRow.RemoveAllViews();
                lastOwnersRenderKey = "";
            }
            return;
        }

        if (selectedOwner.Length > 0 && !owners.Any(o => string.Equals(o, selectedOwner, StringComparison.CurrentCultureIgnoreCase)))
            selectedOwner = "";

        ownerScroll.Visibility = ViewStates.Visible;
        var key = selectedOwner + "\0" + string.Join("\0", owners);
        if (string.Equals(key, lastOwnersRenderKey, StringComparison.Ordinal)) return;
        lastOwnersRenderKey = key;

        ownerChipRow.RemoveAllViews();
        AddOwnerChip(L.T("全部负责人"), "", dp);
        foreach (var owner in owners)
            AddOwnerChip(owner, owner, dp);
    }

    private void AddOwnerChip(string label, string value, float dp)
    {
        if (ownerChipRow == null) return;
        var active = string.Equals(selectedOwner, value, StringComparison.CurrentCultureIgnoreCase);
        var chip = new TextView(this)
        {
            Text = label,
            TextSize = 12f,
            Gravity = GravityFlags.Center,
            Clickable = true,
            Focusable = true,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = Dp(7),
            },
        };
        chip.SetPadding(Dp(11), Dp(5), Dp(11), Dp(5));
        chip.SetTextColor(new Color(active ? ColorPrimary : ColorMuted));
        chip.SetTypeface(null, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        chip.Background = LiveNotesViewBuilder.MakeRounded(active ? ColorPrimarySoft : ColorGround, 13 * dp);
        chip.Click += (_, _) =>
        {
            selectedOwner = value;
            RenderList();
        };
        ownerChipRow.AddView(chip);
    }

    private void RenderList()
    {
        if (listContainer == null) return;
        var dp = Resources!.DisplayMetrics!.Density;
        var all = TodoCenter.Collect(Model.Store);
        var pending = all.Count(t => !t.Done);
        var done = all.Count(t => t.Done);

        var owners = all
            .Select(t => t.Owner)
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o!.Trim())
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(o => o, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        RenderOwnerChips(owners, dp);

        for (var i = 0; i < 3; i++)
        {
            var active = filterMode == i;
            filterTabs[i].SetTextColor(new Color(active ? ColorPrimary : ColorMuted));
            filterTabs[i].SetTypeface(null, active ? TypefaceStyle.Bold : TypefaceStyle.Normal);
            filterTabs[i].Background = LiveNotesViewBuilder.MakeRounded(active ? ColorPrimarySoft : ColorGround, 14 * dp);
        }

        var filtered = all.Where(t =>
        {
            if (filterMode == 0 && t.Done) return false;
            if (filterMode == 2 && !t.Done) return false;
            if (selectedOwner.Length > 0 && !string.Equals(t.Owner, selectedOwner, StringComparison.CurrentCultureIgnoreCase))
                return false;
            if (searchQuery.Length > 0
                && !t.Text.Contains(searchQuery, StringComparison.CurrentCultureIgnoreCase)
                && !t.SessionTitle.Contains(searchQuery, StringComparison.CurrentCultureIgnoreCase)
                && !t.GroupName.Contains(searchQuery, StringComparison.CurrentCultureIgnoreCase)
                && !(t.Owner?.Contains(searchQuery, StringComparison.CurrentCultureIgnoreCase) == true))
                return false;
            return true;
        }).ToList();

        if (statsText != null)
        {
            var hasRefine = searchQuery.Length > 0 || selectedOwner.Length > 0;
            statsText.Text = hasRefine
                ? L.F("匹配 {0} 项 · 待完成 {1} · 已完成 {2}", filtered.Count, pending, done)
                : L.F("待完成 {0} · 已完成 {1}", pending, done);
        }

        currentFiltered = filtered;
        if (exportBtn != null) exportBtn.Enabled = filtered.Count > 0;

        listContainer.RemoveAllViews();
        if (filtered.Count == 0)
        {
            var empty = new TextView(this)
            {
                Text = all.Count == 0
                    ? L.T("生成会议纪要后，AI 提炼的待办事项会自动汇总到这里。")
                    : L.T("当前筛选条件下没有待办"),
                TextSize = 13.5f,
                Gravity = GravityFlags.Center,
            };
            empty.SetTextColor(new Color(ColorMuted));
            empty.SetPadding(Dp(20), Dp(48), Dp(20), Dp(20));
            listContainer.AddView(empty);
            return;
        }

        foreach (var item in filtered)
            listContainer.AddView(BuildTodoCard(item, dp));
    }

    private View BuildTodoCard(TodoEntry item, float dp)
    {
        var card = new MaterialCardView(this)
        {
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                BottomMargin = Dp(10),
            },
            Radius = 13 * dp,
            CardElevation = 0,
            StrokeWidth = Math.Max(1, Dp(1)),
            StrokeColor = ColorLine,
        };
        card.SetCardBackgroundColor(new Color(item.Done ? ColorGround : ColorSurface));

        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetPadding(Dp(12), Dp(12), Dp(12), Dp(12));

        var check = new CheckBox(this) { Checked = item.Done };
        check.Click += (_, _) => Model.Store.ToggleTodoDone(item.SessionId, item.Text, item.Owner, item.Due);
        row.AddView(check);

        var content = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            LayoutParameters = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f),
        };
        content.SetPadding(Dp(4), Dp(2), 0, 0);

        var text = new TextView(this) { Text = item.Text, TextSize = 14f };
        text.SetTextColor(new Color(item.Done ? ColorFaint : ColorInk));
        text.SetLineSpacing(0f, 1.3f);
        if (item.Done) text.PaintFlags |= PaintFlags.StrikeThruText;
        content.AddView(text);

        var meta = new LinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = Dp(6),
            },
        };
        meta.SetGravity(GravityFlags.CenterVertical);

        if (!string.IsNullOrWhiteSpace(item.Owner))
            meta.AddView(MakeChip(item.Owner, ColorPrimarySoft, ColorPrimary, dp));
        if (!string.IsNullOrWhiteSpace(item.Due))
        {
            var urgent = !item.Done && item.DueDate.HasValue && item.DueDate.Value.Date <= DateTime.Today.AddDays(1);
            meta.AddView(MakeChip($"◷ {item.Due}", urgent ? ColorWarnBg : ColorGround, urgent ? ColorWarnInk : ColorMuted, dp));
        }

        var source = new TextView(this)
        {
            Text = string.IsNullOrWhiteSpace(item.SessionId) ? item.SessionTitle : $"{item.SessionTitle} ↗",
            TextSize = 12f,
            Clickable = !string.IsNullOrWhiteSpace(item.SessionId),
            Focusable = !string.IsNullOrWhiteSpace(item.SessionId),
        };
        source.SetSingleLine(true);
        source.Ellipsize = TextUtils.TruncateAt.End;
        source.SetTextColor(new Color(string.IsNullOrWhiteSpace(item.SessionId) ? ColorMuted : ColorPrimary));
        if (!string.IsNullOrWhiteSpace(item.SessionId))
            source.Click += (_, _) => StartActivity(SessionDetailActivity.CreateIntent(this, item.SessionId));
        meta.AddView(source);

        content.AddView(meta);
        row.AddView(content);
        card.AddView(row);
        return card;
    }

    private TextView MakeChip(string text, int bg, int fg, float dp)
    {
        var tv = new TextView(this)
        {
            Text = text,
            TextSize = 11.5f,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
            {
                RightMargin = Dp(6),
            },
        };
        tv.SetTextColor(new Color(fg));
        tv.SetPadding(Dp(7), Dp(2), Dp(7), Dp(2));
        tv.Background = LiveNotesViewBuilder.MakeRounded(bg, 7 * dp);
        return tv;
    }

    private void ShareIcs(IReadOnlyList<TodoEntry> entries)
    {
        if (entries.Count == 0) return;
        try
        {
            var dir = Path.Combine(CacheDir!.AbsolutePath, "exports");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"EchoNote-Todos-{DateTime.Now:yyyyMMdd-HHmm}.ics");
            File.WriteAllText(path, TodoCenter.ExportIcs(entries, L.T("拾声会议待办")), new UTF8Encoding(false));
            var uri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", new Java.IO.File(path));
            var intent = new Intent(Intent.ActionSend);
            intent.SetType("text/calendar");
            intent.PutExtra(Intent.ExtraStream, uri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            StartActivity(Intent.CreateChooser(intent, L.T("导出日历 (.ics)")));
        }
        catch
        {
            Toast.MakeText(this, L.T("导出失败"), ToastLength.Short)?.Show();
        }
    }

    private View MakeDivider()
    {
        var v = new View(this) { LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Math.Max(1, Dp(1))) };
        v.SetBackgroundColor(new Color(ColorLine));
        return v;
    }

    private sealed class InsetListener(View topBar, int baseTopPad, View scroll, int baseBottomPad)
        : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(View? v, WindowInsetsCompat? insets)
        {
            if (insets != null)
            {
                var bars = insets.GetInsets(WindowInsetsCompat.Type.SystemBars());
                if (bars != null)
                {
                    topBar.SetPadding(topBar.PaddingLeft, baseTopPad + bars.Top, topBar.PaddingRight, topBar.PaddingBottom);
                    scroll.SetPadding(scroll.PaddingLeft, scroll.PaddingTop, scroll.PaddingRight, baseBottomPad + bars.Bottom);
                }
            }
            return insets;
        }
    }
}
