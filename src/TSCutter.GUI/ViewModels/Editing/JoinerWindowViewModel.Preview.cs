using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.GUI.ViewModels.Editing;

public sealed partial class JoinerWindowViewModel
{
    internal sealed record SeamImage(byte[] Data, string Source, double Seconds, KeptBoundary? Marker);

    // 相邻接缝共用中间的保留段，因此所有接缝共用一份草稿。取消时丢弃整份草稿。
    internal sealed class SeamDraft(JoinerQueueItem[] items, JoinerExportInspection inspection, JoinerPrecision precision, string container)
    {
        public JoinerQueueItem[] Items => items;
        public JoinerExportInspection Inspection => inspection;
        public JoinerPrecision Precision => precision;
        public string Container => container;
        private readonly IReadOnlyList<KeptRange>[] _original = items.Select(item => JoinerExportService.NormalizeEntry(item.Entry.Ranges)).ToArray();
        private readonly Dictionary<JoinerCutPreview, KeptRange> _changes = [];

        public bool HasChanges => _changes.Count > 0;
        public KeptRange Original(JoinerCutPreview cut) => _original[cut.EntryIndex][cut.RangeIndex];
        public KeptRange Get(JoinerCutPreview cut) => _changes.GetValueOrDefault(cut, Original(cut));

        public void Set(JoinerCutPreview cut, KeptRange range)
        {
            if (range == Original(cut))
                _changes.Remove(cut);
            else
                _changes[cut] = range;
        }

        public JoinerEntry[] BuildEntries()
        {
            var entries = items.Select(item => item.Entry).ToArray();
            foreach (var group in _changes.GroupBy(change => change.Key.EntryIndex))
            {
                var entry = entries[group.Key];
                var replacements = group.ToDictionary(change => change.Key.RangeIndex, change => change.Value);
                var original = _original[group.Key];
                var ranges = new List<KeptRange>();
                // 预检按归并后的保留段编号。将改动写回原始范围时，保留原顺序和段内未受影响的标记。
                // 外扩只改最外侧边界，内缩则裁掉超出新边界的部分。
                foreach (var range in entry.Ranges)
                {
                    var segment = original.Count - 1;
                    while (segment > 0 && range.Start.Time < original[segment].Start.Time)
                        segment--;
                    if (!replacements.TryGetValue(segment, out var replacement))
                    {
                        ranges.Add(range);
                        continue;
                    }
                    var previous = original[segment];
                    var start = range.Start;
                    var end = range.End;
                    if (replacement.Start != previous.Start &&
                        (start.Time == previous.Start.Time || start.Time < replacement.Start.Time))
                        start = replacement.Start;
                    if (replacement.End != previous.End &&
                        (end?.Time == previous.End?.Time || end?.Time > replacement.End?.Time))
                        end = replacement.End;
                    if (end is null || start.Time <= end.Value.Time)
                        ranges.Add(new KeptRange(start, end));
                }
                entries[group.Key] = entry with { Ranges = ranges };
            }
            return entries;
        }
    }

    internal sealed record Seam(int Number, SeamDraft Draft, JoinerCutPreview Before, JoinerCutPreview After)
    {
        public JoinerQueueItem BeforeItem => Draft.Items[Before.EntryIndex];
        public JoinerQueueItem AfterItem => Draft.Items[After.EntryIndex];
        public bool IsChanged => Draft.Get(Before).End != Draft.Original(Before).End ||
                                 Draft.Get(After).Start != Draft.Original(After).Start;
        public override string ToString() => string.Format(Strings.String_Joiner_SeamChoice, Number,
            Before.EntryIndex + 1, Before.RangeIndex + 1, After.EntryIndex + 1, After.RangeIndex + 1);
    }

    public bool CanPreviewSeam => CanExport && Entries.Sum(item => item.Entry.Ranges.Count) > 1;

    internal async Task<(Seam[] Seams, int InitialIndex)?> PrepareSeamPreviewAsync()
    {
        if (!CanPreviewSeam)
            return null;
        var items = Entries.ToArray();
        var selected = SelectionIndex;
        var precision = _queue.Precision;
        var container = Container;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsBusy = true;
        HasError = false;
        StatusText = Strings.String_Joiner_Inspecting;
        try
        {
            var inspection = await JoinerExportService.InspectAsync(items.Select(item => item.Entry).ToArray(),
                precision, container.ToLowerInvariant(), operation.Token, previewOnly: true);
            operation.Token.ThrowIfCancellationRequested();
            var draft = new SeamDraft(items, inspection, precision, container);
            CheckSeamSnapshot(draft);
            var cuts = inspection.Cuts;
            if (cuts.Count < 2)
            {
                StatusText = Strings.String_Joiner_NoSeam;
                return null;
            }

            // 相邻的实际保留段构成接缝，既包括同一条目内的接缝，也包括跨条目的接缝。
            var seams = new Seam[cuts.Count - 1];
            for (var index = 0; index < seams.Length; index++)
                seams[index] = new(index + 1, draft, cuts[index], cuts[index + 1]);
            // 优先显示左侧属于选中条目的第一个接缝；若选中的是只有一段的末项，则显示它与前一项的接缝。
            var initial = Array.FindIndex(seams, seam => seam.Before.EntryIndex == selected);
            if (initial < 0)
                initial = Array.FindIndex(seams, seam => seam.After.EntryIndex == selected);
            StatusText = "";
            return (seams, Math.Max(initial, 0));
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            StatusText = Strings.String_Clips_Cancelled;
            return null;
        }
        catch (Exception exception)
        {
            ShowFailure(exception);
            return null;
        }
        finally
        {
            _operation = null;
            IsBusy = false;
        }
    }

    // 只保留当前接缝的索引和解码器。逐帧微调可复用定位窗口，不必每次都从头探测长录制文件。
    internal sealed class SeamPreview(Seam seam, CancellationToken token) : IDisposable
    {
        private readonly Dictionary<JoinerQueueItem, (MediaClipIndex Index, FrameSnapshotReader Reader)> _sources = [];

        private (MediaClipIndex Index, FrameSnapshotReader Reader) GetSource(JoinerQueueItem item)
        {
            if (_sources.TryGetValue(item, out var source))
                return source;
            var index = JoinerExportService.OpenPreviewIndex(item.Entry, token);
            try
            {
                source = (index, new FrameSnapshotReader(index, token));
                _sources.Add(item, source);
                return source;
            }
            catch
            {
                index.Dispose();
                throw;
            }
        }

        internal async Task<(SeamImage Before, SeamImage After)> CaptureAsync(bool showMarkers = false, bool restore = false)
        {
            var draft = seam.Draft;
            var before = draft.Get(seam.Before);
            var after = draft.Get(seam.After);
            if (restore)
            {
                before = before with { End = draft.Original(seam.Before).End };
                after = after with { Start = draft.Original(seam.After).Start };
            }

            var frames = await Task.Run(() =>
            {
                return (CaptureFrame(GetSource(seam.BeforeItem), before, true, showMarkers),
                    CaptureFrame(GetSource(seam.AfterItem), after, false, showMarkers));
            }, token);
            token.ThrowIfCancellationRequested();
            if (restore)
            {
                draft.Set(seam.Before, before);
                draft.Set(seam.After, after);
            }
            return frames;
        }

        internal async Task<SeamImage?> StepAsync(bool before, bool forward, bool keyFrame, bool showMarkers = false)
        {
            var draft = seam.Draft;
            var cut = before ? seam.Before : seam.After;
            var range = draft.Get(cut);
            var neighbor = draft.Get(before ? seam.After : seam.Before);
            var image = await Task.Run(() =>
            {
                var source = GetSource(draft.Items[cut.EntryIndex]);
                var index = source.Index;
                ClipFrame? target;
                if (draft.Precision == JoinerPrecision.KeyFrame)
                    target = StepKeyBoundary(index, range, before, forward, before && IsEncoded(cut));
                else
                {
                    var marker = before ? range.End : range.Start;
                    var current = marker is { } saved ? JoinerExportService.ResolveFrame(index, saved, first: !before) : LastFrame(index);
                    if (keyFrame)
                        target = forward ? index.KeyFrameAfter(current.Pts) : index.KeyFrameAtOrBefore(current.Pts - 1);
                    else
                        target = forward ? index.FrameAtOrAfter(current.Pts + 1) : index.FrameAtOrBefore(current.Pts - 1);
                    if (target?.Pts == current.Pts)
                        return null;
                }
                if (target is not { } frame || frame.Pts < index.OriginPts)
                    return null;

                // 主窗口记录的秒数经过 TimeSpan 舍入，判断是否为同一帧时应比较 PTS。
                // 同一条目内不能重叠，跨条目则允许有意重复同一段画面。
                if (seam.Before.EntryIndex == seam.After.EntryIndex)
                {
                    var adjacent = before ? neighbor.Start : neighbor.End;
                    if (adjacent is not { } adjacentMarker)
                        return null;
                    var adjacentPts = JoinerExportService.ResolveFrame(index, adjacentMarker, first: before).Pts;
                    if (before ? frame.Pts >= adjacentPts : frame.Pts <= adjacentPts)
                        return null;
                }

                var original = draft.Original(cut);
                var originalMarker = before ? original.End : original.Start;
                var boundary = originalMarker is { } initial &&
                    JoinerExportService.ResolveFrame(index, initial, first: !before).Pts == frame.Pts
                    ? initial : new KeptBoundary(index.Seconds(frame.Pts), frame.Pts, frame.Position);
                var opposite = before ? range.Start : range.End;
                if (opposite is { } limit)
                {
                    var limitPts = JoinerExportService.ResolveFrame(index, limit, first: before).Pts;
                    if (before ? frame.Pts < limitPts : frame.Pts > limitPts)
                        return null;
                    // 只保留一帧时，对齐起止时间，避免舍入误差导致按秒归并时终点早于起点。
                    if (frame.Pts == limitPts && (before ? boundary.Time < limit.Time : boundary.Time > limit.Time))
                        boundary = boundary with { Time = limit.Time };
                }
                if (before)
                {
                    // 从文件末尾回退后再前进到最后一帧时，恢复“到文件末尾”，以保留视频结束后的音频。
                    var restoreEof = original.End is null && index.FrameAtOrAfter(frame.Pts + 1) is null;
                    range = range with { End = restoreEof ? null : boundary };
                }
                else
                    range = range with { Start = boundary };
                return CaptureFrame(source, range, before, showMarkers);
            }, token);
            token.ThrowIfCancellationRequested();
            if (image is not null)
                draft.Set(cut, range);
            return image;
        }

        private bool IsEncoded(JoinerCutPreview cut) => seam.Draft.Inspection.Notices.OfType<JoinerVideoPatchNotice>()
            .Any(notice => notice.EntryIndex == cut.EntryIndex && notice.RangeIndex == cut.RangeIndex);

        private static ClipFrame? StepKeyBoundary(MediaClipIndex index, KeptRange range, bool before, bool forward, bool encoded)
        {
            var actual = JoinerExportService.LocateRange(index, range, JoinerPrecision.KeyFrame);
            var direction = forward ? 1 : -1;
            if (!before)
            {
                var start = JoinerExportService.FindKey(index, actual.First.Pts + direction, forward, forStart: true);
                return start?.Pts >= actual.EndExclusive?.Pts ? null : start;
            }

            // 左侧按下一组画面（GOP）的起点切分，队列记录的是切点前最后一帧的位置。
            long searchPts;
            if (actual.EndExclusive is { } current)
                searchPts = current.Pts + direction;
            else
            {
                if (forward)
                    return null;
                searchPts = (actual.Last ?? LastFrame(index)).Pts;
            }
            var next = JoinerExportService.FindKey(index, searchPts, forward, forStart: false);
            if (next is not { } end)
            {
                // 最后一组之后没有关键帧，但文件末尾本身是可用的出点。
                return forward && index.KeyFrameAfter(searchPts - 1) is null ? LastFrame(index) : null;
            }
            if (end.Pts <= actual.First.Pts || index.IsTransportStream && end.TransportPosition <= actual.First.TransportPosition)
                return null;
            // 重新编码的片段可以保留关键帧之后、显示更早的前导画面。
            return index.FrameAtOrBefore((encoded ? end.EndKeyPts ?? end.Pts : end.Pts) - 1);
        }

        private SeamImage CaptureFrame((MediaClipIndex Index, FrameSnapshotReader Reader) source,
            KeptRange range, bool before, bool showMarkers)
        {
            var index = source.Index;
            var actual = JoinerExportService.LocateRange(index, range, seam.Draft.Precision);
            var last = actual.Last;
            if (before && IsEncoded(seam.Before))
                (last, _) = JoinerExportService.EncodedEnd(index, range, last, actual.EndExclusive);
            var kept = before ? last ?? LastFrame(index) : actual.First;
            var marker = before ? range.End : range.Start;
            var frame = showMarkers && marker is { } saved ? JoinerExportService.ResolveFrame(index, saved, first: !before) : kept;
            var image = source.Reader.Capture(frame, new(SnapshotImageFormat.Png, Width: 400));
            return new(image.Data, Path.GetFileName(index.SourcePath), index.Seconds(kept.Pts), marker);
        }

        public void Dispose()
        {
            foreach (var (index, reader) in _sources.Values)
            {
                reader.Dispose();
                index.Dispose();
            }
            _sources.Clear();
        }
    }

    private static ClipFrame LastFrame(MediaClipIndex index) => index.PreviewLastFrame(index.ToPts(index.Duration + 1));

    private void CheckSeamSnapshot(SeamDraft draft, bool applying = false)
    {
        if ((applying && !CanEdit) || draft.Precision != _queue.Precision || draft.Container != Container ||
            !Entries.SequenceEqual(draft.Items))
            throw JoinerExportFailure.WithJoinerError(new InvalidOperationException(), JoinerExportError.PlanChanged);
    }

    internal async Task ApplySeamChangesAsync(SeamDraft draft, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckSeamSnapshot(draft, applying: true);
        if (!draft.HasChanges)
            return;
        var entries = draft.BuildEntries();
        // 按完整草稿重新定位切点并检查轨道兼容性。预览检查不能代替导出前的完整预检和确认。
        var inspection = await JoinerExportService.InspectAsync(entries, draft.Precision, draft.Container.ToLowerInvariant(),
            token, previewOnly: true);
        token.ThrowIfCancellationRequested();
        CheckSeamSnapshot(draft, applying: true);
        if (!JoinerExportService.SourcesUnchanged(draft.Inspection.Sources, inspection.Sources))
            throw JoinerExportFailure.WithJoinerError(new IOException(), JoinerExportError.SourceChanged);
        var selected = SelectionIndex;
        _queue.EditAsOne(() =>
        {
            for (var i = 0; i < entries.Length; i++)
            {
                if (!ReferenceEquals(entries[i], draft.Items[i].Entry))
                    Entries[i] = new JoinerQueueItem(entries[i], draft.Items[i].PreviewSelection, draft.Items[i].Info);
            }
        });
        if (selected >= 0)
            SelectedEntry = Entries[selected];
    }
}
