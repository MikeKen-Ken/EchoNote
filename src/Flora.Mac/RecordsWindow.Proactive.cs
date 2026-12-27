using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Flora.Localization;

namespace Flora.Mac;

public partial class RecordsWindow
{
    private sealed record MacCloseoutGroupOption(string? Id, string Name);

    private void WireProactive() => model.PostMeetingBundleChanged += OnDetailPostMeetingBundleChanged;
    private void UnwireProactive() => model.PostMeetingBundleChanged -= OnDetailPostMeetingBundleChanged;

    private void OnDetailPostMeetingBundleChanged(PostMeetingCloseoutBundle? bundle) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!isClosed) RefreshDetailCloseoutCard(bundle);
        });

    private void RefreshDetailCloseoutCard(PostMeetingCloseoutBundle? bundle)
    {
        if (bundle != null && string.Equals(bundle.SessionId, selected, StringComparison.Ordinal))
            DetailCloseoutHost.Content = BuildMacCloseoutCard(this, model, bundle);
        else
            DetailCloseoutHost.Content = null;
    }

    internal static Control BuildMacCloseoutCard(TopLevel hostTopLevel, MacAppModel appModel, PostMeetingCloseoutBundle bundle)
    {
        var cardStack = new StackPanel { Spacing = 8 };
        AppendCloseoutHeader(cardStack, appModel, bundle);
        var todoChecks = AppendCloseoutTodos(cardStack, bundle);
        var termChecks = AppendCloseoutTerms(cardStack, bundle);
        var (memoryChecks, groupBox) = AppendCloseoutMemories(cardStack, appModel, bundle);
        var authMcpCheck = AppendCloseoutMcp(cardStack, bundle);

        var resultText = new TextBlock { FontSize = 11.5, Foreground = Palette.OnAirText, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var confirmBtn = new Button { Content = L.T("确认并执行所选收口"), Classes = { "primary" }, Padding = new Thickness(12, 5), FontSize = 12 };
        var copyPromptBtn = new Button { Content = L.T("复制 IDE MCP 指令"), Padding = new Thickness(10, 5), FontSize = 12 };

        copyPromptBtn.Click += (_, _) => _ = CopyIdePromptAsync(hostTopLevel, appModel, bundle.IdeMcpPrompt, resultText);
        confirmBtn.Click += (_, _) =>
        {
            var todoIds = todoChecks.Where(x => x.CanToggle && x.Box.IsChecked == true).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var termIds = termChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var memIds = memoryChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var targetGroup = (groupBox?.SelectedItem as MacCloseoutGroupOption)?.Id;
            var authMcp = authMcpCheck is { IsEnabled: true, IsChecked: true };

            var res = appModel.ConfirmPostMeetingBundle(
                bundle,
                new PostMeetingConfirmSelection(todoIds, termIds, memIds, authMcp, targetGroup));

            if (authMcp && !string.IsNullOrWhiteSpace(bundle.IdeMcpPrompt))
                _ = CopyIdePromptAsync(hostTopLevel, appModel, bundle.IdeMcpPrompt, resultText);

            var summary = L.F("已确认收口：待办 +{0}、词库 +{1}、记忆 +{2}{3}",
                res.AddedTodos, res.AddedTerms, res.AddedMemories, res.AuthorizedMcp ? L.T("、已授权 MCP 并复制指令") : "");
            appModel.Say(summary);
        };

        cardStack.Children.Add(new WrapPanel { ItemSpacing = 8, LineSpacing = 4, Children = { confirmBtn, copyPromptBtn, resultText } });

        return new Border
        {
            Background = Palette.Surface,
            BorderBrush = Palette.PrimarySoftBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12),
            Margin = new Thickness(0, 0, 0, 12),
            Child = cardStack,
        };
    }

    private static void AppendCloseoutHeader(StackPanel cardStack, MacAppModel appModel, PostMeetingCloseoutBundle bundle)
    {
        var dismissBtn = new Button { Content = L.T("暂不处理"), Classes = { "ghost" }, FontSize = 11.5, Padding = new Thickness(6, 2) };
        dismissBtn.Click += (_, _) => appModel.DismissPostMeetingBundle(bundle.SessionId);

        var header = new DockPanel();
        DockPanel.SetDock(dismissBtn, Dock.Right);
        header.Children.Add(dismissBtn);
        header.Children.Add(new TextBlock { Text = L.T("会后统一收口"), FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Ink, VerticalAlignment = VerticalAlignment.Center });
        cardStack.Children.Add(header);
        cardStack.Children.Add(new TextBlock { Text = L.T("勾选后一键写入对应本地库；未点击确认前不会修改任何待办、词库、记忆或 MCP 授权。"), FontSize = 11.5, Foreground = Palette.Muted, TextWrapping = TextWrapping.Wrap });
    }

    private static List<(string Id, CheckBox Box, bool CanToggle)> AppendCloseoutTodos(StackPanel cardStack, PostMeetingCloseoutBundle bundle)
    {
        var todoChecks = new List<(string Id, CheckBox Box, bool CanToggle)>();
        if (bundle.Todos.Count == 0) return todoChecks;
        cardStack.Children.Add(new TextBlock { Text = L.T("提取待办（写入待办中心）"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary });
        foreach (var t in bundle.Todos)
        {
            var meta = string.Join(" · ", new[] { t.Owner, t.Due }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var label = string.IsNullOrEmpty(meta) ? t.Text : $"{t.Text} ({meta})";
            if (t.AlreadyConfirmed) label = L.F("{0} [已确认]", label);
            var cb = new CheckBox
            {
                IsChecked = !t.AlreadyConfirmed,
                IsEnabled = !t.AlreadyConfirmed,
                Content = new TextBlock { Text = label, FontSize = 12, Foreground = Palette.Ink, TextWrapping = TextWrapping.Wrap },
            };
            todoChecks.Add((t.Id, cb, !t.AlreadyConfirmed));
            cardStack.Children.Add(cb);
        }
        return todoChecks;
    }

    private static List<(string Id, CheckBox Box)> AppendCloseoutTerms(StackPanel cardStack, PostMeetingCloseoutBundle bundle)
    {
        var termChecks = new List<(string Id, CheckBox Box)>();
        if (bundle.Terms.Count == 0) return termChecks;
        cardStack.Children.Add(new TextBlock { Text = L.T("候选术语（加入词库）"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary });
        foreach (var term in bundle.Terms)
        {
            var heard = term.Heard.Count > 0 ? $" ← {string.Join(", ", term.Heard)}" : "";
            var cb = new CheckBox
            {
                IsChecked = true,
                Content = new TextBlock { Text = $"{term.Name}{heard}", FontSize = 12, Foreground = Palette.Ink, TextWrapping = TextWrapping.Wrap },
            };
            termChecks.Add((term.Id, cb));
            cardStack.Children.Add(cb);
        }
        return termChecks;
    }

    private static (List<(string Id, CheckBox Box)> Checks, ComboBox? GroupBox) AppendCloseoutMemories(
        StackPanel cardStack,
        MacAppModel appModel,
        PostMeetingCloseoutBundle bundle)
    {
        var memoryChecks = new List<(string Id, CheckBox Box)>();
        if (bundle.Memories.Count == 0) return (memoryChecks, null);
        var groupOptions = new List<MacCloseoutGroupOption> { new(null, L.T("未选分组")) };
        foreach (var g in appModel.Store.Groups) groupOptions.Add(new(g.Id, g.Name));
        var groupBox = new ComboBox
        {
            ItemsSource = groupOptions,
            SelectedItem = groupOptions.FirstOrDefault(o => string.Equals(o.Id, bundle.GroupId, StringComparison.Ordinal)) ?? groupOptions[0],
            MinWidth = 130,
            FontSize = 11,
        };
        var memHdr = new DockPanel();
        DockPanel.SetDock(groupBox, Dock.Right);
        memHdr.Children.Add(groupBox);
        memHdr.Children.Add(new TextBlock { Text = L.T("关键决定与约束（沉淀至项目记忆）"), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center });
        cardStack.Children.Add(memHdr);
        foreach (var mem in bundle.Memories)
        {
            var cb = new CheckBox
            {
                IsChecked = true,
                Content = new TextBlock { Text = $"[{mem.Kind}] {mem.Text}", FontSize = 12, Foreground = Palette.Ink, TextWrapping = TextWrapping.Wrap },
            };
            memoryChecks.Add((mem.Id, cb));
            cardStack.Children.Add(cb);
        }
        return (memoryChecks, groupBox);
    }

    private static CheckBox? AppendCloseoutMcp(StackPanel cardStack, PostMeetingCloseoutBundle bundle)
    {
        if (!bundle.CanAuthorizeMcp) return null;
        var authMcpCheck = new CheckBox
        {
            IsEnabled = !bundle.AlreadyAuthorizedMcp,
            IsChecked = !bundle.AlreadyAuthorizedMcp,
            Content = new TextBlock
            {
                Text = bundle.AlreadyAuthorizedMcp
                    ? L.T("此会议已在 meeting-access.json 授权列表中")
                    : L.T("将此会议加入 meeting-access.json（允许 IDE MCP 只读查询）"),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette.Ink,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        var promptPreview = new TextBox
        {
            Text = bundle.IdeMcpPrompt,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 76,
            FontSize = 11,
            Background = Palette.FieldBg,
            Foreground = Palette.Muted,
        };
        cardStack.Children.Add(new Border
        {
            Background = Palette.SurfaceAlt,
            BorderBrush = Palette.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Child = new StackPanel { Spacing = 6, Children = { authMcpCheck, promptPreview } },
        });
        return authMcpCheck;
    }

    private static async Task CopyIdePromptAsync(TopLevel hostTopLevel, MacAppModel appModel, string prompt, TextBlock status)
    {
        if (string.IsNullOrWhiteSpace(prompt) || hostTopLevel.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(prompt);
        status.Text = L.T("已复制 IDE MCP 指令");
        appModel.Say(L.T("已复制 IDE MCP 指令"));
    }
}
