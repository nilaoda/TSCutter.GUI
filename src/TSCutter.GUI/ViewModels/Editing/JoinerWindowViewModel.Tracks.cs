using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing;

public sealed partial class JoinerWindowViewModel
{
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>检查或导出时音轨、字幕轨配不上的条目；状态文字变化后清除。</summary>
    [ObservableProperty] private JoinerQueueItem? _unmatchedEntry;

    partial void OnStatusTextChanged(string value) => UnmatchedEntry = null;

    // 首个条目的轨道决定成品有哪些轨道，只能为其余条目选择。
    private bool CanChooseTracks(JoinerQueueItem? item) => CanEdit && !HasContainerConflict &&
        Entries.IndexOf(item ?? SelectedEntry!) > 0;

    /// <summary>选择 <paramref name="item"/>（未指定时为选中的条目）的各条轨道与首个条目的对应关系。</summary>
    [RelayCommand(CanExecute = nameof(CanChooseTracks))]
    private async Task ChooseTracksAsync(JoinerQueueItem? item)
    {
        if (!CanChooseTracks(item))
            return;
        var selected = item ?? SelectedEntry!;
        SelectedEntry = selected;
        // 选择期间锁定队列，读到的轨道与应用时的条目保持一致。
        _queue.IsEditing = true;
        try
        {
            var first = Entries[0];
            var options = await ShowBusyAsync(JoinerExportService.ReadTrackOptionsAsync(first.Entry, selected.Entry, _lifetime.Token));
            if (IsClosed)
                return;
            var dialog = _dialogs.CreateViewModel<JoinerTracksViewModel>();
            dialog.Load(options, first.SourceName, selected.SourceName);
            await _dialogs.ShowDialogAsync(this, dialog);
            if (IsClosed || dialog.DialogResult != true)
                return;
            await ApplyTrackPairsAsync(selected, options, dialog.Pairs, dialog.OmittedOutputs);
        }
        catch (Exception exception)
        {
            if (!IsClosed)
                ShowFailure(exception);
        }
        finally { _queue.IsEditing = false; }
    }

    private async Task ApplyTrackPairsAsync(JoinerQueueItem selected, JoinerTrackOptions options,
        IReadOnlyList<JoinerTrackPair> pairs, IReadOnlyList<int> omitted)
    {
        var items = Entries.ToArray();
        var entries = items.Select(item => item.Entry).ToArray();
        var first = entries[0];
        var pairing = new JoinerTrackPairing(first.SourcePath, pairs);
        JoinerSourceInfo? firstInfo = null;
        if (omitted.Count > 0)
        {
            // 去掉一条输出轨道后，其他条目会多出一条轨道。先记下它们去掉之前的配对结果，避免都要重新选择。
            var resolved = await ShowBusyAsync(JoinerExportService.ResolvePairingsAsync(entries, _lifetime.Token));
            for (var i = 1; i < entries.Length; i++)
                entries[i] = entries[i] with { TrackPairing = resolved[i] ?? entries[i].TrackPairing };
            entries[0] = options.Transport
                ? first with { ExcludedStreamPids = [.. first.ExcludedStreamPids ?? [], .. omitted] }
                : first with
                {
                    StreamIndices = (first.StreamIndices ?? options.Outputs.Select(track => track.Id)).Except(omitted).ToArray()
                };
            firstInfo = await ShowBusyAsync(JoinerExportService.ProbeSourceAsync(entries[0], _lifetime.Token));
        }
        if (IsClosed)
            return;
        // 同一文件的多个片段使用相同的选择。
        for (var i = 1; i < entries.Length; i++)
        {
            if (HasSameTracks(items[i].Entry, selected.Entry))
                entries[i] = entries[i] with { TrackPairing = pairing };
        }

        var index = Array.IndexOf(items, selected);
        _queue.EditAsOne(() =>
        {
            for (var i = 0; i < entries.Length; i++)
            {
                if (!ReferenceEquals(entries[i], items[i].Entry))
                    _queue[i] = new JoinerQueueItem(entries[i], items[i].PreviewSelection, i == 0 ? firstInfo : items[i].Info);
            }
        });
        SelectedEntry = Entries[index];
    }

    private static bool HasSameTracks(JoinerEntry left, JoinerEntry right)
    {
        return left.SourcePath == right.SourcePath && left.ProgramId == right.ProgramId && left.VideoPid == right.VideoPid &&
            left.VideoStreamIndex == right.VideoStreamIndex && Same(left.StreamIndices, right.StreamIndices) &&
            Same(left.ExcludedStreamPids, right.ExcludedStreamPids);

        static bool Same(IReadOnlyList<int>? first, IReadOnlyList<int>? second) =>
            first is null ? second is null : second is not null && first.SequenceEqual(second);
    }

    // 读取较慢（如网络盘）时才显示忙碌指针。
    private static async Task<T> ShowBusyAsync<T>(Task<T> task)
    {
        using var busy = await Task.WhenAny(task, Task.Delay(BusyDelay)) != task ? BusyCursor.ShowOnActiveWindow() : null;
        return await task;
    }
}
