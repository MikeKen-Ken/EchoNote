using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Flora.Localization;

namespace Flora.Mac;

/// Keyboard shortcuts (⌘F, ⌘B, ⌘+/⌘-/⌘0, ⌘K, ⌘⇧C, Space, ←/→, Esc) and 1-click Markdown copy.
public partial class RecordsWindow
{
    private bool sidebarCollapsed;

    private void HookShortcuts() => AddHandler(KeyDownEvent, OnRecordsKeyDown, RoutingStrategies.Tunnel);

    internal void ToggleSidebar()
    {
        sidebarCollapsed = !sidebarCollapsed;
        MainSplitGrid.ColumnDefinitions[0].Width = sidebarCollapsed ? new GridLength(0) : new GridLength(290);
    }

    internal async Task CopyMarkdownSummaryAsync()
    {
        if (selected == null || model.Store.Snapshot(selected) is not { } s) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var md = TranscriptExport.Markdown(s, model.SpeakerDisplayFor(s));
        await clipboard.SetTextAsync(md);
        model.Say(MacL10n.T("已复制 Markdown 纪要"));
    }

    private void OnRecordsKeyDown(object? sender, KeyEventArgs e)
    {
        var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (meta && e.Key == Key.F)
        {
            e.Handled = true;
            if (sidebarCollapsed) ToggleSidebar();
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }
        if (meta && e.Key == Key.B)
        {
            e.Handled = true;
            ToggleSidebar();
            return;
        }
        if (meta && e.Key == Key.K)
        {
            e.Handled = true;
            CommandPaletteWindow.OpenPalette(this, model, records: this);
            return;
        }
        if (meta && shift && e.Key == Key.C)
        {
            e.Handled = true;
            _ = CopyMarkdownSummaryAsync();
            return;
        }
        if (meta && e.Key is Key.OemPlus or Key.Add)
        {
            e.Handled = true;
            model.SetReadingScale(model.Settings.ReadingScale + 0.1);
            TextSize_Click(null, new RoutedEventArgs());
            return;
        }
        if (meta && e.Key is Key.OemMinus or Key.Subtract)
        {
            e.Handled = true;
            model.SetReadingScale(model.Settings.ReadingScale - 0.1);
            TextSize_Click(null, new RoutedEventArgs());
            return;
        }
        if (meta && e.Key is Key.D0 or Key.NumPad0)
        {
            e.Handled = true;
            model.SetReadingScale(1.0);
            TextSize_Click(null, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (CancelActiveInlineEdit()) { e.Handled = true; return; }
            if (!string.IsNullOrEmpty(SearchBox.Text)) { e.Handled = true; SearchBox.Text = ""; return; }
            if (mergeMode) { e.Handled = true; SetMergeMode(false); return; }
        }

        if (IsTextInputFocused()) return;

        if (e.Key == Key.Space && currentAudioPath != null)
        {
            e.Handled = true;
            AudioPlay_Click(null, new RoutedEventArgs());
        }
        else if (e.Key == Key.Left && currentAudioPath != null && audioPlayer.IsLoaded)
        {
            e.Handled = true;
            audioPlayer.Seek(Math.Max(0, audioPlayer.PositionSeconds - 5));
            RefreshAudioBar();
        }
        else if (e.Key == Key.Right && currentAudioPath != null && audioPlayer.IsLoaded)
        {
            e.Handled = true;
            audioPlayer.Seek(Math.Min(audioPlayer.DurationSeconds, audioPlayer.PositionSeconds + 5));
            RefreshAudioBar();
        }
    }

    private bool IsTextInputFocused() => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox;
}
