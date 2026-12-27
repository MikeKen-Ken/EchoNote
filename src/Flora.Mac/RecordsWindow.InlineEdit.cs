using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Flora.Localization;

namespace Flora.Mac;

/// Inline Src / Dst / Delete editing directly in RecordsWindow transcript rows.
public partial class RecordsWindow
{
    private void BeginInlineEdit(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var line = s.Lines.FirstOrDefault(l => l.Id == vm.Id);
        if (line == null) return;
        foreach (var item in lines)
        {
            if (!ReferenceEquals(item, vm) && item.IsEditing) item.IsEditing = false;
        }
        vm.EditSrc = line.Src;
        vm.EditDst = line.Dst ?? "";
        vm.IsEditing = true;
    }

    private bool CancelActiveInlineEdit()
    {
        var any = false;
        foreach (var item in lines)
        {
            if (item.IsEditing) { item.IsEditing = false; any = true; }
        }
        return any;
    }

    private void InlineSaveEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: LineVM vm }) CommitInlineEdit(vm);
    }

    private void InlineCancelEdit_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: LineVM vm }) vm.IsEditing = false;
    }

    private void InlineDeleteLine_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: LineVM vm }) _ = DeleteLineConfirmAsync(vm);
    }

    private void InlineEditor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { DataContext: LineVM vm }) return;
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            e.Handled = true;
            CommitInlineEdit(vm);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.IsEditing = false;
        }
    }

    private void CommitInlineEdit(LineVM vm)
    {
        if (selected is not { } id) return;
        var cleanSrc = (vm.EditSrc ?? "").Trim();
        if (cleanSrc.Length == 0)
        {
            model.Say(L.T("原文不能为空"));
            return;
        }
        var existing = model.Store.Get(id)?.Lines.FirstOrDefault(l => l.Id == vm.Id);
        var cleanDst = existing?.Dst != null || !string.IsNullOrWhiteSpace(vm.EditDst)
            ? (vm.EditDst ?? "").Trim()
            : null;
        vm.IsEditing = false;
        if (!model.UpdateLineText(id, vm.Id, cleanSrc, cleanDst)) return;
        ShowDetail(id, keepTab: true);
        model.Say(L.T("已保存修改"));
    }

    private async Task DeleteLineConfirmAsync(LineVM vm)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s || s.Lines.All(l => l.Id != vm.Id)) return;
        if (!await LineEditWindow.ConfirmDelete(this) || !model.DeleteLine(id, vm.Id)) return;
        vm.IsEditing = false;
        ShowDetail(id, keepTab: true);
        model.Say(L.T("已删除该句"));
    }
}
