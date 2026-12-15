using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Flora.App;

/// Developer switch --snapshot <folder>: renders every window to PNG off screen, then quits. For
/// checking the UI without taking over the desktop (and the capture-proof panels render too).
public static class Snapshot
{
    private static void CheckPanes(ReadingPanes panes, FrameworkElement transcript, FrameworkElement minutes)
    {
        Rect Bounds(FrameworkElement view) => new(view.TranslatePoint(new Point(), panes), view.RenderSize);
        var a = Bounds(transcript);
        var b = Bounds(minutes);
        if (!transcript.IsVisible || !minutes.IsVisible || Math.Min(a.Height, b.Height) < 40 ||
            Math.Min(a.Width, b.Width) < 120 || (a.Right > b.Left + 1 && a.Bottom > b.Top + 1) ||
            b.Right > panes.ActualWidth + 1 || b.Bottom > panes.ActualHeight + 1)
            throw new InvalidOperationException($"Parallel meeting panes: {panes.Name} {panes.RenderSize}, transcript {a}, minutes {b}");
    }

    public static async Task Run(AppModel model, string folder, bool demo = false)
    {
        Directory.CreateDirectory(folder);
        // Show what the app looks like set up: translation on, past the first-run wizard.
        model.Settings.TranslationOn = true;
        model.Settings.OnboardingDone = true;
        // FLORA_SNAPSHOT_READING_SCALE=1.5 / FLORA_SNAPSHOT_SUBTITLE_SIZE=48: render at another text size.
        if (double.TryParse(Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_READING_SCALE"), out var reading)) model.SetReadingScale(reading);
        if (double.TryParse(Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_SUBTITLE_SIZE"), out var subtitleSize)) model.Settings.SubtitleFontSize = subtitleSize;
        var latest = model.Store.All.FirstOrDefault(s => s.Lines.Count > 0);
        if (latest != null && latest.Notes == null) model.Store.SetNotes(latest.Id, Sample());
        // The glossary at work: a line it corrected (underlined), and a term the AI found misheard.
        if (latest != null)
            model.Store.Mutate(latest.Id, s =>
            {
                if (s.Lines.FirstOrDefault(l => l.Src.Contains("压测")) is { } line) line.Fixes = [new LineFix { From = "鸭测", To = "压测" }];
                if (s.Notes is { } n)
                {
                    n.Terms.RemoveAll(t => t.Name == "压测");
                    n.Terms.Insert(0, new NoteTerm { Name = "压测", Note = "压力测试", Heard = ["鸭测"] });
                }
            });

        var firstRun = new SetupWindow(model);
        Save(firstRun, folder, "setup", keepOpen: true);
        firstRun.WeChatBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        var firstChat = firstRun.OwnedWindows.OfType<WeChatWindow>().Single();
        firstChat.CloseBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (firstChat.IsVisible) throw new InvalidOperationException("Chat did not close");
        if (demo)
        {
            firstRun.InboxBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            firstRun.OwnedWindows.OfType<InboxWindow>().Single().Close();
        }
        firstRun.Close();
        if (demo && latest != null)
        {
            var mediaFolder = Path.Combine(model.Store.Folder(latest.Id), "pocket-media");
            await PocketMedia.AddAsync(mediaFolder, 15, "txt", new MemoryStream("确认交付时间，周五前回访。"u8.ToArray()));
        }
        var main = new MainWindow(model);
        Save(main, folder, "main-notes", keepOpen: true);
        if (main.FindName("TabLines") != null || main.FindName("TabNotes") != null)
            throw new InvalidOperationException("Duplicate record selectors");
        if (latest != null) CheckPanes(main.RecordPanes, main.LinesList, main.NotesScroll);
        if (demo && latest != null && !main.MediaCard.IsVisible)
            throw new InvalidOperationException("Recording attachment missing");
        SaveElement((FrameworkElement)main.NotesHost.Content, folder, "main-notes-terms", Theme.Surface);
        if (demo && latest != null)
        {
            var at = ((System.Windows.Controls.DockPanel)main.MediaRows.Children[0]).Children[0];
            ((System.Windows.Controls.Button)at).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            main.UpdateLayout();
            int nearest = Enumerable.Range(0, latest.Lines.Count).MinBy(i => Math.Abs(latest.Lines[i].T - 15));
            if (main.LinesList.ItemContainerGenerator.ContainerFromIndex(nearest) is not FrameworkElement row ||
                !row.IsVisible || row.TranslatePoint(new Point(), main.LinesList).Y >= main.LinesList.ActualHeight)
                throw new InvalidOperationException("Attachment timestamp navigation failed");
        }
        Save(main, folder, "main-lines", keepOpen: true);
        if (latest != null) CheckPanes(main.RecordPanes, main.LinesList, main.NotesScroll);
        main.Height = main.MinHeight;
        main.Width = main.MinWidth;
        main.LiveBtn.Visibility = main.MergeBar.Visibility = Visibility.Visible;
        if (demo) main.AudioReplayBar.Visibility = Visibility.Visible;
        Save(main, folder, "main-compact", keepOpen: true);
        if (latest != null) CheckPanes(main.RecordPanes, main.LinesList, main.NotesScroll);
        if (demo && latest != null)
        {
            main.DetailHeader.ScrollToBottom();
            Save(main, folder, "main-compact-notes", keepOpen: true);
            CheckPanes(main.RecordPanes, main.LinesList, main.NotesScroll);
            main.DetailHeader.ScrollToTop();
            main.AudioReplayBar.Visibility = Visibility.Collapsed;
        }
        main.SidebarTools.ScrollToBottom();
        main.UpdateLayout();
        if (main.SidebarTools.ScrollableHeight - main.SidebarTools.VerticalOffset > 1)
            throw new InvalidOperationException("Sidebar cannot scroll to the merge controls");
        main.SidebarTools.ScrollToTop();
        main.UpdateLayout();
        if (main.SessionList.ActualHeight < 70 || main.AppName.ActualWidth < main.AppName.DesiredSize.Width - 1)
            throw new InvalidOperationException($"Sidebar too small: {main.SessionList.ActualHeight}, {main.AppName.ActualWidth}");
        main.WeChatBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        main.WeChatBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        var chat = main.OwnedWindows.OfType<WeChatWindow>().Single();
        if (demo)
        {
            await CheckWeChat(main, chat, folder);
            await CheckConversationCenter(main, model, folder);
            CheckProjectWorkflow(model, main, folder);
        }
        else chat.Close();
        if (demo)
        {
            main.InboxBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            main.InboxBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var inbox = main.OwnedWindows.OfType<InboxWindow>().Single();
            if (inbox.Notify.IsChecked == true || inbox.AutoNotes.IsChecked == true || inbox.Voices.IsChecked == true)
                throw new InvalidOperationException("Inbox features must be opt-in");
            Save(inbox, folder, "inbox-empty", keepOpen: true);
            inbox.Notify.IsChecked = true;
            inbox.Notify.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (!model.Inbox!.Automation.Notify) throw new InvalidOperationException("Notification setting");
            var queue = model.Inbox!.Queue;
            var sampleFolder = Directory.CreateDirectory(Path.Combine(Paths.Roaming, "inbox-demo")).FullName;
            queue.Watch(sampleFolder);
            foreach (var status in Enum.GetValues<InboxState>())
            {
                var file = Path.Combine(sampleFolder, $"EchoNote {(int)status + 1:D2}.wav");
                await File.WriteAllBytesAsync(file, [(byte)status]);
                var entry = await queue.AddAsync(file);
                queue.Change(entry.Id, status);
            }
            inbox.Refresh();
            if (inbox.Rows.Items.Count != 6 || !inbox.Open.IsEnabled) throw new InvalidOperationException("Inbox rows");
            inbox.Rows.SelectedIndex = 1;
            if (!inbox.Retry.IsEnabled) throw new InvalidOperationException("Retry");
            inbox.Retry.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!inbox.CancelJob.IsEnabled) throw new InvalidOperationException("Cancel");
            inbox.CancelJob.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!inbox.Retry.IsEnabled) throw new InvalidOperationException("Retry cancelled");
            inbox.Pause.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (!queue.Paused) throw new InvalidOperationException("Pause");
            inbox.Pause.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (queue.Paused) throw new InvalidOperationException("Resume");
            inbox.Width = inbox.MinWidth;
            inbox.Height = inbox.MinHeight;
            Save(inbox, folder, "inbox-compact");
            main.InboxBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var reopened = main.OwnedWindows.OfType<InboxWindow>().Single();
            if (reopened.Notify.IsChecked != true) throw new InvalidOperationException("Notification restore");
            if (reopened.Rows.Items.Count != 6) throw new InvalidOperationException("Inbox lost entries");
            reopened.Detach.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (queue.Folder != null) throw new InvalidOperationException("Detach");
            reopened.Close();
            Save(new PhoneWindow(model.Inbox.Phone), folder, "inbox-phone");
            if (latest != null && latest.Lines.Count > 0)
            {
                if (!main.OpenAt(latest.Id, latest.Lines[^1].T)) throw new InvalidOperationException("Jump to quote");
                Save(main, folder, "notes-source", keepOpen: true);
            }
        }
        main.Close();
        Save(TermFixWindow.ForSnapshot("网管", 2), folder, "term-fix");
        Save(LineEditWindow.ForSnapshot("发言人 1", "14:05", "超时的问题定位到了，是网关的配置不对。", "We found the timeout: the gateway was misconfigured."), folder, "line-edit");
        if (latest != null) Save(new SpeakersWindow(model, latest.Id), folder, "speakers");
        if (latest != null) Save(new AskMeetingWindow(model, latest.Id), folder, "ask-meeting");
        if (latest != null) Save(new ScratchpadWindow(latest, _ => { }), folder, "scratchpad");
        Save(new TodoCenterWindow(model, _ => { }), folder, "todos");
        Save(new GroupNameWindow(model.Store), folder, "group-new");
        var import = new MediaImportWindow(model);
        if (import.UseQwen.IsChecked == true) throw new InvalidOperationException("Import must be opt-in");
        Save(import, folder, "media-import", keepOpen: true);
        var hint = import.EngineHint.Text;
        import.UseQwen.IsChecked = true;
        Save(import, folder, "media-import-qwen", keepOpen: true);
        if (import.EngineHint.Text == hint || import.UseQwen.ActualWidth < import.UseQwen.DesiredSize.Width - 1)
            throw new InvalidOperationException("Missing Qwen details");
        if (import.SeparateVoices.IsChecked == true || !import.SeparateVoices.IsVisible)
            throw new InvalidOperationException("Speaker opt-in");
        import.SeparateVoices.IsChecked = true;
        Save(import, folder, "qwen-voices", keepOpen: true);
        import.UseQwen.IsChecked = false;
        if (import.SeparateVoices.IsChecked == true) throw new InvalidOperationException("Speaker reset");
        if (import.EngineHint.Text != hint) throw new InvalidOperationException("Original engine not restored");
        import.UseQwen.IsChecked = true;
        import.Close();
        var revisit = new MediaImportWindow(model);
        if (revisit.UseQwen.IsChecked == true || revisit.EngineHint.Text != hint)
            throw new InvalidOperationException("Import selection escaped its window");
        revisit.Close();
        // The AI page needs a service to show (snapshots work on a copy of the settings too).
        if (model.Settings.Providers.Count == 0)
        {
            model.Settings.Providers.Add(ProviderPreset.Find("ucloud").Create());
            model.Settings.Providers.Add(ProviderPreset.Find("deepseek").Create());
        }
        var settings = new SettingsWindow(model);
        Save(settings, folder, "settings", keepOpen: true);
        settings.Pages.SelectedIndex = 4;
        Save(settings, folder, "settings-sync", keepOpen: true);
        settings.Pages.SelectedIndex = 5;
        Save(settings, folder, "settings-general", keepOpen: true);
        settings.Pages.SelectedIndex = 1;
        Save(settings, folder, "settings-ai", keepOpen: true);
        // An open drop-down lives in its own popup: render its list on its own.
        foreach (var (box, name) in new[] { (settings.PresetBox, "dropdown-platforms"), (settings.ModelBox, "dropdown-models") })
        {
            box.IsDropDownOpen = true;
            settings.UpdateLayout();
            settings.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (box.Template.FindName("PART_Popup", box) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement list })
                SaveElement(list, folder, name, Theme.Ground);
            box.IsDropDownOpen = false;
        }
        settings.Pages.SelectedIndex = 2;
        Save(settings, folder, "settings-speak", keepOpen: true);
        settings.CloneVoiceOn.IsChecked = true;
        settings.UpdateLayout();
        settings.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (settings.CloneVoicePanel.Parent is FrameworkElement { Parent: FrameworkElement voiceCard })
            SaveElement(voiceCard, folder, "settings-speak-clone", Theme.Ground);
        settings.CloneVoiceOn.IsChecked = false;
        settings.Close();
        var setup = new SetupWindow(model);
        setup.ShowStep(3);
        Save(setup, folder, "setup-speak");

        // The template center: a built-in template, then one of the user's being edited.
        var templates = new TemplateWindow(model, "weekly");
        Save(templates, folder, "templates", keepOpen: true);
        templates.CopyForSnapshot();
        Save(templates, folder, "templates-mine");

        // The glossary, with the demo meeting's words (a temp copy of the settings folder).
        model.Glossary.Import("Priya\t普丽雅|普利亚\t\t支付组，负责接口联调\n网关\t网管\tgateway\t支付请求的入口服务\t支付项目\n"
                              + "回归测试\t\tregression test\t\n压测\t鸭测\tload test\t压力测试\nKubernetes\t酷伯奈提斯\t\t\t支付项目\n");
        model.Glossary.SetTemplates("支付项目", ["weekly", "requirements"]);
        var glossary = new GlossaryWindow(model);
        glossary.TryBox.Text = "我周五前改好网管配置，跟普丽雅确认后跑一轮鸭测。";
        Save(glossary, folder, "glossary");
        Save(GroupScopeWindow.ForSnapshot("支付项目", model.Templates, model.Glossary.TemplatesOf("支付项目")), folder, "glossary-scope");

        // Notes in a work template, with owners, deadlines and risks.
        // The open meeting's own notes when they use sections (the --demo one does), else a sample.
        var weekly = latest?.Notes is { Sections.Count: > 0 } own ? own
            : NotesPrompt.Parse(WeeklySample, [0, 65, 300, 420, 610, 900], 0, NoteTemplates.Find("weekly", []))!;
        var notesStart = latest?.Notes is { Sections.Count: > 0 } ? latest.StartedAt.ToLocalTime() : DateTime.Today.AddHours(14);
        // Laid out on its own, not in a window: a window can't be taller than the screen.
        var sheet = new System.Windows.Controls.Border
        {
            Width = 760, Padding = new Thickness(24), Background = Theme.Ground,
            Child = NotesRenderer.Build(weekly, notesStart, 14, cards: true),
        };
        sheet.Measure(new Size(760, double.PositiveInfinity));
        sheet.Arrange(new Rect(sheet.DesiredSize));
        sheet.UpdateLayout();
        SaveElement(sheet, folder, "notes-weekly", sheet.Background);
        // The same notes as the live panel draws them (narrow): owners and deadlines under each to-do.
        var night = new System.Windows.Controls.Border
        {
            Width = 380, Padding = new Thickness(14), Background = Theme.Night,
            Child = NotesRenderer.Build(weekly, notesStart, 14),
        };
        night.Measure(new Size(380, double.PositiveInfinity));
        night.Arrange(new Rect(night.DesiredSize));
        night.UpdateLayout();
        SaveElement(night, folder, "panel-notes-full", night.Background);

        var liveHost = new MainWindow(model);
        Prepare(liveHost);
        var panel = liveHost.ShowMeetingPanel(false);
        if (latest != null)
        {
            panel.Preview(latest.Id);
            if (Window.GetWindow(panel) != liveHost || liveHost.LibraryBody.IsVisible)
                throw new InvalidOperationException("Meeting not embedded");
            Save(liveHost, folder, "panel-lines", keepOpen: true);
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
            panel.ScratchpadBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Save(liveHost, folder, "panel-scratchpad", keepOpen: true);
            if (panel.Editor.Content is not ScratchpadEditor || !panel.Editor.IsVisible)
                throw new InvalidOperationException("Inline scratchpad missing");
            panel.Editor.Content = null;
            panel.Editor.Visibility = Visibility.Collapsed;
            if (demo)
            {
                CheckCoach(model, panel, folder);
                if (LineVM.Unconfirmed(new TranscriptLine { Voice = 0 }) == LineVM.Unconfirmed(new TranscriptLine { Voice = 1 }))
                    throw new InvalidOperationException("Distinct preliminary speakers expected");
                var history = panel.FocusHistory;
                var entry = new CoachBrief("对方希望先完成一轮测试。", "可能需要确认进度。", "时间还没定。",
                    "我们今天可以先核对一下测试范围。", "哪几项需要优先测试？", "我们先做一轮测试吧。", 15);
                model.Store.RecordCoach(latest.Id, entry);
                panel.NotesScroll.ScrollToTop();
                history.Details.IsExpanded = true;
                model.Store.RecordCoach(latest.Id, entry with { At = 32, Focus = "周五前提交报告。", Quote = "周五前能拿到报告吗？" });
                Save(liveHost, folder, "coach-history", keepOpen: true);
                if (!history.IsVisible || history.Entries.SelectedIndex != 1 || history.Fields.Children.Count < 10)
                    throw new InvalidOperationException("Archive selection lost");
                history.Details.IsExpanded = false;
                history.Details.IsExpanded = true;
                if (history.Entries.SelectedIndex != 0) throw new InvalidOperationException("Latest focus expected");
                history.Details.IsExpanded = false;
            }
            panel.NotesScroll.ScrollToEnd();
            Save(liveHost, folder, "panel-notes", keepOpen: true);
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
            // The microphone closed from the panel: a red crossed-out mic.
            model.SetMic(false);
            Save(liveHost, folder, "panel-mic-off", keepOpen: true);
            model.SetMic(true);
            // Ended, hidden from captures: the longest header (已结束 · 正在整理纪要, 对方看不到, 开始新会议).
            panel.OnStopped();
            panel.PreviewShared();
            Save(liveHost, folder, "panel-ended-shared", keepOpen: true);
            if (demo && !panel.FocusHistory.IsVisible) throw new InvalidOperationException("Archive hidden after stop");
            if (panel.CoachPanel.IsVisible || panel.AdviceColumn.ActualWidth > 1 || panel.AdviceRow.ActualHeight > 1)
                throw new InvalidOperationException("Inactive coach still takes up reading space");
            liveHost.Width = liveHost.MinWidth;
            panel.PreviewShared();
            Save(liveHost, folder, "panel-ended-shared-narrow", keepOpen: true);
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
            panel.BackToLibrary.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            liveHost.UpdateLayout();
            if (!liveHost.LibraryBody.IsVisible || panel.IsVisible) throw new InvalidOperationException("Return to library");
            if (demo) await CheckFollowup(liveHost, model, folder);
            if (liveHost.ShowMeetingPanel(false) != panel) throw new InvalidOperationException("Panel recreated");
            liveHost.UpdateLayout();
            if (!panel.FocusTitle.IsVisible || !panel.CoachPanel.IsVisible)
                throw new InvalidOperationException("Focus missing on restart");
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
        }
        liveHost.Close();
        Save(SpeakerNameWindow.ForSnapshot(2, "Daniel"), folder, "speaker-name");
        // The tray menu's look: its items in a window (a real context menu needs the tray to open).
        var items = new System.Windows.Controls.StackPanel();
        foreach (var (text, on, enabled) in new[] { ("开始收听", false, true), ("打开实时面板", false, false), ("翻译字幕", true, true), ("-", false, true),
                     ("会议记录", false, true), ("纪要模板", false, true), ("设置", false, true), ("-", false, true), ("退出拾声", false, true) })
            items.Children.Add(text == "-" ? new System.Windows.Controls.Separator()
                : new System.Windows.Controls.MenuItem { Header = text, IsChecked = on, IsEnabled = enabled });
        var menuHost = new Window
        {
            SizeToContent = SizeToContent.WidthAndHeight, Background = Theme.PopupBg,
            Content = new System.Windows.Controls.Border { Padding = new Thickness(4), Width = 160, Child = items },
        };
        Save(menuHost, folder, "tray-menu");
        var ready = new MainWindow(model);
        Prepare(ready);
        ready.ShowMeetingPanel(true);
        Save(ready, folder, "panel-ready");
        Save(UpdateWindow.ForSnapshot(model, App.Updates, "0.1.5",
            ["单击托盘图标先打开面板，点「开始会议」才开始录制", "在实时面板里点发言人的名字就能改名，纪要跟着变",
             "新的删除按钮和确认弹窗", "发现新版本时先问你，点「立即更新」才下载"]), folder, "update");
        Save(Dialog.ForSnapshot("删除「11月4日 支付项目周会」？", "逐字稿和纪要会一起删掉，删除后无法恢复。", "删除", true), folder, "dialog-delete");

        var subs = new SubtitleWindow(model);
        subs.Width = 900;
        Prepare(subs);
        if (demo) CheckCaptureSetting(model, subs);
        // Snapshots work on a copy of the settings: show the translation whatever the user chose.
        model.Settings.TranslationOn = true;
        subs.Show(new MeetingController.Subtitle("超时的问题定位到了，是网关的配置不对。",
            "We found the timeout: the gateway was misconfigured.", false));
        Save(subs, folder, "subtitle", keepOpen: true);
        model.SetMic(false);
        Save(subs, folder, "subtitle-mic-off", keepOpen: true);
        model.SetMic(true);
        // A long stream, as in a monologue: each box keeps its two lines and shows the end.
        subs.Show(new MeetingController.Subtitle(
            "那篇文章对我启发特别大。这一切之所以能够发生，就是因为我不知道为什么我在。去年到今年，我个人完成了某种神奇的改变。我不知道为什么发生了什么，可能就是一个时间到这一步了。对，量变完成了质变了。我从一个",
            "That article was incredibly inspiring to me. It can happen precisely because I don't know why I'm here. From last year to this year, I personally underwent some kind of magical change.",
            true));
        Save(subs, folder, "subtitle-long");
        await Task.Delay(100);
    }

    private static void CheckReadOnlySearch(WeChatWindow chat)
    {
        if (!chat.Launch.IsVisible || !chat.Link.IsVisible || !chat.ExportHelp.IsVisible ||
            !chat.Launch.IsEnabled || chat.Launch.ActualWidth < 60 || chat.Link.ActualHeight < 20 ||
            chat.FindName("Delta") != null || chat.FindName("WorkerSetup") != null || chat.FindName("WorkerPanel") != null)
            throw new InvalidOperationException("Expected independent exporter and read-only search");
    }

    private static async Task CheckWeChat(MainWindow main, WeChatWindow chat, string folder)
    {
        var styled = new System.Windows.Controls.TextBlock();
        styled.Inlines.Add(new System.Windows.Documents.Run("net") { Foreground = Brushes.Red });
        styled.Inlines.Add(new System.Windows.Documents.Run("work network") { Foreground = Brushes.Blue });
        var box = (SelectableText)SelectableText.MakeSelectable(styled);
        var hits = box.Highlight("network");
        if (hits.Count != 2 || hits.Any(h => h.Text != "network") ||
            !Equals(hits[0].GetPropertyValue(System.Windows.Documents.TextElement.BackgroundProperty), Theme.SearchHighlight))
            throw new InvalidOperationException("Search did not highlight both occurrences");
        box.Highlight("");
        var runs = box.Document.Blocks.OfType<System.Windows.Documents.Paragraph>()
            .SelectMany(p => p.Inlines).OfType<System.Windows.Documents.Run>().ToArray();
        if (runs.Length < 2 || runs[0].Foreground != Brushes.Red || runs[^1].Foreground != Brushes.Blue)
            throw new InvalidOperationException("Search cleared inline colours");
        await chat.InitialLoad;
        await chat.ResultsReady;
        Save(chat, folder, "wechat-empty", keepOpen: true);
        CheckReadOnlySearch(chat);
        var examples = Directory.CreateTempSubdirectory("EchoNote-");
        var example = Path.Combine(examples.FullName, "sample_parsed.json");
        var delta = Path.Combine(examples.FullName, "delta_parsed.json");
        var sampleImage = Path.Combine(examples.FullName, "sample.png");
        var sampleMedia = Path.Combine(examples.FullName, "media.json");
        var app = (App)Application.Current;
        var times = new List<string>();
        var timer = new System.Diagnostics.Stopwatch();
        async Task Scan(bool first)
        {
            timer.Restart();
            await chat.RefreshAsync(examples.FullName, remember: first, automatic: !first);
            await chat.ResultsReady;
            times.Add($"{(first ? "link" : "poll")} {timer.Elapsed.TotalMilliseconds:F1} ms");
        }
        async Task<WeChatWindow> Reopen()
        {
            main.WeChatBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var window = main.OwnedWindows.OfType<WeChatWindow>().Single();
            await window.InitialLoad;
            await window.ResultsReady;
            return window;
        }
        try
        {
            using (var icon = typeof(Icons).Assembly.GetManifestResourceStream("Flora.App.icon.png")!)
            using (var file = File.Create(sampleImage)) await icon.CopyToAsync(file);
            await File.WriteAllTextAsync(sampleMedia, """
                {"messages":[
                  {"time":"2026-06-01 10:01:00","sender":"Lin","transcript":"这是刚才提到的图标。"},
                  {"time":"2026-06-01 10:01:18","sender":"Lin","content":"[图片]","media":{"kind":"image","available":true,"path":"sample.png"}}
                ]}
                """);
            await chat.OpenAsync(sampleMedia);
            chat.Query.Text = "图标";
            await chat.ResultsReady;
            chat.UpdateLayout();
            var mediaButton = FindMeetingButton(chat.Rows, "OpenMedia") ?? throw new InvalidOperationException("Attachment entry absent");
            mediaButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var preview = chat.RelatedMedia.Children.OfType<System.Windows.Controls.Button>().Single();
            preview.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (!chat.ChatPreview.Children.OfType<System.Windows.Controls.Image>().Any() && wait.ElapsedMilliseconds < 3500)
                await Task.Delay(30);
            if (!chat.ChatPreview.Children.OfType<System.Windows.Controls.Image>().Any())
                throw new InvalidOperationException("Linked image missing");
            Save(chat, folder, "wechat-preview", keepOpen: true);
            chat.Query.Clear();
            await chat.ResultsReady;
            // Only a generated example is used. Never enumerate an exporter's real chat folders.
            await File.WriteAllTextAsync(example, """
                {"messages":[
                  {"time":"10:00","sender":"Alex","content":"周五的访谈可以改到下午吗？"},
                  {"time":"10:02","sender":"Lin","content":"[语音]","media":{"transcript":"下午三点，带上录音笔。"}},
                  {"time":"10:04","sender":"Alex","content":"好的，我会提前十分钟到场。"}
                ]}
                """);
            await chat.OpenAsync(example);
            if (chat.ChatPreview.IsVisible || chat.RelatedMedia.Children.Count > 0)
                throw new InvalidOperationException("Stale attachment");
            Save(chat, folder, "wechat-all", keepOpen: true);
            chat.Width = chat.MinWidth;
            chat.Height = chat.MinHeight;
            Save(chat, folder, "wechat-compact", keepOpen: true);
            CheckReadOnlySearch(chat);
            if (chat.Rows.ActualHeight < 70) throw new InvalidOperationException("Chat list too small");
            chat.Width = 780;
            chat.Height = 650;
            chat.Query.Text = "录音笔";
            await chat.ResultsReady;
            if (chat.Rows.Items.Count != 1) throw new InvalidOperationException("Voice search failed");
            Save(chat, folder, "wechat-voice", keepOpen: true);
            chat.Query.Text = "zzz";
            await chat.ResultsReady;
            if (chat.Rows.Items.Count != 0) throw new InvalidOperationException("Empty result expected");
            Save(chat, folder, "wechat-none", keepOpen: true);
            chat.Query.Clear();
            await chat.ResultsReady;
            if (chat.Rows.Items.Count != 3) throw new InvalidOperationException("Search reset failed");
            await chat.OpenAsync(Path.Combine(examples.FullName, "missing-export.json"));
            if (chat.Rows.Items.Count != 0 || !chat.Choose.IsEnabled) throw new InvalidOperationException("Stale results");
            Save(chat, folder, "wechat-error", keepOpen: true);
            await chat.OpenAsync(example);
            if (chat.Rows.Items.Count != 3) throw new InvalidOperationException("Reopen failed");
            await Scan(true);
            // A locked preference must leave both the old source and the saved path intact.
            if (OperatingSystem.IsWindows())
            {
                using var locked = File.Open(Path.Combine(Paths.Roaming, "wechat-folder.txt"),
                    FileMode.Open, FileAccess.Read, FileShare.Read);
                chat.Forget.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                if (app.SearchPreference.Load() != examples.FullName || chat.Rows.Items.Count != 3)
                    throw new InvalidOperationException("Unlink rollback failed");
                Save(chat, folder, "search-locked", keepOpen: true);
            }
            if (chat.Rows.Items.Count != 3 || app.SearchPreference.Load() != examples.FullName)
                throw new InvalidOperationException("Link failed");
            await Scan(false);
            chat.Rows.SelectedIndex = 1;
            var chosen = chat.Rows.SelectedItem;
            await File.WriteAllTextAsync(delta, """
                {"chat_name":"Design","messages":[{"sender":"Lin","time":"10:05","content":"网关测试安排好了。"}]}
                """);
            if (Flora.Localization.L.Language == "zh-CN")
            {
                // Exercise the real DispatcherTimer without a forced refresh.
                timer.Restart();
                while (chat.Rows.Items.Count != 4 && timer.Elapsed < TimeSpan.FromSeconds(15))
                    await Task.Delay(80);
                times.Add($"timer-discovery {timer.Elapsed.TotalMilliseconds:F1} ms");
            }
            else await Scan(false);
            if (chat.Rows.Items.Count != 4) throw new InvalidOperationException("New export missed");
            if (!Equals(chat.Rows.SelectedItem, chosen)) throw new InvalidOperationException("Selection lost on new message");
            var archived = App.Model.Store.All.First(s => s.Lines.Any(l => l.Src.Contains("网关") || l.Dst?.Contains("网关") == true));
            App.Model.Store.SetArchived(archived.Id, true);
            chat.Query.Text = "Lin";
            chat.Query.Text = "网关";
            await chat.ResultsReady;
            var originalLanguage = Flora.Localization.L.Language;
            chat.Rows.SelectedIndex = chat.Rows.Items.Count - 1;
            var selectedChat = chat.Rows.SelectedItem;
            Flora.Localization.L.SetLanguage(originalLanguage == "en" ? "zh-CN" : "en");
            await chat.ResultsReady;
            Flora.Localization.L.SetLanguage(originalLanguage);
            await chat.ResultsReady;
            if (!Equals(chat.Rows.SelectedItem, selectedChat)) throw new InvalidOperationException("Language refresh lost selection");
            var results = chat.Rows.Items.Cast<LocalHit>().ToArray();
            if (!results.Any(r => r.MeetingId != null) || results.Count(r => r.MeetingId == null) != 1)
                throw new InvalidOperationException("Combined results incomplete");
            Save(chat, folder, "search-both", keepOpen: true);
            CheckReadOnlySearch(chat);
            if (!chat.Reload.IsVisible || !chat.Forget.IsVisible)
                throw new InvalidOperationException("Linked search controls");
            var project = App.Model.Store.CreateGroup("EchoNote · QA");
            chat.Research.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var research = chat.OwnedWindows.OfType<ResearchWindow>().Single();
            await research.Ready;
            var view = research.Findings.Items.Cast<ResearchWindow.Row>().ToList();
            if (view.Count < 2) throw new InvalidOperationException("Combined sources missing");
            research.Findings.SelectedItems.Add(view.First(r => r.Detail.Contains("网关测试安排好了")));
            research.Findings.SelectedItems.Add(view.First(r => !r.Detail.Contains("网关测试安排好了")));
            research.Attach.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            research.Subject.Text = "核对网关测试安排";
            research.Person.Text = "Lin";
            research.State.SelectedIndex = 1;
            research.SaveAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (research.Saved.Items.Count != 1 || research.Citations.Items.Count != 2) throw new InvalidOperationException("Source merge");
            Save(research, folder, "research", keepOpen: true);
            research.Width = research.MinWidth;
            research.Height = research.MinHeight;
            Save(research, folder, "research-compact", keepOpen: true);
            if (research.Findings.ActualHeight < 70) throw new InvalidOperationException("Research list too small");
            research.Tabs.SelectedIndex = 1;
            research.MakeReport(true);
            if (research.Report.Items.Count == 0) throw new InvalidOperationException("Review missing");
            Save(research, folder, "week", keepOpen: true);
            research.Tabs.SelectedIndex = 2;
            research.SavePermissions([archived.Id]);
            if (!new MeetingAccess(Paths.Roaming).Allowed().Contains(archived.Id)) throw new InvalidOperationException("Missing permission");
            Save(research, folder, "permissions", keepOpen: true);
            research.SavePermissions([]);
            if (new MeetingAccess(Paths.Roaming).Allowed().Length != 0) throw new InvalidOperationException("Revocation");
            research.Close();
            chat.Research.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            research = chat.OwnedWindows.OfType<ResearchWindow>().Single();
            await research.Ready;
            research.Saved.SelectedIndex = 0;
            if (research.Person.Text != "Lin" || research.Citations.Items.Count != 2) throw new InvalidOperationException("Lost edit");
            research.Project.SelectedItem = project;
            research.Findings.SelectedItem = research.Findings.Items.Cast<ResearchWindow.Row>().First(r => r.Detail.Contains("网关测试安排好了"));
            research.AssignButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            research.Filter.IsChecked = true;
            research.Filter.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (research.Findings.Items.Count != 1 || research.Saved.Items.Count != 1)
                throw new InvalidOperationException("Project assignment");
            Save(research, folder, "project", keepOpen: true);
            research.Findings.SelectedIndex = 0;
            var draft = research.MemoryDraft() ?? throw new InvalidOperationException("Missing project draft");
            var savedNotes = new ProjectMemory(Paths.Roaming);
            if (!draft.Body.Text.Contains("网关测试安排好了") || draft.Project.SelectedItem as SessionGroup != project ||
                savedNotes.Read(project.Id).Length > 0) throw new InvalidOperationException("Wrong project or automatic save");
            Save(draft, folder, "memory-wechat", keepOpen: true);
            draft.SaveNote.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var savedNote = savedNotes.Read(project.Id).Single();
            draft.Close();
            research.UnassignButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (research.Findings.Items.Count != 0 || research.Saved.Items.Count != 0)
                throw new InvalidOperationException("Project unassign");
            research.Close();
            App.Model.Store.DeleteGroup(project.Id);
            if (ProjectContext.IsCurrent(savedNotes, App.Model.Store, [savedNote]) ||
                savedNotes.Read(project.Id).Single() != savedNote) throw new InvalidOperationException("Removed group context");
            chat.Width = chat.MinWidth;
            chat.Height = chat.MinHeight;
            Save(chat, folder, "search-small", keepOpen: true);
            if (chat.Rows.ActualHeight < 70) throw new InvalidOperationException("Combined list not reachable");
            var meeting = results.Single(r => r.MeetingId == archived.Id);
            var item = (FrameworkElement)chat.Rows.ItemContainerGenerator.ContainerFromItem(meeting);
            var button = FindMeetingButton(item) ?? throw new InvalidOperationException("No meeting action");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (chat.IsVisible || main.AllScope.IsChecked != true || main.TitleBox.Text != meeting.Sender || main.SearchBox.Text != "网关")
                throw new InvalidOperationException("Wrong meeting");
            Save(main, folder, "search-open", keepOpen: true);
            if (main.SearchNavigation.Visibility != Visibility.Visible || !main.SearchCount.Text.StartsWith("1 / "))
                throw new InvalidOperationException("Meeting match navigation did not open");
            App.Model.Store.SetArchived(archived.Id, false);
            chat = await Reopen();
            if (chat.Query.Text != "网关" || chat.Rows.Items.Count != results.Length)
                throw new InvalidOperationException("Return lost search");
            File.Delete(delta);
            await Scan(false);
            if (chat.Rows.Items.Cast<LocalHit>().Any(m => m.MeetingId == null))
                throw new InvalidOperationException("Removed export retained");
            await chat.OpenAsync(example);
            if (app.SearchPreference.Load() != examples.FullName) throw new InvalidOperationException("Preference changed");
            chat.Forget.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await chat.ResultsReady;
            chat.Close();
            main.SearchBox.Clear();
            chat = await Reopen();
            if (chat.Rows.Items.Count != 0 || app.SearchPreference.Load() != null)
                throw new InvalidOperationException("Unlink failed");
            await File.WriteAllLinesAsync(Path.Combine(folder, "search-times.txt"), times);
            var pending = chat.OpenAsync(example);
            chat.Close();
            await pending;
            if (chat.Rows.Items.Count != 0) throw new InvalidOperationException("Results retained on close");
        }
        finally
        {
            app.SearchPreference.Save(null);
            File.Delete(sampleImage);
            File.Delete(sampleMedia);
            File.Delete(delta);
            File.Delete(example);
            examples.Delete();
        }
    }

    private static System.Windows.Controls.Button? FindMeetingButton(DependencyObject root, string name = "OpenMeeting")
    {
        if (root is System.Windows.Controls.Button button && button.Name == name) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindMeetingButton(VisualTreeHelper.GetChild(root, i), name) is { } found) return found;
        return null;
    }

    private static async Task CheckConversationCenter(MainWindow main, AppModel model, string folder)
    {
        static void Click(System.Windows.Controls.Primitives.ButtonBase button) =>
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        static void Require(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Conversation center " + message);
        }
        var root = Directory.CreateDirectory(Path.Combine(Paths.Roaming, "dialog-demo")).FullName;
        var export = Path.Combine(root, "chat_full_parsed.json");
        const string sample = """
            {"chat_name":"产品组 · 微信","chat_id":"design_demo","messages":[
              {"server_id":1,"time":"2026-12-11 10:00","sender":"Lin","content":"网关测试安排在周五。"},
              {"server_id":2,"time":"2026-12-11 11:00","sender":"Alex","content":"请补充验收说明。"},
              {"server_id":3,"time":"2026-12-13 14:02","sender":"Lin","content":"网关测试改到周一，先确认回退方案。"}]}
            """;
        File.WriteAllText(export, sample);
        var pref = ((App)Application.Current).SearchPreference;
        var meeting = model.Store.All.First(s => s.Lines.Count > 0 && s.EndedAt.HasValue);
        var group = model.Store.CreateGroup("支付 · Demo");
        var oldGroup = model.Store.GroupOf(meeting.Id);
        model.Store.MoveToGroup(meeting.Id, group.Id);
        var width = main.Width;
        var height = main.Height;
        main.Width = 1190;
        main.Height = 790;
        main.AllScope.IsChecked = true;
        main.SearchBox.Clear();
        pref.Save(root);
        await main.ConversationsReady;
        SessionGroupNode[] Buckets() => main.SessionList.Items.Cast<SessionGroupNode>().ToArray();
        var defaults = Buckets().Where(b => b.Title == Flora.Localization.L.T("录音与会议") ||
            b.Title == Flora.Localization.L.T("微信聊天")).ToArray();
        Require(defaults.Length == 2 && defaults[0].Count > 0 && defaults[1].Count == 1 &&
            defaults[0].Children.All(r => model.Store.Get(r.Id) != null) &&
            defaults[1].Children.All(r => r.Id.StartsWith("w:", StringComparison.Ordinal)) &&
            defaults.All(b => b.IsSource && b.ExportFolder == null), "unassigned sources must be separate");
        var meetingBucket = defaults[0].Id;
        var chatBucket = defaults[1].Id;
        Save(main, folder, "center-defaults", keepOpen: true);
        Require(defaults[1].IsExpanded, "new chat must be visible after clearing search");
        defaults[0].IsExpanded = false;
        main.Refresh();
        await Task.Delay(1100);
        Require(!Buckets().Single(b => b.Id == meetingBucket).IsExpanded, "meeting stays collapsed");
        Require(Buckets().Single(b => b.Id == chatBucket).IsExpanded, "chat stays expanded");
        main.OriginFilter.SelectedIndex = 1;
        Require(Buckets().All(b => b.Id != chatBucket), "meetings exclude default chats");
        main.OriginFilter.SelectedIndex = 2;
        Require(Buckets().All(b => b.Id != meetingBucket), "chats exclude default meetings");
        Save(main, folder, "center-chat", keepOpen: true);
        Require(main.ChatRows.Items.Count == 3 && main.ChatRows.SelectedIndex == 2 && !main.Detail.IsVisible, "chat content");
        Require(main.FavoriteBtn.IsEnabled && !main.BriefBtn.IsEnabled && main.ChatTask.IsEnabled, "chat actions");
        var message = (WeChatMessage)main.ChatRows.SelectedItem;
        var chatKey = message.ConversationId;
        main.MoveConversation(chatKey, group.Id);
        Click(main.FavoriteBtn);
        Click(main.TagsBtn);
        main.TagEditor.Text = "验收，跟进, 验收";
        Click(main.SaveTags);
        var mark = new ConversationShelf(Paths.Roaming).Read()[chatKey];
        Require(mark.Favorite && mark.Tags == "验收, 跟进" && mark.Group == group.Id, "saved organization");
        using (File.Open(Path.Combine(Paths.Roaming, "conversation-marks.json.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None))
            Click(main.FavoriteBtn);
        Require(new ConversationShelf(Paths.Roaming).Read()[chatKey] == mark, "failed write keeps favorite");
        main.SearchBox.Text = "#验收";
        main.OriginFilter.SelectedIndex = 0;
        Require(main.ChatRows.Items.Count == 3, "tag lookup");
        main.SearchBox.Text = "Lin";
        main.OriginFilter.SelectedIndex = 2;
        Require(main.ChatRows.SelectedIndex == 0, "first sender match");
        Click(main.NextChat);
        Require(main.ChatRows.SelectedIndex == 2, "next sender match");
        Click(main.PrevChat);
        Require(main.ChatRows.SelectedIndex == 0, "previous sender match");
        Click(main.MergeModeBtn);
        Require(main.SessionList.Items.Cast<SessionGroupNode>().SelectMany(g => g.Children)
            .Single().CheckVisibility == Visibility.Collapsed, "chat excluded from merge");
        Click(main.MergeModeBtn);
        main.SearchBox.Clear();
        main.OriginFilter.SelectedIndex = 0;
        var project = Buckets().Single(b => b.Title == group.Name);
        Require(!project.IsSource && project.Children.Any(r => r.Id == meeting.Id) && project.Children.Any(r => r.Id == chatKey) &&
            Buckets().SelectMany(b => b.Children).Count(r => r.Id == chatKey) == 1, "explicit mixed project preserved");
        Save(main, folder, "center-all", keepOpen: true);
        Click(main.ChatTask);
        var research = main.OwnedWindows.OfType<ResearchWindow>().Single();
        await research.Ready;
        Require(research.Citations.Items.Count == 1 && research.Subject.Text.Contains("网关"), "task draft");
        research.Project.SelectedItem = group;
        research.Filter.IsChecked = true;
        Click(research.Filter);
        Require(research.Findings.Items.Cast<ResearchWindow.Row>().Count(r => r.Source?.Meeting == null) == 3, "thread group");
        Save(research, folder, "center-task", keepOpen: true);
        pref.Save(null);
        Require(research.Subject.Text.Length == 0 && research.Citations.Items.Count == 0, "unlink removes suggested title");
        model.Store.MoveToGroup(meeting.Id, oldGroup);
        Require(main.GroupInUse(group.Id), "detached chat retains group");
        model.Store.MoveToGroup(meeting.Id, group.Id);
        pref.Save(root);
        await main.ConversationsReady;
        main.OriginFilter.SelectedIndex = 2;
        Click(main.ChatTask);
        await research.Ready;
        Require(research.Citations.Items.Count == 1, "reattached task draft");
        research.Subject.Text = "handwritten";
        pref.Save(null);
        Require(research.Subject.Text == "handwritten" && research.Citations.Items.Count == 0, "preserve manual edit");
        research.Close();
        pref.Save(root);
        await main.ConversationsReady;
        var timeline = main.Timeline() ?? throw new InvalidOperationException("No timeline");
        Prepare(timeline);
        CheckCaptureSetting(model, timeline);
        await timeline.Ready;
        Require(timeline.Items.Items.Count == 3, "active conversation");
        timeline.Scope.SelectedIndex = 1;
        await timeline.Ready;
        Require(timeline.Items.Items.Count > 3, "combined project");
        Save(timeline, folder, "center-timeline", keepOpen: true);
        timeline.Keywords.Text = "验收说明";
        Require(timeline.Items.Items.Count == 1, "timeline keyword");
        Click(timeline.PickAll);
        timeline.Question.Text = "哪些内容需要补充？";
        Require(timeline.Ask.IsEnabled && timeline.Open.IsEnabled, "explicit evidence");
        var line = new ConversationLine(Evidence.From(main.ChatMessages.Single(m => m.Sender == "Alex")), "Alex");
        timeline.RenderAnswer([new CitedPoint("还需要补充验收说明。", [1])], [line]);
        timeline.Width = timeline.MinWidth;
        timeline.Height = timeline.MinHeight;
        Save(timeline, folder, "center-answer", keepOpen: true);
        Require(timeline.Items.ActualHeight > 55 && timeline.Answers.IsVisible, "compact answer");
        Click((System.Windows.Controls.Button)((System.Windows.Controls.WrapPanel)timeline.Points.Children[1]).Children[0]);
        Require(main.ChatRows.SelectedIndex == 1 && !timeline.IsVisible, "citation to chat");
        main.OriginFilter.SelectedIndex = 2;
        main.ActiveScope.IsChecked = true;
        Click(main.ArchiveBtn);
        Require(!main.ChatDetail.IsVisible && main.ChatRows.Items.Count == 0, "archive hidden");
        main.AllScope.IsChecked = true;
        Require(main.ChatRows.Items.Count == 3, "show archive");
        Click(main.ArchiveBtn);
        main.FavoriteOnly.IsChecked = true;
        Click(main.FavoriteOnly);
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        Save(main, folder, "center-compact", keepOpen: true);
        Require(main.ChatRows.ActualHeight > 65 && main.ChatRows.ActualWidth > 160, "compact chat");
        Require(main.OpenSearchMeeting(meeting.Id, "") && !main.ChatDetail.IsVisible && main.Detail.IsVisible &&
            main.FavoriteOnly.IsChecked != true && main.OriginFilter.SelectedIndex == 0, "external navigation");
        var note = model.Store.All.SelectMany(ConversationLine.Meeting).First(r => r.Entry.Kind == EvidenceKind.Task);
        Require(main.OpenLine(note) && main.NotesScroll.IsVisible && main.LinesList.IsVisible, "note opens referenced task");
        var quote = ConversationLine.Meeting(meeting).First(r => r.Entry.Kind == EvidenceKind.Quote);
        Require(quote.Entry.Seconds is { } at && !main.OpenAt(meeting.Id, at, "unrelated"), "reject wrong text at same time");
        var duplicate = new TranscriptLine { Id = "demo-same-time", T = quote.Entry.Seconds!.Value, Src = "同秒第二句" };
        model.Store.Mutate(meeting.Id, s => s.Lines.Add(duplicate));
        Require(main.OpenAt(meeting.Id, duplicate.T, duplicate.Src)
            && main.QuoteIndex(duplicate.T, duplicate.Src) == meeting.Lines.Count - 1, "exact quote at same time");
        model.Store.Mutate(meeting.Id, s => s.Lines.Remove(duplicate));
        Require(main.OpenLine(quote) && main.LinesList.IsVisible && main.NotesScroll.IsVisible, "quote opens transcript");
        Click(main.FavoriteBtn);
        Require(new ConversationShelf(Paths.Roaming).Read()[ConversationShelf.Meeting(meeting.Id)].Favorite, "meeting favorite");
        Click(main.FavoriteBtn);
        main.OriginFilter.SelectedIndex = 2;
        var revisit = new MainWindow(model);
        Prepare(revisit);
        await revisit.ConversationsReady;
        revisit.OriginFilter.SelectedIndex = 2;
        Require(revisit.TagLine.Text.Contains("#验收") && revisit.ChatRows.Items.Count == 3, "reopen");
        revisit.Close();
        var stale = main.Timeline() ?? throw new InvalidOperationException("No linked timeline");
        Prepare(stale);
        await stale.Ready;
        Click(stale.PickAll);
        stale.Question.Text = "检查取消";
        Require(stale.Ask.IsEnabled, "ready before unlink");
        pref.Save(null);
        await stale.Ready;
        Require(!stale.Ask.IsEnabled && stale.Items.Items.Count == 0, "unlink clears pending selection");
        stale.Close();
        Require(main.ChatRows.Items.Count == 0 && main.ChatTitle.Text == "", "unlink clears");
        pref.Save(root);
        await main.ConversationsReady;
        Require(main.TagLine.Text.Contains("#跟进"), "relink");
        Click(main.FavoriteBtn);
        Require(!new ConversationShelf(Paths.Roaming).Read()[chatKey].Favorite, "undo favorite");
        Buckets().Single(b => b.Id == chatBucket).IsExpanded = false;
        main.MoveConversation(chatKey, null);
        var returnedChat = Buckets().Single(b => b.Id == chatBucket);
        Require(returnedChat.IsExpanded && returnedChat.Children.Single().Id == chatKey &&
            new ConversationShelf(Paths.Roaming).Read()[chatKey].Group == null, "return chat to its own default");
        Require(main.OpenSearchMeeting(meeting.Id, ""), "open project meeting");
        Buckets().Single(b => b.Id == meetingBucket).IsExpanded = false;
        main.MoveConversation(meeting.Id, null);
        var returnedMeeting = Buckets().Single(b => b.Id == meetingBucket);
        Require(returnedMeeting.IsExpanded && returnedMeeting.Children.Any(r => r.Id == meeting.Id) &&
            model.Store.GroupOf(meeting.Id) == null, "return meeting to its own default");
        Save(main, folder, "center-return", keepOpen: true);
        pref.Save(null);
        main.OriginFilter.SelectedIndex = 0;
        model.Store.MoveToGroup(meeting.Id, oldGroup);
        model.Store.DeleteGroup(group.Id);
        main.Width = width;
        main.Height = height;
        Require(File.ReadAllText(export) == sample, "original export changed");
    }


    private static void CheckProjectWorkflow(AppModel model, MainWindow main, string folder)
    {
        var group = model.Store.CreateGroup("EchoNote · Demo");
        const string quote = "先做新手引导，签到下个版本再做。";
        var draft = new Evidence("demo", EvidenceKind.Message, DateTime.Now, "示例客户 · 12/10", quote);
        var memory = new ProjectMemoryWindow(model, group.Id, draft) { Owner = main };
        Save(memory, folder, "memory-draft", keepOpen: true);
        CheckCaptureSetting(model, memory);
        memory.SaveNote.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (memory.Entries.Items.Count != 1) throw new InvalidOperationException("Save project note");
        memory.Width = memory.MinWidth;
        memory.Height = memory.MinHeight;
        Save(memory, folder, "memory-saved");
        var picker = new ProjectContextPicker(model, group.Id) { Owner = main };
        picker.Entries.SelectedIndex = 0;
        Save(picker, folder, "project-picker", keepOpen: true);
        CheckCaptureSetting(model, picker);
        if (!picker.Choose.IsEnabled || !picker.TakeSelection() || picker.Selected.Single().Text != quote)
            throw new InvalidOperationException("Select project note");
        picker.Groups.SelectedIndex = -1;
        if (picker.Entries.SelectedItems.Count != 0 || picker.Choose.IsEnabled)
            throw new InvalidOperationException("Selection crossed projects");
        picker.Close();
        var meeting = model.Store.All.First(s => s.EndedAt != null && s.Lines.Count > 0);
        var doc = new DeveloperBriefWindow(model, meeting.Id) { Owner = main };
        if (!doc.Save.IsEnabled || doc.Editor.Text.Contains(quote)) throw new InvalidOperationException("Local draft");
        Save(doc, folder, "development", keepOpen: true);
        CheckCaptureSetting(model, doc);
        if (!doc.ApplyContext(picker.Selected) || !doc.Editor.Text.Contains(quote))
            throw new InvalidOperationException("Missing selected note");
        var file = Path.Combine(folder, "development.md");
        doc.Editor.AppendText(" · QA");
        doc.WriteDocument(file);
        if (File.ReadAllText(file) != doc.Editor.Text) throw new InvalidOperationException("Save brief");
        doc.Width = doc.MinWidth;
        doc.Height = doc.MinHeight;
        Save(doc, folder, "development-compact", keepOpen: true);
        var original = doc.Editor.Text;
        new ProjectMemory(Paths.Roaming).Remove(picker.Selected.Single());
        doc.Restore.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (doc.Editor.Text != original || doc.ApplyContext(picker.Selected))
            throw new InvalidOperationException("Reused removed note");
        Save(doc, folder, "development-stale", keepOpen: true);
        doc.ClearContext.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        if (doc.Editor.Text.Contains(quote) || !doc.Save.IsEnabled) throw new InvalidOperationException("Clear stale context");
        doc.Close();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    // A capture-excluded window still reports IsVisible and renders in WPF snapshots.
    // Read back the actual Windows flag, including while the same dialog remains open.
    private static void CheckCaptureSetting(AppModel model, Window window)
    {
        var original = model.Settings.HideFromCaptures;
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        void Verify(bool hide)
        {
            if (!window.IsVisible || window.WindowState == WindowState.Minimized ||
                !GetWindowDisplayAffinity(handle, out var affinity) || (affinity != 0) != hide)
                throw new InvalidOperationException($"Unexpected capture state for {window.GetType().Name}, hide={hide}");
        }
        Verify(original);
        try
        {
            model.Settings.HideFromCaptures = !original;
            model.RefreshCaptureSetting();
            Verify(!original);
        }
        finally
        {
            model.Settings.HideFromCaptures = original;
            model.RefreshCaptureSetting();
        }
        Verify(original);
    }

    // All synthetic meetings are under the demo-only profile created by --snapshot --demo.
    private static async Task CheckFollowup(MainWindow main, AppModel model, string folder)
    {
        static void Click(System.Windows.Controls.Button button)
        {
            button.UpdateLayout();
            if (!button.IsEnabled || !button.IsVisible) throw new InvalidOperationException("Unavailable: " + button.Name);
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        }
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Follow-up: " + step);
        }
        var width = main.Width;
        var height = main.Height;
        main.Width = 1250;
        main.Height = 820;
        var store = model.Store;
        // The earlier coach demo also created entries. The all-meetings view must include them.
        var alreadySaved = store.All.Sum(s => store.GetCoachHistory(s.Id).Entries.Count);
        var group = store.CreateGroup("产品排期 · 会议核对");
        var t = DateTime.UtcNow.AddHours(-1);
        Session Seed(int minutes, string quote)
        {
            var s = store.Begin();
            store.Mutate(s.Id, item =>
            {
                item.StartedAt = t.AddMinutes(minutes);
                item.Title = minutes == 0 ? "产品排期讨论" : "本周交付确认";
                item.Renamed = true;
                item.Lines.AddRange([
                    new() { Id = "first", Src = quote, T = 12, End = 17, Voice = 7 },
                    new() { Id = "second", Src = "我会周四交付设计稿。", T = 24, End = 31, Voice = 7 },
                    new() { Id = "third", Src = "我来确认测试范围。", Speaker = "me", T = 35, End = 41 },
                    new() { Id = "fourth", Src = "我们还需要补充说明。", Voice = 1, T = 44, End = 51 },
                    new() { Id = "last", Src = "上线前留出一天测试。", Voice = 1, T = 55, End = 63 } ]);
                item.VoiceNames = new() { ["7"] = "小林" };
            });
            store.End();
            store.MoveToGroup(s.Id, group.Id);
            return s;
        }
        var former = Seed(0, "签到功能周三上线。");
        var active = Seed(20, "签到功能改为周五上线。");
        store.RecordCoach(active.Id, new("签到功能调整到周五上线。", "对方可能希望预留测试时间。",
            "测试周期还没有确认。", "我先核实测试范围，再确认日期。", "周四需要完成哪些验收？", active.Lines[0].Src, 12));
        Check(main.OpenSearchMeeting(active.Id, ""), "meeting");
        main.FocusHistory.Details.IsExpanded = true;
        Save(main, folder, "highlight-actions", true);
        Click(main.FocusHistory.Actions.Locate);
        Check(main.LinesList.Items.OfType<LineVM>().Single(l => l.Located).Id == "first", "locate");
        Click(main.FocusHistory.Actions.Favorite);
        var item = store.GetCoachHistory(active.Id).Entries.Single();
        Check(store.GetCoachHistory(active.Id).Favorites.Contains(item.Id), "favorite");
        main.FocusHistory.Details.IsExpanded = false;
        main.SpeechTimeline.Timeline.IsExpanded = true;
        Save(main, folder, "speaker-timeline", true);
        Check(main.SpeechTimeline.Lanes.Children.Count == 6 && main.SpeechTimeline.Turns.Items.Count == 5, "lanes");
        main.SpeechTimeline.Turns.SelectedIndex = 4;
        Click(main.SpeechTimeline.Go);
        Check(main.LinesList.Items.OfType<LineVM>().Single(l => l.Located).Id == "last", "last turn");
        var view = main.Followup;
        Click(main.FollowupBtn);
        await view.Ready;
        Save(main, folder, "followup-favorites", true);
        Check(view.Results.Items.Count == 1 && view.Unsave.IsVisible, "favorites");
        Click(view.Unsave);
        Check(view.Results.Items.Count == 0 && view.Undo.IsVisible, "unstar");
        Click(view.Undo);
        await view.Ready;
        Check(view.Results.Items.Count == 1, "undo");
        store.RecordCoach(former.Id, new("原定周三上线。", "", "", "", "", former.Lines[0].Src, 12)
            { Review = new("签到", "周三验收", "确认设备清单", null) });
        view.ModePick.SelectedIndex = 3;
        await view.Ready;
        Check(view.Results.Items.Count == alreadySaved + 2, "all highlights");
        view.Query.Text = "确认设备清单";
        Check(view.Results.Items.Count == 1 && view.FullText.Text.Contains("周三") && view.FullText.Text.Contains("确认设备清单"), "full-text highlight search");
        Save(main, folder, "followup-all", true);
        view.ModePick.SelectedIndex = 1;
        await view.Ready;
        Save(main, folder, "followup-commitment", true);
        Check(view.Results.Items.Count >= 2 && view.Confirm.IsVisible, "promise");
        view.ModePick.SelectedIndex = 2;
        await view.Ready;
        Save(main, folder, "followup-changes", true);
        Check(view.Results.Items.Count == 1 && view.PriorText.Text == former.Lines[0].Src &&
            view.FullText.Text == active.Lines[0].Src, "history");
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        Save(main, folder, "followup-compact", true);
        Check(view.Results.ActualHeight >= 50 && view.DetailScroll.ViewportHeight >= 80 && view.Query.ActualWidth >= 80, "compact");
        Click(view.Back);
        Check(main.LibraryBody.IsVisible && !view.IsVisible, "close");
        store.Delete(active.Id);
        store.Delete(former.Id);
        store.DeleteGroup(group.Id);
        main.Width = width;
        main.Height = height;
    }

    private static void CheckCoach(AppModel model, LiveMeetingPanel panel, string folder)
    {
        var liveHost = Window.GetWindow(panel);
        const string service = "api.openai.com · gpt-6.1-terra";
        var brief = new CoachBrief("客户希望改善首日留存，提出下周上线签到。", "可能更关心新玩家能否留下，签到只是一个备选办法。",
            "还没定义留存指标和验收范围，先别承诺上线日期。", "我想先确认一下，玩家主要在哪一步离开？",
            "下周需要可体验的版本，还是正式上线？", "新人玩两下就走了，能不能加个签到？最好下周上线。", 72);
        void State(string name, CoachView state)
        {
            panel.RenderCoach(state);
            Save(liveHost, folder, "coach-" + name, keepOpen: true);
            CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
            if (!panel.FocusTitle.IsVisible || !panel.CoachPanel.IsVisible || !panel.LinesScroll.IsVisible || !panel.NotesScroll.IsVisible ||
                panel.CoachScroll.ViewportHeight < 40 || panel.CoachAsk.IsEnabled != state.CanAsk ||
                panel.CoachRefresh.IsEnabled != state.CanRefresh ||
                panel.CoachQuote.Text != (state.Brief?.Quote ?? ""))
                throw new InvalidOperationException("Coach panel state " + name);
        }
        if (new[] { "LiveTabs", "TabOverview", "TabLines", "TabNotes", "TabFocus", "TabCoach" }.Any(name => panel.FindName(name) != null))
            throw new InvalidOperationException("Duplicate live selectors");
        var width = liveHost.Width;
        var height = liveHost.Height;
        State("setup", new(CoachState.NoService, false, ""));
        State("consent", new(CoachState.Off, false, service));
        if (!panel.CoachEnable.IsVisible || !panel.CoachOff.IsVisible || panel.CoachSource.Text != service || panel.CoachRoom.IsChecked == true ||
            panel.CoachEnable.TranslatePoint(new Point(0, panel.CoachEnable.ActualHeight), panel.CoachScroll).Y > panel.CoachScroll.ActualHeight + 1)
            throw new InvalidOperationException("Coach consent");
        panel.CoachRoom.IsChecked = true;
        State("waiting", new(CoachState.Listening, true, service));
        if (panel.CoachEnable.IsVisible || panel.CoachAsk.IsEnabled || panel.CoachRoom.IsChecked == true)
            throw new InvalidOperationException("Coach waiting");
        State("microphone", new(CoachState.Listening, true, service) { LocalOnly = true });
        if (!panel.CoachRefresh.IsEnabled || panel.CoachAsk.IsEnabled || !panel.CoachStatus.IsVisible)
            throw new InvalidOperationException("Manual focus with local speech");
        State("queued", new(CoachState.Thinking, true, service) { Feedback = RefreshFeedback.Queued });
        if (!panel.CoachRefresh.IsEnabled || !panel.CoachStatus.IsVisible) throw new InvalidOperationException("Queued refresh");
        State("rate-limit", new(CoachState.RateLimited, true, service) { RetrySeconds = 17 });
        if (panel.CoachRefresh.IsEnabled || !panel.CoachStatus.Text.Contains("17")) throw new InvalidOperationException("Retry time");
        var ready = new CoachView(CoachState.Ready, true, service, brief, true);
        panel.RenderCoach(ready);
        CheckCaptureSetting(model, liveHost);
        Save(liveHost, folder, "coach-overview", keepOpen: true);
        var originalHide = model.Settings.HideFromCaptures;
        try
        {
            model.Settings.HideFromCaptures = false;
            model.RefreshCaptureSetting();
            panel.RenderCoach(new(CoachState.Off, false, service));
            panel.SetBackground([new ProjectNote("test", "demo", MemoryKind.Decision, "示例", "示例", DateTime.UtcNow)]);
            CheckCaptureSetting(model, liveHost);
            panel.RenderCoach(ready);
            CheckCaptureSetting(model, liveHost);
            Save(liveHost, folder, "coach-shared", keepOpen: true);
        }
        finally
        {
            model.Settings.HideFromCaptures = originalHide;
            model.RefreshCaptureSetting();
        }
        CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
        if (!panel.FocusTitle.IsVisible || panel.CoachOff.IsVisible || !panel.LinesScroll.IsVisible || !panel.CoachFocus.IsVisible || !panel.CoachReply.IsVisible ||
            panel.LinesScroll.ActualWidth < 120 || panel.CoachScroll.ViewportHeight < 40)
            throw new InvalidOperationException("Combined workspace missing");
        liveHost.Width = liveHost.MinWidth;
        liveHost.Height = liveHost.MinHeight;
        Save(liveHost, folder, "coach-overview-compact", keepOpen: true);
        CheckPanes(panel.LivePanes, panel.LinesScroll, panel.NotesScroll);
        var focusTop = panel.CoachFocus.TranslatePoint(new Point(), panel.CoachScroll).Y;
        if (focusTop < 0 || focusTop + 24 > panel.CoachScroll.ViewportHeight)
            throw new InvalidOperationException($"Focus outside compact viewport {focusTop}/{panel.CoachScroll.ViewportHeight}");
        if (panel.AdviceRow.ActualHeight < 80 || panel.LinesScroll.ActualHeight < 50 ||
            panel.CoachScroll.ViewportHeight < 30)
            throw new InvalidOperationException("Narrow workspace content unreachable");
        liveHost.Width = width;
        liveHost.Height = height;
        if (!panel.CoachFocus.IsVisible || !panel.CoachReply.IsVisible || panel.CoachTime.Text.Length == 0 ||
            panel.CoachFocus.Text != brief.Focus || panel.CoachReply.Text != brief.Reply)
            throw new InvalidOperationException("Combined focus and reply missing");
        var prior = new ProjectNote("demo", "demo", MemoryKind.Decision, "签到下个版本再做。", "微信 · 示例", DateTime.UtcNow);
        var review = new RequirementReview("新玩家可进行每日签到", "下周可体验签到", "签到奖励和重置时间？",
            new(prior, "签到可能提前到下周，需要确认是否调整原来的计划。"));
        var extended = ready with { Brief = brief with { Review = review }, ContextCount = 1,
            Commitment = new CommitmentCue("我周五给你一个原型。", 90) };
        State("review", extended);
        if (!panel.PromisePanel.IsVisible || !panel.ChangePanel.IsVisible || !panel.Requirements.IsVisible ||
            panel.PreviousText.Text != prior.Text || panel.ScopeText.Text != review.Scope)
            throw new InvalidOperationException("Missing requirement details");
        panel.Requirements.BringIntoView();
        Save(liveHost, folder, "coach-scope", keepOpen: true);
        panel.ChangePanel.BringIntoView();
        Save(liveHost, folder, "coach-change", keepOpen: true);
        State("thinking", ready with { State = CoachState.Thinking, CanAsk = false });
        if (panel.ChangePanel.IsVisible || panel.ScopeText.Text != "" || panel.PromiseQuote.Text != "")
            throw new InvalidOperationException("Stale project details");
        State("pause", ready with { State = CoachState.Paused, CanAsk = false });
        if (!panel.CoachFocus.IsVisible || panel.CoachFocus.Text != brief.Focus || panel.CoachRefresh.IsEnabled)
            throw new InvalidOperationException("Pause lost the last accepted focus");
        State("retry", new(CoachState.Timeout, true, service, CanAsk: true));
        liveHost.Width = liveHost.MinWidth;
        liveHost.Height = 430;
        panel.PauseBtn.Visibility = Visibility.Visible;
        panel.CoachSharing.Visibility = Visibility.Visible;
        State("room", ready with { Brief = brief with { Room = true } });
        if (!panel.CoachRefresh.IsVisible || panel.CoachRefresh.ActualWidth < 45 || panel.CoachAsk.ActualWidth < 65 || panel.CoachDisable.ActualWidth < 40 ||
            panel.CoachAsk.TranslatePoint(new Point(panel.CoachAsk.ActualWidth, 0), panel).X >
            panel.CoachDisable.TranslatePoint(new Point(0, 0), panel).X + 1)
            throw new InvalidOperationException("Action overlap");
        panel.CoachScroll.ScrollToEnd();
        Save(liveHost, folder, "coach-source", keepOpen: true);
        if (panel.CoachScroll.VerticalOffset < 10 ||
            panel.CoachQuote.TranslatePoint(new Point(0, 0), panel.CoachScroll).Y >= panel.CoachScroll.ActualHeight)
            throw new InvalidOperationException("Cannot reach source");
        liveHost.Height = liveHost.MinHeight;
        panel.ApplyCapturable();
        State("compact", new(CoachState.Off, false, service));
        panel.CoachEnable.BringIntoView();
        panel.UpdateLayout();
        if (panel.CoachEnable.TranslatePoint(new Point(), panel.CoachScroll).Y < -1 ||
            panel.CoachEnable.TranslatePoint(new Point(0, panel.CoachEnable.ActualHeight), panel.CoachScroll).Y >
            panel.CoachScroll.ActualHeight + 1 || panel.CoachEnable.ActualWidth < 64)
            throw new InvalidOperationException("Coach enable not reachable");
        liveHost.Width = width;
        liveHost.Height = height;
        panel.PauseBtn.Visibility = Visibility.Collapsed;
        panel.ApplyCapturable();
        panel.RenderCoach(new(CoachState.Inactive, false, ""));
        panel.UpdateLayout();
        if (!panel.FocusTitle.IsVisible || !panel.LinesScroll.IsVisible || panel.CoachReply.Text.Length != 0 || panel.CoachHeadline.IsVisible)
            throw new InvalidOperationException("Coach reset failed");
    }

    private static void Prepare(Window w)
    {
        w.ShowActivated = false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -30000;
        w.Top = -30000;
        if (!w.IsVisible) w.Show();
        w.UpdateLayout();
    }

    private static void Save(Window w, string folder, string name, bool keepOpen = false)
    {
        Prepare(w);
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        // A transparent window shows on the desktop: give it a neutral backdrop.
        var back = w.AllowsTransparency ? new SolidColorBrush(Color.FromRgb(0x6B, 0x70, 0x80)) : w.Background;
        SaveElement((FrameworkElement)w.Content, folder, name, back);
        if (!keepOpen) w.Close();
    }

    private static void SaveElement(FrameworkElement root, string folder, string name, Brush back)
    {
        var width = (int)Math.Ceiling(root.ActualWidth);
        var height = (int)Math.Ceiling(root.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(back, null, new Rect(0, 0, width + 40, height + 40));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(20, 20, width, height));
        }
        // FLORA_SNAPSHOT_SCALE=2: sharp captures for a 1080p film or a retina README.
        var scale = double.TryParse(Environment.GetEnvironmentVariable("FLORA_SNAPSHOT_SCALE"), out var s) && s > 0 ? s : 1;
        var bmp = new RenderTargetBitmap((int)Math.Ceiling((width + 40) * scale), (int)Math.Ceiling((height + 40) * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var f = File.Create(Path.Combine(folder, name + ".png"))) enc.Save(f);
    }

    private const string WeeklySample = """
        {"title": "支付项目周会", "summary": "支付网关改造按计划推进，登录模块回归通过；超时问题定位到网关配置，需在周五前修复。上线日期维持 11月10日（周一）。",
         "topics": [
           {"start": 0, "title": "本周进展", "summary": "各模块进度回顾。", "points": [{"text": "登录模块回归测试全部通过", "evidence": ["L1"]}, {"text": "支付接口联调完成 80%", "evidence": ["L2"]}]},
           {"start": 420, "title": "超时问题", "summary": "定位到网关配置。", "points": [{"text": "网关超时阈值配置过低", "evidence": ["L4"]}, {"text": "改完后需要压测一轮", "evidence": ["L5"]}]}],
         "progress": [{"text": "登录模块回归测试全部通过", "evidence": ["L1"]}, {"text": "支付接口联调完成 80%", "evidence": ["L2"]}],
         "next": [{"text": "完成支付接口联调", "evidence": ["L3"]}, {"text": "准备上线检查清单", "evidence": ["L5"]}],
         "risks": [{"text": "测试环境不稳定，可能拖慢压测", "owner": "发言人2", "evidence": ["L4"]}],
         "conclusions": [{"text": "上线日期维持 11月10日（周一）", "evidence": ["L6"]}],
         "todos": [{"text": "修改网关超时配置", "owner": "发言人2", "due": "11月6日（周五）", "evidence": ["L4"]},
                   {"text": "组织一轮压测并出报告", "owner": "你", "due": "11月9日（周日）", "evidence": ["L5"]},
                   {"text": "同步市场部发布说明", "owner": "发言人1", "evidence": ["L6"]}]}
        """;

    /// Notes for the snapshot meeting, so the notes views have something to show.
    private static MeetingNotes Sample() => new()
    {
        Title = "新版本上线计划",
        Summary = "确认登录模块已修复、支付超时问题定位到网关配置；上线时间定在下周一，发布说明需市场部共同审阅。",
        Topics =
        [
            new NoteTopic { Start = 0, Title = "测试进度", Summary = "回顾各模块的修复情况。", Points = ["登录模块已修复并完成回归", "支付模块超时问题已定位"] },
            new NoteTopic { Start = 33, Title = "上线安排", Summary = "确定时间与分工。", Points = ["周三前改完网关配置", "周四再测一轮", "下周一上线"] },
        ],
        Conclusions = [new NoteItem { Text = "上线时间定在下周一", Support = 2 }],
        Todos =
        [
            new NoteItem { Text = "联系市场部审阅发布说明", Owner = "发言人 1", Support = 1 },
            new NoteItem { Text = "整理测试报告发到群里", Owner = "发言人 2", Support = 1 },
        ],
        Terms = [new NoteTerm { Name = "网关", Note = "支付请求的入口服务" }],
        Covered = 16,
        UpdatedAt = DateTime.UtcNow,
        Final = true,
    };
}
