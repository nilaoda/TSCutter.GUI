using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.GUI.ViewModels.Editing;

// 首项决定队列的剪辑精度。队列未清空时，重排、移除首项或重新打开窗口都不会改变精度。
internal sealed class JoinerQueue : ObservableCollection<JoinerQueueItem>
{
    // 修改来源、轨道或范围时会替换整个条目，因此撤销快照只需保存条目引用、队列设置和当前选择。
    private sealed record Snapshot(JoinerQueueItem[] Entries, JoinerPrecision Precision,
        string? PreferredContainer, JoinerQueueItem? Selection);

    private const int HistoryLimit = 100;
    private readonly List<Snapshot> _undo = [];
    private readonly List<Snapshot> _redo = [];
    private bool _editingBatch;
    private JoinerPrecision _precision = JoinerPrecision.KeyFrame;
    private string? _preferredContainer;
    private bool _isEditing;
    private JoinerQueueItem? _probingItem;
    private CancellationTokenSource? _probeCancellation;
    private bool _stopped;

    internal event Action? SourceInfoChanged;

    internal double? EstimatedDuration { get; private set; }

    private void UpdateTimeline()
    {
        // 累计未舍入的时长，结束位置也是下一项的起点；遇到未知时长后不再推算。
        double? position = 0;
        for (var i = 0; i < Count; i++)
        {
            var item = this[i];
            item.Number = i + 1;
            var end = position + item.EstimatedDuration;
            if (end >= TimeSpan.MaxValue.TotalSeconds)
                end = null;
            item.SetOutputRange(position, end);
            position = end;
        }
        EstimatedDuration = Count == 0 ? null : position;
    }

    public JoinerPrecision Precision => _precision;
    internal int Revision { get; private set; }
    internal int ResetRevision { get; private set; }

    internal JoinerQueueItem? Selection { get; set; }
    internal bool CanUndo => _undo.Count != 0;
    internal bool CanRedo => _redo.Count != 0;

    private Snapshot CaptureSnapshot() => new([.. this], Count == 0 ? JoinerPrecision.KeyFrame : Precision,
        PreferredContainer, Selection);

    private void RecordChange()
    {
        if (_editingBatch)
            return;
        _undo.Add(CaptureSnapshot());
        if (_undo.Count > HistoryLimit)
            _undo.RemoveAt(0);
        _redo.Clear();
    }

    internal void Undo() => NavigateHistory(_undo, _redo);
    internal void Redo() => NavigateHistory(_redo, _undo);

    private void NavigateHistory(List<Snapshot> from, List<Snapshot> to)
    {
        if (from.Count == 0 || IsEditing || _editingBatch)
            return;
        CheckReentrancy();
        to.Add(CaptureSnapshot());
        var snapshot = from[^1];
        from.RemoveAt(from.Count - 1);
        ApplySnapshot(snapshot);
    }

    // 等异步读取和检查完成后，再将本批修改记为一次操作，避免把等待期间其他窗口的修改计入同一条撤销记录。
    internal void EditAsOne(Action edit)
    {
        RecordChange();
        _editingBatch = true;
        try { edit(); }
        finally { _editingBatch = false; }
    }

    protected override void InsertItem(int index, JoinerQueueItem item)
    {
        RecordChange();
        base.InsertItem(index, item);
    }

    protected override void SetItem(int index, JoinerQueueItem item)
    {
        if (this[index] != item)
            RecordChange();
        base.SetItem(index, item);
    }

    protected override void MoveItem(int oldIndex, int newIndex)
    {
        if (oldIndex != newIndex)
            RecordChange();
        base.MoveItem(oldIndex, newIndex);
    }

    protected override void RemoveItem(int index)
    {
        RecordChange();
        base.RemoveItem(index);
    }

    protected override void ClearItems()
    {
        if (Count > 0)
            RecordChange();
        base.ClearItems();
    }

    public string? PreferredContainer
    {
        get => _preferredContainer;
        set
        {
            if (Count == 0 || value is not ("MP4" or "MKV"))
                value = null;
            if (_preferredContainer == value)
                return;
            if (Count > 0)
                RecordChange();
            _preferredContainer = value;
            Revision++;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(PreferredContainer)));
        }
    }

    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            if (_isEditing == value)
                return;
            _isEditing = value;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(IsEditing)));
        }
    }

    public void Add(JoinerQueueItem item, JoinerPrecision precision)
    {
        if (Count == 0)
            _precision = precision;
        base.Add(item);
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (Count == 0)
        {
            _precision = JoinerPrecision.KeyFrame;
            PreferredContainer = null;
        }
        UpdateTimeline();
        Revision++;
        var selection = Selection;
        if (e.Action == NotifyCollectionChangedAction.Reset)
            ResetRevision = Revision;
        base.OnCollectionChanged(e);
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // 列表处理 Reset 时双向绑定会暂时清空选择，处理完再恢复快照中的条目。
            Selection = selection is not null && Contains(selection) ? selection : this.FirstOrDefault();
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(ResetRevision)));
        }

        if (_probingItem is not null)
        {
            if (!Contains(_probingItem))
                _probeCancellation?.Cancel();
        }
        else if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Reset)
            _ = ProbePendingAsync();
    }

    internal void StopProbing()
    {
        _stopped = true;
        _probeCancellation?.Cancel();
    }

    // 队列逐项探测源文件，主窗口和拼接窗口共享结果。关闭拼接窗口后，主窗口状态栏仍会更新。
    private async Task ProbePendingAsync()
    {
        try
        {
            while (!_stopped && this.FirstOrDefault(item => item.Info is null && !item.ProbeFailed) is { } item)
            {
                using var cancellation = new CancellationTokenSource();
                _probingItem = item;
                _probeCancellation = cancellation;
                JoinerSourceInfo? info = null;
                Exception? error = null;
                try { info = await JoinerExportService.ProbeSourceAsync(item.Entry, cancellation.Token); }
                catch (Exception exception) { error = exception; }
                if (cancellation.IsCancellationRequested || !Contains(item))
                    continue;
                item.SetSourceInfo(info, error);
                UpdateTimeline();
                SourceInfoChanged?.Invoke();
            }
        }
        finally
        {
            _probingItem = null;
            _probeCancellation = null;
        }
    }

    internal ProjectJoiner? Capture()
    {
        if (Count == 0)
            return null;

        return new ProjectJoiner
        {
            CutMode = Precision == JoinerPrecision.FrameAccurate ? ClipCutMode.FrameAccurate : ClipCutMode.KeyFrame,
            PreferredContainer = PreferredContainer,
            Entries = this.Select(item => new ProjectJoinerItem
            {
                Source = new ProjectSource { Path = item.SourcePath },
                Ranges = [.. item.Entry.Ranges],
                ProgramId = item.Entry.ProgramId,
                VideoStreamIndex = item.Entry.VideoStreamIndex,
                VideoPid = item.Entry.VideoPid,
                StreamIndices = item.Entry.StreamIndices?.ToList(),
                ExcludedStreamPids = item.Entry.ExcludedStreamPids?.ToList(),
                // 首个条目已经换成别的文件时，原来的对应关系不再适用，不写入工程。
                TrackPairs = item.Entry.TrackPairing is { } pairing && pairing.AppliesTo(this[0].Entry) ? pairing.Pairs.ToList() : null,
                PreviewSelection = item.PreviewSelection
            }).ToList()
        };
    }

    internal void Restore(ProjectJoiner? project)
    {
        CheckReentrancy();
        // 先构造全部条目，避免范围无效时只替换了部分队列。
        var restored = project?.Entries.Select(item => new JoinerQueueItem(
            new JoinerEntry(item.Source.Path, item.Ranges.ToArray(), item.ProgramId, item.VideoStreamIndex,
                item.StreamIndices?.ToArray(), item.ExcludedStreamPids?.ToArray(), item.VideoPid)
            {
                TrackPairing = item.TrackPairs is { } pairs ? new(project.Entries[0].Source.Path, pairs.ToArray()) : null
            },
            item.PreviewSelection)).ToArray() ?? [];

        _undo.Clear();
        _redo.Clear();
        var precision = project?.CutMode == ClipCutMode.FrameAccurate ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame;
        ApplySnapshot(new Snapshot(restored, precision, project?.PreferredContainer, restored.FirstOrDefault()));
    }

    private void ApplySnapshot(Snapshot snapshot)
    {
        Items.Clear();
        foreach (var item in snapshot.Entries)
            Items.Add(item);
        _precision = snapshot.Precision;
        var container = Count > 0 && snapshot.PreferredContainer is "MP4" or "MKV" ? snapshot.PreferredContainer : null;
        if (_preferredContainer != container)
        {
            _preferredContainer = container;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(PreferredContainer)));
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        Selection = snapshot.Selection;
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
