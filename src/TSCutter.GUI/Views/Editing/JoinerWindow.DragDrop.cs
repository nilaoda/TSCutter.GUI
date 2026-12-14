using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Editing;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.Views.Editing;

public partial class JoinerWindow
{
    private JoinerQueueItem? _pressedEntry;
    private Point _entryDragStart;
    private bool _draggingEntry;

    private void SetupQueueInput()
    {
        AddHandler(KeyDownEvent, OnQueueKeyDown, RoutingStrategies.Tunnel);
        // Web 也能通过指针重排已有条目，不需要系统拖放或传递媒体路径。
        EntryList.AddHandler(PointerPressedEvent, OnQueuePressed, RoutingStrategies.Tunnel);
        EntryList.AddHandler(PointerMovedEvent, OnQueueMoved, RoutingStrategies.Tunnel);
        EntryList.AddHandler(PointerReleasedEvent, OnQueueReleased, RoutingStrategies.Tunnel);
        EntryList.PointerCaptureLost += (_, _) => ResetEntryDrag();

        if (WebUiSession.Current is not null || MediaFileAccess.Current.IsRestricted)
            return;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnFilesDragOver);
        AddHandler(DragDrop.DragOverEvent, OnFilesDragOver);
        AddHandler(DragDrop.DropEvent, OnFilesDrop);
    }

    private void OnFilesDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _viewModel?.CanEdit == true && e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFilesDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        if (_viewModel is not { CanEdit: true } vm)
            return;

        var paths = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths is not { Length: > 0 })
            return;

        e.DragEffects = DragDropEffects.Copy;
        await vm.AddPathsAsync(paths);
    }

    private void OnQueueKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { CanEdit: true } vm)
            return;
        // 撤销和重做作用于整个合并窗口，复制和删除仍只作用于列表。
        if (e.Key != Key.Z && !EntryList.IsKeyboardFocusWithin)
            return;
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().Any(v => v is TextBox or NumericUpDown or AutoCompleteBox))
            return;

        var command = e.Key switch
        {
            Key.Z when e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta => vm.UndoCommand,
            Key.Z when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) ||
                       e.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift) => vm.RedoCommand,
            Key.D when e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta => vm.DuplicateSelectedCommand,
            Key.Delete when e.KeyModifiers == KeyModifiers.None => vm.RemoveEntryCommand,
            Key.Back when e.KeyModifiers == KeyModifiers.None && (OperatingSystem.IsMacOS() || WebUiSession.Current is not null)
                => vm.RemoveEntryCommand,
            _ => null
        };
        if (command?.CanExecute(null) != true)
            return;

        e.Handled = true;
        command.Execute(null);
    }

    private void OnQueuePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel?.CanEdit != true || e.ClickCount != 1 || !e.GetCurrentPoint(EntryList).Properties.IsLeftButtonPressed)
            return;

        _pressedEntry = FindEntry(e.Source);
        _entryDragStart = e.GetPosition(EntryList);
    }

    private void OnQueueMoved(object? sender, PointerEventArgs e)
    {
        if (_pressedEntry is null || _draggingEntry || _viewModel?.CanEdit != true ||
            !e.GetCurrentPoint(EntryList).Properties.IsLeftButtonPressed)
            return;

        var delta = e.GetPosition(EntryList) - _entryDragStart;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) < 5)
            return;

        e.Pointer.Capture(EntryList);
        _draggingEntry = true;
        EntryList.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Handled = true;
    }

    private void OnQueueReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;

        var dragged = _draggingEntry ? _pressedEntry : null;
        ResetEntryDrag();
        if (dragged is null || e.Pointer.Captured != EntryList)
            return;

        e.Pointer.Capture(null);
        e.Handled = true;
        var target = FindEntry(EntryList.InputHitTest(e.GetPosition(EntryList)));
        if (target is null || target == dragged || _viewModel is not { CanEdit: true } vm)
            return;

        vm.MoveEntry(vm.Entries.IndexOf(dragged), vm.Entries.IndexOf(target));
    }

    private void ResetEntryDrag()
    {
        _pressedEntry = null;
        if (_draggingEntry)
        {
            _draggingEntry = false;
            EntryList.ClearValue(CursorProperty);
        }
    }
}
