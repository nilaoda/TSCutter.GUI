using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>
/// 成片预览：按导出按钮将要输出的内容连续播放原片，跳过不输出的部分。画面的当前时间始终是原片时间，
/// 只在显示时换算为成片时间；下一段在当前段结束前几秒开始准备，到接缝时直接切换。
/// </summary>
public sealed partial class ResultPreviewViewModel : ObservableObject
{
    private readonly VideoPreviewViewModel preview;
    private readonly IPreviewHost host;

    internal ResultPreviewViewModel(VideoPreviewViewModel preview, IPreviewHost host)
    {
        this.preview = preview;
        this.host = host;
    }

    // 太早准备会长时间占用第二套解码器，太晚则来不及解码到下一段的起点。
    private const double UpcomingLeadSeconds = 5;

    private ResultPreviewPlan? activePlan;
    private IReadOnlyList<ResultPiece> pieces = [];
    private int pieceIndex, segmentIndex;
    // 刚跳到的接缝。前后两个接缝都在附近时（中间的段很短）以它为准，定位到别处后不再有效。
    private int? visitedJoint;

    public bool IsActive => activePlan is not null;

    /// <summary>有可以预览的导出内容；编辑合并队列条目时没有单独的输出文件。</summary>
    private bool CanPreview => host.CanEditVideo && !host.IsEditingJoinerEntry && host.Clips.Any(clip => clip.IsSelected) &&
        host.Clips.Where(clip => clip.IsSelected).All(clip => clip.EndTime < 0 || clip.EndTime > clip.StartTime);

    /// <summary>只播放每个接缝前后几秒。</summary>
    [ObservableProperty]
    public partial bool JointsOnly { get; set; }

    public bool HasJoints => activePlan is { JointCount: > 0 };

    /// <summary>预览时显示在画面上方的说明：当前位置附近的接缝，附近没有时为接缝总数。</summary>
    public string Text
    {
        get
        {
            if (activePlan is not { } plan)
                return string.Empty;
            var strings = LocalizationManager.Instance;
            return plan.JointCount == 0 ? strings.String_ResultPreview_Active
                : strings.String_ResultPreview_Active + " · " + (ActiveJoint is > 0 and var joint
                    ? string.Format(strings.String_ResultPreview_Joint, joint, plan.JointCount)
                    : string.Format(strings.String_ResultPreview_JointCount, plan.JointCount));
        }
    }

    /// <summary>说明时间显示的是成片时间，并给出成片总长。</summary>
    public string DurationText => activePlan is { } plan
        ? string.Format(LocalizationManager.Instance.String_ResultPreview_Duration, CommonUtil.FormatSeconds(plan.Duration)) : string.Empty;

    /// <summary>时间显示：预览成片时为成片时间，否则为原片时间。</summary>
    public double DisplayedTime => activePlan is { } plan ? plan.ToResult(segmentIndex, preview.CurrentTime) : preview.CurrentTime;

    public double DisplayedDuration => activePlan?.Duration ?? preview.DurationMax;

    public string DisplayedTimeText => TimecodeDisplay.Enabled
        ? TimecodeDisplay.Format(DisplayedTime)
        : CommonUtil.FormatSeconds(DisplayedTime);

    public string DisplayedDurationText => TimecodeDisplay.Enabled
        ? TimecodeDisplay.Format(DisplayedDuration)
        : CommonUtil.FormatSeconds(DisplayedDuration);

    /// <summary>把时间显示中的位置换算为原片时间。</summary>
    public double ToSourceTime(double displayedTime) => activePlan?.FromResult(displayedTime).SourceTime ?? displayedTime;

    /// <summary>预览时摘要的位置显示对应的原片时间。</summary>
    public string SourceTimeText => IsActive
        ? string.Format(LocalizationManager.Instance.String_ResultPreview_SourceTime, CommonUtil.FormatSeconds(preview.CurrentTime)) : string.Empty;

    /// <summary>成片在原片时间轴上的各段，不预览时为空。</summary>
    public IReadOnlyList<TimelineKeptRange>? Ranges { get; private set; }

    /// <summary>当前位置附近的接缝，从 1 开始；附近没有接缝时为 0。</summary>
    public int ActiveJoint => NearestJoint() is { } joint ? joint.Index + 1 : 0;

    // 当前位置前后几秒内最近的接缝；Before 表示位于接缝之前，即前一段的末尾。
    private (int Index, bool Before)? NearestJoint()
    {
        if (activePlan is not { JointCount: > 0 } plan)
            return null;
        var time = DisplayedTime;
        var segment = plan.Segments[segmentIndex];
        var before = segmentIndex < plan.JointCount ? segment.ResultEnd - time : double.MaxValue;
        var after = segmentIndex > 0 ? time - segment.ResultStart : double.MaxValue;
        // 留出一帧以内的余量，跳到接缝之前的位置时落在稍早的画面上也算在附近。
        const double reach = ResultPreviewPlan.JointLeadSeconds + 0.1;
        if (visitedJoint == segmentIndex && before <= reach)
            return (segmentIndex, true);
        if (visitedJoint == segmentIndex - 1 && after <= reach)
            return (segmentIndex - 1, false);
        return before <= after
            ? before <= reach ? (segmentIndex, true) : null
            : after <= reach ? (segmentIndex - 1, false) : null;
    }

    private ResultPreviewPlan? CreatePlan()
    {
        if (!CanPreview || preview.Video is not { } video)
            return null;
        var clips = host.Clips.Where(clip => clip.IsSelected).OrderBy(clip => clip.StartTime).ToArray();
        if (host.IsRemoveMode)
            return ResultPreviewPlan.FromKept(host.ClipTasks.CreateKeptRanges(clips), clips, preview.DurationMax);
        IEnumerable<IEnumerable<PickedClip>> files = host.ClipExport.Mode switch
        {
            ClipOutputMode.Separate => clips.Select(clip => new[] { clip }),
            ClipOutputMode.ByName => ClipOutputNaming.GroupByName(clips, clip => clip.Name, clip => clip.StartTime),
            _ => [clips]
        };
        return ResultPreviewPlan.FromClips(files, preview.DurationMax, video.FrameSeconds);
    }

    // 与导出按钮一样，拖动时间轴和定位时的短暂解码不影响可用状态，避免按钮随之闪烁。
    private bool CanStart => !IsActive && CanPreview;

    // 按钮在定位期间保持可用，点击后先等当前画面就绪。
    private async Task WaitForSeekAsync()
    {
        if (preview.DecodeIdle is not { IsCompleted: false } idle)
            return;
        await idle;
        // 让发起定位的一方先完成收尾，例如结束时间轴拖动。
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    /// <summary>进入预览，停在成片的第一个画面，由用户开始播放。</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        await WaitForSeekAsync();
        if (!preview.Playback.CanToggle || !CanStart)
            return;
        if (CreatePlan() is not { } plan)
        {
            if (host.IsRemoveMode && CanPreview)
                await MainWindowMessages.ShowAsync(LocalizationManager.Instance.String_RemoveMode_NothingLeft,
                    LocalizationManager.Instance.String_RemoveMode_Title, MessageBoxIcon.Information);
            return;
        }
        var video = preview.Video;
        await preview.Playback.PauseForNavigationAsync();
        await preview.Scrub.CompleteAsync();
        // 暂停期间片段或视频可能已改动，以现在的内容为准。
        if (IsActive || !ReferenceEquals(video, preview.Video) || !plan.SameAs(CreatePlan()))
            return;
        SetPlan(plan);
        await SeekSourceAsync(plan.Segments[0].Start);
    }

    /// <summary>退出预览，停在当前画面。</summary>
    [RelayCommand]
    private void Exit()
    {
        if (!IsActive)
            return;
        preview.Playback.DiscardUpcoming();
        preview.Playback.Pause(navigation: false);
        SetPlan(null);
    }

    private void SetPlan(ResultPreviewPlan? plan)
    {
        activePlan = plan;
        pieceIndex = segmentIndex = 0;
        visitedJoint = null;
        preview.Playback.PausedInResult = plan is null;
        pieces = plan?.CreatePieces(JointsOnly) ?? [];
        Ranges = plan?.Segments.Select(segment => new TimelineKeptRange(segment.Start, segment.End)).ToArray();
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(HasJoints));
        OnPropertyChanged(nameof(Ranges));
        OnPropertyChanged(nameof(DisplayedDuration));
        OnPropertyChanged(nameof(DurationText));
        host.NotifyVideoCapabilityChanged();
        preview.Playback.NotifyStateChanged();
        host.NotifyHistoryChanged();
    }

    /// <summary>片段、勾选、导出方式或视频变化后调用：成片内容不同了就退出预览，避免播放的不是将要导出的内容。</summary>
    private void Validate()
    {
        if (activePlan is { } plan && !plan.SameAs(CreatePlan()))
            Exit();
    }

    internal void RefreshAvailability()
    {
        Validate();
        StartCommand.NotifyCanExecuteChanged();
    }

    /// <summary>当前画面变化后更新成片时间和附近的接缝。</summary>
    internal void NotifyPositionChanged()
    {
        // 播放时所在的段由播放顺序决定；暂停后导航到别处时按画面时间重新确定。
        if (activePlan is { } plan && !preview.Playback.IsActive)
            segmentIndex = plan.Locate(preview.CurrentTime, segmentIndex);
        OnPropertyChanged(nameof(DisplayedTime));
        OnPropertyChanged(nameof(DisplayedTimeText));
        if (activePlan is null && !positionShown)
            return;
        positionShown = activePlan is not null;
        OnPropertyChanged(nameof(SourceTimeText));
        OnPropertyChanged(nameof(ActiveJoint));
        OnPropertyChanged(nameof(Text));
        // 拖动经过各个接缝时不逐一改变按钮的可用状态，松开后再更新。
        if (preview.Playback.IsTimelineScrubActive)
            return;
        AdjustJointCommand.NotifyCanExecuteChanged();
        PreviousJointCommand.NotifyCanExecuteChanged();
        NextJointCommand.NotifyCanExecuteChanged();
    }

    internal void NotifyDurationChanged()
    {
        OnPropertyChanged(nameof(DisplayedDuration));
        OnPropertyChanged(nameof(DisplayedDurationText));
    }

    internal void NotifyTimeDisplayChanged()
    {
        OnPropertyChanged(nameof(DisplayedTimeText));
        OnPropertyChanged(nameof(DisplayedDurationText));
    }

    internal void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(SourceTimeText));
    }

    // 不预览时播放的每一帧不必通知这些属性，只在退出后再通知一次。
    private bool positionShown;

    partial void OnJointsOnlyChanged(bool value)
    {
        if (activePlan is not { } plan)
            return;
        preview.Playback.DiscardUpcoming();
        pieces = plan.CreatePieces(value);
        // 正在播放时从当前位置按新的范围继续；离接缝较远时跳到下一个接缝之前。
        if (preview.Playback.IsActive)
            _ = SwitchPiecesAsync();
    }

    private async Task SwitchPiecesAsync()
    {
        await preview.Playback.PauseForNavigationAsync();
        await PlayAsync();
    }

    /// <summary>
    /// 从当前画面继续播放成片；当前画面不在成片中时从其后最近的内容开始。其后没有内容时，
    /// <paramref name="replay"/> 为真则从头播放，否则停在当前画面。
    /// </summary>
    internal Task PlayAsync(bool replay = true) => PlayFromAsync(segmentIndex, preview.CurrentTime, replay);

    private Task PlayFromAsync(int segment, double sourceTime, bool replay = true)
    {
        if (activePlan is not { } plan || !preview.Playback.CanToggle)
            return Task.CompletedTask;
        segment = plan.Locate(sourceTime, segment);
        var frame = preview.Video?.FrameSeconds ?? 0;
        var index = 0;
        // 停在最后一帧时这一段已经播完，取下一段；全部播完时回到开头。
        while (index < pieces.Count && (pieces[index].Segment < segment ||
               pieces[index].Segment == segment && sourceTime >= pieces[index].End - frame * 1.5))
            index++;
        if (index == pieces.Count)
            return replay ? PlayPieceAsync(0, pieces[0].Range.Start) : Task.CompletedTask;
        var piece = pieces[index];
        return PlayPieceAsync(index, piece.Segment == segment ? Math.Max(piece.Range.Start, sourceTime) : piece.Range.Start);
    }

    private Task PlayPieceAsync(int index, double start, UpcomingPlayback? upcoming = null)
    {
        pieceIndex = index;
        segmentIndex = pieces[index].Segment;
        return preview.Playback.StartAsync(pieces[index].Range with { Start = start }, upcoming);
    }

    /// <summary>当前一段播放结束时接着播放下一段；没有下一段时返回 false。</summary>
    internal bool PlayNextPiece()
    {
        if (!IsActive || pieceIndex + 1 >= pieces.Count)
            return false;
        var next = pieceIndex + 1;
        return preview.Playback.Advance(() => PlayPieceAsync(next, pieces[next].Range.Start,
            preview.Playback.Upcoming is { } upcoming && upcoming.Piece == next ? upcoming : null));
    }

    /// <summary>播放接近当前段的结尾时，提前打开并解码下一段。</summary>
    internal void PrepareNextPiece()
    {
        var next = pieceIndex + 1;
        // 网页端只有一路声音输出，提前打开会中断正在播放的声音，仍在接缝处重新定位。
        if (!IsActive || preview.Playback.Upcoming is not null || next >= pieces.Count || !preview.Playback.IsPlaying ||
            WebUiSession.Current is not null || preview.Video is not { } instance ||
            pieces[pieceIndex].End - preview.CurrentTime > UpcomingLeadSeconds)
            return;
        preview.Playback.PrepareUpcoming(next, pieces[next].Range, instance);
    }

    private int? PreviousJointIndex()
    {
        if (activePlan is not { } plan)
            return null;
        // 刚越过跳转位置时回到再前一个接缝，否则重看当前接缝。
        var time = DisplayedTime - 1;
        for (var index = plan.JointCount - 1; index >= 0; index--)
            if (plan.JointLeadTime(index) < time)
                return index;
        return null;
    }

    private int? NextJointIndex()
    {
        if (activePlan is not { } plan)
            return null;
        // 已经在接缝前几秒之内时取再后一个；留出余量，跳转后停在稍早的画面上时不再停在同一个接缝。
        var time = DisplayedTime + 0.1;
        for (var index = segmentIndex; index < plan.JointCount; index++)
            if (plan.JointLeadTime(index) > time)
                return index;
        return null;
    }

    private bool CanGoToPreviousJoint => PreviousJointIndex() is not null;
    private bool CanGoToNextJoint => NextJointIndex() is not null;

    [RelayCommand(CanExecute = nameof(CanGoToPreviousJoint), AllowConcurrentExecutions = true)]
    private Task PreviousJointAsync() => PreviousJointIndex() is { } joint ? GoToJointAsync(joint) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanGoToNextJoint), AllowConcurrentExecutions = true)]
    private Task NextJointAsync() => NextJointIndex() is { } joint ? GoToJointAsync(joint) : Task.CompletedTask;

    /// <summary>跳到接缝之前几秒：正在播放时从那里继续播放，暂停时只显示画面。</summary>
    public async Task GoToJointAsync(int joint)
    {
        if (activePlan is not { } plan || joint < 0 || joint >= plan.JointCount || !preview.Playback.CanToggle)
            return;
        var playing = preview.Playback.IsActive;
        var (segment, time) = plan.FromResult(plan.JointLeadTime(joint));
        await preview.Playback.PauseForNavigationAsync();
        await preview.Scrub.CompleteAsync();
        if (!ReferenceEquals(plan, activePlan))
            return;
        segmentIndex = segment;
        visitedJoint = joint;
        if (playing)
            await PlayFromAsync(segment, time);
        else
            await SeekSourceAsync(time);
    }

    /// <summary>预览时用其他方式跳到了不会输出的画面：退出预览，留在该画面。拖动时间轴经过这些画面时不退出。</summary>
    internal void LeaveOutsidePlan(double time)
    {
        if (activePlan is { } plan && !preview.Playback.IsActive && !preview.Playback.IsTimelineScrubActive && !plan.Contains(plan.Locate(time, segmentIndex), time))
            Exit();
    }

    /// <summary>
    /// 从时间轴或导航条定位到原片的某一时间。预览成片时精确定位到画面，该时间不在成片中时显示其后最近一段的
    /// 第一个画面，其后没有内容时显示最后一个画面。
    /// </summary>
    public Task SeekSourceTimeAsync(double sourceTime)
    {
        visitedJoint = null;
        return IsActive ? SeekSourceAsync(sourceTime) : preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(sourceTime));
    }

    /// <summary>从全屏进度条或跳转时间定位到时间显示中的某一位置。</summary>
    public Task SeekDisplayedTimeAsync(double displayedTime)
    {
        if (activePlan is not { } plan)
            return preview.SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(displayedTime));
        visitedJoint = null;
        (segmentIndex, var time) = plan.FromResult(displayedTime);
        return SeekSourceAsync(LimitToLastPicture(plan.Segments[segmentIndex], time));
    }

    // 定位取目标时间之后的第一个画面，因此目标要早于段内最后一个画面，否则会显示段外的画面。
    private double LimitToLastPicture(ResultSegment segment, double sourceTime) => segment.Range.End is null ? sourceTime
        : Math.Min(sourceTime, Math.Max(segment.Start, segment.End - (preview.Video?.FrameSeconds ?? 0) * 1.5));

    private async Task SeekSourceAsync(double sourceTime)
    {
        if (activePlan is not { } plan || preview.Video is not { } video)
            return;
        segmentIndex = plan.Locate(sourceTime, segmentIndex);
        var segment = plan.Segments[segmentIndex];
        sourceTime = LimitToLastPicture(segment, sourceTime);
        if (sourceTime <= segment.Start)
        {
            await preview.SeekToKeyFrameAndDrawFrameAsync(video.SecondsToPts(segment.Start));
            return;
        }
        await preview.DecodeExactFrameAsync(instance => instance.DecodeFrameFromPtsAsync(video.SecondsToPts(sourceTime)));
        // 关键帧剪辑时这里可能不是关键帧，与播放停下的画面一样，退出预览后标记前先吸附到关键帧。
        if (ReferenceEquals(video, preview.Video) && !host.ExportSettings.CutMode.UsesFrameAccurate)
            preview.IsPlaybackFrame = true;
    }

    private bool CanAdjustJoint => IsActive && !preview.Playback.IsActive && NearestJoint() is not null;

    /// <summary>
    /// 退出预览并回到附近接缝的切点：在接缝之前为前一段的终点，在接缝之后为后一段的起点。
    /// 删除模式下分别是删除范围的起点和终点。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAdjustJoint))]
    private async Task AdjustJointAsync()
    {
        await WaitForSeekAsync();
        if (preview.IsDecoding || activePlan is not { } plan || NearestJoint() is not { } joint || preview.Video is not { } video)
            return;
        var clip = joint.Before ? plan.Segments[joint.Index].EndClip : plan.Segments[joint.Index + 1].StartClip;
        if (clip is null)
            return;
        var atEnd = joint.Before != host.IsRemoveMode;
        var pts = atEnd ? clip.EndPts : clip.StartPts;
        if (pts == long.MinValue)
            pts = video.SecondsToPts(atEnd ? clip.EndTime : clip.StartTime);
        Exit();
        await preview.Playback.PauseTask;
        host.SelectClip(clip);
        await preview.JumpToTimeAsync(pts);
    }
}
