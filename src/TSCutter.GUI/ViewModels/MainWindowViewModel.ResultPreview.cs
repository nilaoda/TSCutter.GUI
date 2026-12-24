using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Classic.CommonControls.Dialogs;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Player;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Web;

namespace TSCutter.GUI.ViewModels;

/// <summary>
/// 成片预览：按导出按钮将要输出的内容连续播放原片，跳过不输出的部分。CurrentTime 始终是原片时间，
/// 只在显示时换算为成片时间；下一段在当前段结束前几秒开始准备，到接缝时直接切换。
/// </summary>
public partial class MainWindowViewModel
{
    // 太早准备会长时间占用第二套解码器，太晚则来不及解码到下一段的起点。
    private const double UpcomingLeadSeconds = 5;

    /// <summary>为 <see cref="Piece"/> 提前准备的播放会话。</summary>
    private sealed class UpcomingPlayback(int piece, CancellationTokenSource cancellation, Task<PlaybackSession> session)
    {
        public int Piece { get; } = piece;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<PlaybackSession> Session { get; } = session;
    }

    private ResultPreviewPlan? resultPlan;
    private IReadOnlyList<ResultPiece> resultPieces = [];
    private int resultPieceIndex, resultSegmentIndex;
    // 刚跳到的接缝。前后两个接缝都在附近时（中间的段很短）以它为准，定位到别处后不再有效。
    private int? visitedJoint;
    // 退出预览后保留的会话只到成片中这一小段的终点，继续播放时不沿用它。
    private bool pausedInResult;
    private bool resultAdvancing;
    private UpcomingPlayback? upcomingPlayback;

    public bool IsPreviewingResult => resultPlan is not null;

    /// <summary>有可以预览的导出内容；编辑合并队列条目时没有单独的输出文件。</summary>
    private bool CanPreviewResult => CanEditVideo && !IsEditingJoinerEntry && SelectedClipCount > 0 &&
        Clips.Where(clip => clip.IsSelected).All(clip => clip.EndTime < 0 || clip.EndTime > clip.StartTime);

    /// <summary>只播放每个接缝前后几秒。</summary>
    [ObservableProperty]
    public partial bool PreviewJointsOnly { get; set; }

    public bool HasResultJoints => resultPlan is { JointCount: > 0 };

    /// <summary>预览时显示在画面上方的说明：当前位置附近的接缝，附近没有时为接缝总数。</summary>
    public string ResultPreviewText
    {
        get
        {
            if (resultPlan is not { } plan)
                return string.Empty;
            var strings = LocalizationManager.Instance;
            return plan.JointCount == 0 ? strings.String_ResultPreview_Active
                : strings.String_ResultPreview_Active + " · " + (ActiveResultJoint is > 0 and var joint
                    ? string.Format(strings.String_ResultPreview_Joint, joint, plan.JointCount)
                    : string.Format(strings.String_ResultPreview_JointCount, plan.JointCount));
        }
    }

    /// <summary>说明时间显示的是成片时间，并给出成片总长。</summary>
    public string ResultDurationText => resultPlan is { } plan
        ? string.Format(LocalizationManager.Instance.String_ResultPreview_Duration, CommonUtil.FormatSeconds(plan.Duration)) : string.Empty;

    /// <summary>时间显示：预览成片时为成片时间，否则为原片时间。</summary>
    public double DisplayedTime => resultPlan is { } plan ? plan.ToResult(resultSegmentIndex, CurrentTime) : CurrentTime;

    public double DisplayedDuration => resultPlan?.Duration ?? DurationMax;

    /// <summary>把时间显示中的位置换算为原片时间。</summary>
    public double ToSourceTime(double displayedTime) => resultPlan?.FromResult(displayedTime).SourceTime ?? displayedTime;

    /// <summary>预览时摘要的位置显示对应的原片时间。</summary>
    public string ResultSourceTimeText => IsPreviewingResult
        ? string.Format(LocalizationManager.Instance.String_ResultPreview_SourceTime, CommonUtil.FormatSeconds(CurrentTime)) : string.Empty;

    /// <summary>成片在原片时间轴上的各段，不预览时为空。</summary>
    public IReadOnlyList<TimelineKeptRange>? ResultRanges { get; private set; }

    /// <summary>当前位置附近的接缝，从 1 开始；附近没有接缝时为 0。</summary>
    public int ActiveResultJoint => NearestJoint() is { } joint ? joint.Index + 1 : 0;

    // 当前位置前后几秒内最近的接缝；Before 表示位于接缝之前，即前一段的末尾。
    private (int Index, bool Before)? NearestJoint()
    {
        if (resultPlan is not { JointCount: > 0 } plan)
            return null;
        var time = DisplayedTime;
        var segment = plan.Segments[resultSegmentIndex];
        var before = resultSegmentIndex < plan.JointCount ? segment.ResultEnd - time : double.MaxValue;
        var after = resultSegmentIndex > 0 ? time - segment.ResultStart : double.MaxValue;
        // 留出一帧以内的余量，跳到接缝之前的位置时落在稍早的画面上也算在附近。
        const double reach = ResultPreviewPlan.JointLeadSeconds + 0.1;
        if (visitedJoint == resultSegmentIndex && before <= reach)
            return (resultSegmentIndex, true);
        if (visitedJoint == resultSegmentIndex - 1 && after <= reach)
            return (resultSegmentIndex - 1, false);
        return before <= after
            ? before <= reach ? (resultSegmentIndex, true) : null
            : after <= reach ? (resultSegmentIndex - 1, false) : null;
    }

    private ResultPreviewPlan? CreateResultPlan()
    {
        if (!CanPreviewResult || _videoInstance is not { } video)
            return null;
        var clips = Clips.Where(clip => clip.IsSelected).OrderBy(clip => clip.StartTime).ToArray();
        if (IsRemoveMode)
            return ResultPreviewPlan.FromKept(CreateKeptRanges(clips), clips, DurationMax);
        IEnumerable<IEnumerable<PickedClip>> files = OutputMode switch
        {
            ClipOutputMode.Separate => clips.Select(clip => new[] { clip }),
            ClipOutputMode.ByName => ClipOutputNaming.GroupByName(clips, clip => clip.Name, clip => clip.StartTime),
            _ => [clips]
        };
        return ResultPreviewPlan.FromClips(files, DurationMax, video.FrameSeconds);
    }

    // 与导出按钮一样，拖动时间轴和定位时的短暂解码不影响可用状态，避免按钮随之闪烁。
    private bool CanStartResultPreview => !IsPreviewingResult && CanPreviewResult;

    // 按钮在定位期间保持可用，点击后先等当前画面就绪。
    private async Task WaitForSeekAsync()
    {
        if (decodeIdleCompletion is not { } idle)
            return;
        await idle.Task;
        // 让发起定位的一方先完成收尾，例如结束时间轴拖动。
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    /// <summary>进入预览，停在成片的第一个画面，由用户开始播放。</summary>
    [RelayCommand(CanExecute = nameof(CanStartResultPreview))]
    private async Task StartResultPreviewAsync()
    {
        await WaitForSeekAsync();
        if (!CanTogglePlayback || !CanStartResultPreview)
            return;
        if (CreateResultPlan() is not { } plan)
        {
            if (IsRemoveMode && CanPreviewResult)
                await ShowMessageAsync(LocalizationManager.Instance.String_RemoveMode_NothingLeft,
                    LocalizationManager.Instance.String_RemoveMode_Title, MessageBoxIcon.Information);
            return;
        }
        var video = _videoInstance;
        await PausePlaybackForNavigationAsync();
        await CompleteScrubPreviewAsync();
        // 暂停期间片段或视频可能已改动，以现在的内容为准。
        if (IsPreviewingResult || !ReferenceEquals(video, _videoInstance) || !plan.SameAs(CreateResultPlan()))
            return;
        SetResultPlan(plan);
        await SeekResultSourceAsync(plan.Segments[0].Start);
    }

    /// <summary>退出预览，停在当前画面。</summary>
    [RelayCommand]
    private void ExitResultPreview()
    {
        if (!IsPreviewingResult)
            return;
        DiscardUpcomingPlayback();
        PausePlaybackForNavigation(navigation: false);
        SetResultPlan(null);
    }

    private void SetResultPlan(ResultPreviewPlan? plan)
    {
        resultPlan = plan;
        resultPieceIndex = resultSegmentIndex = 0;
        visitedJoint = null;
        pausedInResult = plan is null;
        resultPieces = plan?.CreatePieces(PreviewJointsOnly) ?? [];
        ResultRanges = plan?.Segments.Select(segment => new TimelineKeptRange(segment.Start, segment.End)).ToArray();
        OnPropertyChanged(nameof(IsPreviewingResult));
        OnPropertyChanged(nameof(HasResultJoints));
        OnPropertyChanged(nameof(ResultRanges));
        OnPropertyChanged(nameof(DisplayedDuration));
        OnPropertyChanged(nameof(ResultDurationText));
        NotifyVideoCapabilityChanged();
        NotifyPlaybackStateChanged();
        NotifyHistoryChanged();
    }

    /// <summary>片段、勾选、导出方式或视频变化后调用：成片内容不同了就退出预览，避免播放的不是将要导出的内容。</summary>
    private void ValidateResultPreview()
    {
        if (resultPlan is { } plan && !plan.SameAs(CreateResultPlan()))
            ExitResultPreview();
    }

    private void NotifyResultPreviewAvailability()
    {
        ValidateResultPreview();
        StartResultPreviewCommand.NotifyCanExecuteChanged();
    }

    /// <summary>当前画面变化后更新成片时间和附近的接缝。</summary>
    private void NotifyResultPositionChanged()
    {
        // 播放时所在的段由播放顺序决定；暂停后导航到别处时按画面时间重新确定。
        if (resultPlan is { } plan && !IsPlaybackActive)
            resultSegmentIndex = plan.Locate(CurrentTime, resultSegmentIndex);
        OnPropertyChanged(nameof(DisplayedTime));
        if (resultPlan is null && !resultPositionShown)
            return;
        resultPositionShown = resultPlan is not null;
        OnPropertyChanged(nameof(ResultSourceTimeText));
        OnPropertyChanged(nameof(ActiveResultJoint));
        OnPropertyChanged(nameof(ResultPreviewText));
        // 拖动经过各个接缝时不逐一改变按钮的可用状态，松开后再更新。
        if (timelineScrubActive)
            return;
        AdjustJointCommand.NotifyCanExecuteChanged();
        PreviousJointCommand.NotifyCanExecuteChanged();
        NextJointCommand.NotifyCanExecuteChanged();
    }

    // 不预览时播放的每一帧不必通知这些属性，只在退出后再通知一次。
    private bool resultPositionShown;

    partial void OnPreviewJointsOnlyChanged(bool value)
    {
        if (resultPlan is not { } plan)
            return;
        DiscardUpcomingPlayback();
        resultPieces = plan.CreatePieces(value);
        // 正在播放时从当前位置按新的范围继续；离接缝较远时跳到下一个接缝之前。
        if (IsPlaybackActive)
            _ = SwitchResultPiecesAsync();
    }

    private async Task SwitchResultPiecesAsync()
    {
        await PausePlaybackForNavigationAsync();
        await StartResultPlaybackAsync();
    }

    /// <summary>
    /// 从当前画面继续播放成片；当前画面不在成片中时从其后最近的内容开始。其后没有内容时，
    /// <paramref name="replay"/> 为真则从头播放，否则停在当前画面。
    /// </summary>
    private Task StartResultPlaybackAsync(bool replay = true) => PlayResultFromAsync(resultSegmentIndex, CurrentTime, replay);

    private Task PlayResultFromAsync(int segment, double sourceTime, bool replay = true)
    {
        if (resultPlan is not { } plan || !CanTogglePlayback)
            return Task.CompletedTask;
        segment = plan.Locate(sourceTime, segment);
        var frame = _videoInstance?.FrameSeconds ?? 0;
        var index = 0;
        // 停在最后一帧时这一段已经播完，取下一段；全部播完时回到开头。
        while (index < resultPieces.Count && (resultPieces[index].Segment < segment ||
               resultPieces[index].Segment == segment && sourceTime >= resultPieces[index].End - frame * 1.5))
            index++;
        if (index == resultPieces.Count)
            return replay ? PlayResultPieceAsync(0, resultPieces[0].Range.Start) : Task.CompletedTask;
        var piece = resultPieces[index];
        return PlayResultPieceAsync(index, piece.Segment == segment ? Math.Max(piece.Range.Start, sourceTime) : piece.Range.Start);
    }

    private Task PlayResultPieceAsync(int index, double start, UpcomingPlayback? upcoming = null)
    {
        resultPieceIndex = index;
        resultSegmentIndex = resultPieces[index].Segment;
        return StartPlaybackWithOptions(resultPieces[index].Range with { Start = start }, upcoming);
    }

    /// <summary>当前一段播放结束时接着播放下一段；没有下一段时返回 false。</summary>
    private bool PlayNextResultPiece()
    {
        if (!IsPreviewingResult || resultPieceIndex + 1 >= resultPieces.Count)
            return false;
        var next = resultPieceIndex + 1;
        playbackPerformanceTimer?.Dispose();
        playbackPerformanceTimer = null;
        resultAdvancing = true;
        _ = PlayResultPieceAsync(next, resultPieces[next].Range.Start,
            upcomingPlayback is { } upcoming && upcoming.Piece == next ? upcoming : null);
        if (!playbackStarting)
            resultAdvancing = false;
        return playbackStarting;
    }

    /// <summary>播放接近当前段的结尾时，提前打开并解码下一段。</summary>
    private void PrepareNextResultPiece()
    {
        var next = resultPieceIndex + 1;
        // 网页端只有一路声音输出，提前打开会中断正在播放的声音，仍在接缝处重新定位。
        if (!IsPreviewingResult || upcomingPlayback is not null || next >= resultPieces.Count || !IsPlaybackPlaying ||
            WebUiSession.Current is not null || _videoInstance is not { } instance ||
            resultPieces[resultPieceIndex].End - CurrentTime > UpcomingLeadSeconds)
            return;
        var cancellation = new CancellationTokenSource();
        var options = CreatePlaybackOptions(instance, resultPieces[next].Range);
        upcomingPlayback = new(next, cancellation, Task.Run(() => PlaybackSession.PrepareAsync(options, cancellation.Token,
            owner => AttachPlaybackSession(owner, instance))));
    }

    /// <summary>取出提前准备的会话并替换当前会话；准备失败时返回 null，由调用方重新定位当前会话。</summary>
    private async Task<PlaybackSession?> TakeUpcomingPlaybackAsync(UpcomingPlayback upcoming, CancellationToken token)
    {
        PlaybackSession session;
        try { session = await upcoming.Session; }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            Console.WriteLine($"Failed to prepare the next segment: {exception}");
            DiscardUpcomingPlayback();
            return null;
        }
        // 等待期间已停止播放时，会话由 DiscardUpcomingPlayback 释放。
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(upcomingPlayback, upcoming))
            return null;
        upcomingPlayback = null;
        var previous = playbackSession;
        playbackSession = session;
        session.SetVolume(EffectivePreviewVolume);
        session.SetPresentationSize(PlaybackTargetSize);
        if (previous is not null)
        {
            previous.Cancel();
            playbackStopTask = Task.WhenAll(playbackStopTask, DisposePlaybackAsync(previous));
        }
        return session;
    }

    private void DiscardUpcomingPlayback()
    {
        if (upcomingPlayback is not { } upcoming)
            return;
        upcomingPlayback = null;
        upcoming.Cancellation.Cancel();
        playbackStopTask = Task.WhenAll(playbackStopTask, DisposeUpcomingAsync(upcoming.Session));
    }

    private static async Task DisposeUpcomingAsync(Task<PlaybackSession> session)
    {
        PlaybackSession prepared;
        try { prepared = await session.ConfigureAwait(false); }
        catch { return; /* 取消或失败时会话已自行释放。 */ }
        await DisposePlaybackAsync(prepared).ConfigureAwait(false);
    }

    private int? PreviousJointIndex()
    {
        if (resultPlan is not { } plan)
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
        if (resultPlan is not { } plan)
            return null;
        // 已经在接缝前几秒之内时取再后一个；留出余量，跳转后停在稍早的画面上时不再停在同一个接缝。
        var time = DisplayedTime + 0.1;
        for (var index = resultSegmentIndex; index < plan.JointCount; index++)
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
        if (resultPlan is not { } plan || joint < 0 || joint >= plan.JointCount || !CanTogglePlayback)
            return;
        var playing = IsPlaybackActive;
        var (segment, time) = plan.FromResult(plan.JointLeadTime(joint));
        await PausePlaybackForNavigationAsync();
        await CompleteScrubPreviewAsync();
        if (!ReferenceEquals(plan, resultPlan))
            return;
        resultSegmentIndex = segment;
        visitedJoint = joint;
        if (playing)
            await PlayResultFromAsync(segment, time);
        else
            await SeekResultSourceAsync(time);
    }

    /// <summary>预览时用其他方式跳到了不会输出的画面：退出预览，留在该画面。拖动时间轴经过这些画面时不退出。</summary>
    private void LeaveResultPreviewOutsidePlan(double time)
    {
        if (resultPlan is { } plan && !IsPlaybackActive && !timelineScrubActive && !plan.Contains(plan.Locate(time, resultSegmentIndex), time))
            ExitResultPreview();
    }

    /// <summary>
    /// 从时间轴或导航条定位到原片的某一时间。预览成片时精确定位到画面，该时间不在成片中时显示其后最近一段的
    /// 第一个画面，其后没有内容时显示最后一个画面。
    /// </summary>
    public Task SeekSourceTimeAsync(double sourceTime)
    {
        visitedJoint = null;
        return IsPreviewingResult ? SeekResultSourceAsync(sourceTime) : SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(sourceTime));
    }

    /// <summary>从全屏进度条或跳转时间定位到时间显示中的某一位置。</summary>
    public Task SeekDisplayedTimeAsync(double displayedTime)
    {
        if (resultPlan is not { } plan)
            return SeekToTimeAndDrawFrameAsync(TimeSpan.FromSeconds(displayedTime));
        visitedJoint = null;
        (resultSegmentIndex, var time) = plan.FromResult(displayedTime);
        return SeekResultSourceAsync(LimitToLastPicture(plan.Segments[resultSegmentIndex], time));
    }

    // 定位取目标时间之后的第一个画面，因此目标要早于段内最后一个画面，否则会显示段外的画面。
    private double LimitToLastPicture(ResultSegment segment, double sourceTime) => segment.Range.End is null ? sourceTime
        : Math.Min(sourceTime, Math.Max(segment.Start, segment.End - (_videoInstance?.FrameSeconds ?? 0) * 1.5));

    private async Task SeekResultSourceAsync(double sourceTime)
    {
        if (resultPlan is not { } plan || _videoInstance is not { } video)
            return;
        resultSegmentIndex = plan.Locate(sourceTime, resultSegmentIndex);
        var segment = plan.Segments[resultSegmentIndex];
        sourceTime = LimitToLastPicture(segment, sourceTime);
        if (sourceTime <= segment.Start)
        {
            await SeekToKeyFrameAndDrawFrameAsync(video.SecondsToPts(segment.Start));
            return;
        }
        await DecodeExactFrameAsync(instance => instance.DecodeFrameFromPtsAsync(video.SecondsToPts(sourceTime)));
        // 关键帧剪辑时这里可能不是关键帧，与播放停下的画面一样，退出预览后标记前先吸附到关键帧。
        if (ReferenceEquals(video, _videoInstance) && !UsesFrameAccurateCut)
            lastFrameFromPlayback = true;
    }

    private bool CanAdjustJoint => IsPreviewingResult && !IsPlaybackActive && NearestJoint() is not null;

    /// <summary>
    /// 退出预览并回到附近接缝的切点：在接缝之前为前一段的终点，在接缝之后为后一段的起点。
    /// 删除模式下分别是删除范围的起点和终点。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAdjustJoint))]
    private async Task AdjustJointAsync()
    {
        await WaitForSeekAsync();
        if (IsDecoding || resultPlan is not { } plan || NearestJoint() is not { } joint || _videoInstance is not { } video)
            return;
        var clip = joint.Before ? plan.Segments[joint.Index].EndClip : plan.Segments[joint.Index + 1].StartClip;
        if (clip is null)
            return;
        var atEnd = joint.Before != IsRemoveMode;
        var pts = atEnd ? clip.EndPts : clip.StartPts;
        if (pts == long.MinValue)
            pts = video.SecondsToPts(atEnd ? clip.EndTime : clip.StartTime);
        ExitResultPreview();
        await playbackPauseTask;
        SelectClip(clip);
        await JumpToTimeAsync(pts);
    }
}
