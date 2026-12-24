using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>
/// 打开 TS 后在后台核对时长，明显不符合内容时在主窗口顶部提示，并提供时间轴修复入口。
/// 检查不阻塞打开和预览；关闭或更换文件时取消。
/// </summary>
public sealed partial class DurationNoticeViewModel : ObservableObject
{
    private CancellationTokenSource? cancellation;
    private double durationSeconds;
    private double? estimatedSeconds;

    /// <summary>最近一次检查；没有检查时为已完成的任务。</summary>
    internal Task IdleTask { get; private set; } = Task.CompletedTask;

    public bool IsVisible => estimatedSeconds is not null;

    /// <summary>时间轴修复只支持 188 字节的 TS；M2TS 只提示，不显示修复按钮。</summary>
    [ObservableProperty]
    public partial bool CanRepair { get; private set; }

    public string Text => estimatedSeconds is { } estimate
        ? string.Format(LocalizationManager.Instance.String_DurationNotice_Text, Format(durationSeconds), Format(estimate))
        : string.Empty;

    /// <summary>开始检查刚打开的视频；不是可按字节剪辑的 TS 时只清除旧提示。</summary>
    internal void Check(VideoInstance? video, string path)
    {
        Reset();
        if (video is not { CanBinaryClip: true })
            return;
        cancellation = new CancellationTokenSource();
        IdleTask = CheckAsync(path, video.PacketLayout, video.GetVideoDurationInSeconds(), video.ProgramPcrPid,
            cancellation.Token);
    }

    /// <summary>取消检查并清除提示。</summary>
    internal void Reset()
    {
        cancellation?.Cancel();
        cancellation = null;
        SetEstimate(null);
    }

    [RelayCommand]
    private void Dismiss() => Reset();

    internal void RefreshLocalizedText() => OnPropertyChanged(nameof(Text));

    private async Task CheckAsync(string path, TsPacketLayout layout, double duration, int? programPcrPid,
        CancellationToken token)
    {
        try
        {
            var estimate = await TsDurationProbe.EstimateIfSuspiciousAsync(path, layout, duration, programPcrPid, token);
            if (token.IsCancellationRequested || estimate is null)
                return;
            durationSeconds = duration;
            CanRepair = layout.PacketSize == TsPacket.Size;
            SetEstimate(estimate);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 只是附加提示，读取失败不影响预览和剪辑。
            Console.WriteLine($"Duration check failed: {exception.Message}");
        }
    }

    private void SetEstimate(double? value)
    {
        if (estimatedSeconds == value)
            return;
        estimatedSeconds = value;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(IsVisible));
    }

    private static string Format(double seconds)
    {
        // 舍去小数，与状态栏的时长对得上。
        var time = TimeSpan.FromSeconds(Math.Floor(seconds));
        return $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}";
    }
}
