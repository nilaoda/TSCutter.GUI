using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing;

public sealed partial class JoinerQueueItem : ObservableObject
{
    private static LocalizationManager Strings => LocalizationManager.Instance;
    private readonly IReadOnlyList<KeptRange> _ranges;

    internal JoinerQueueItem(JoinerEntry entry, PreviewStreamSelection? previewSelection = null, JoinerSourceInfo? info = null)
    {
        Entry = entry;
        PreviewSelection = previewSelection;
        _ranges = JoinerExportService.NormalizeEntry(entry.Ranges);
        Info = info;
    }

    internal JoinerEntry Entry { get; }
    internal PreviewStreamSelection? PreviewSelection { get; }
    internal JoinerSourceInfo? Info { get; private set; }
    internal int RangeCount => _ranges.Count;
    internal string SuggestedContainer
    {
        get
        {
            if (Info is not null)
                return Info.Container.ToUpperInvariant();
            if (TsScramblingProbe.ShouldProbeBeforeOpening(SourcePath))
                return "TS";
            return Path.GetExtension(SourcePath).Equals(".mkv", StringComparison.OrdinalIgnoreCase) ? "MKV" : "MP4";
        }
    }

    private Exception? ProbeError { get; set; }
    [ObservableProperty] private int _number;
    public string SourcePath => Entry.SourcePath;
    public string SourceName => Path.GetFileName(SourcePath);
    public string RangeSummary => string.Join("; ", _ranges.Select(range => JoinerText.FormatRange(range.Start.Time, range.End?.Time)));
    public string RangeLabel => RangeCount > 1 ? string.Format(Strings.String_Joiner_RangeCount, RangeCount, RangeSummary) : RangeSummary;
    public string Details => string.Join(Environment.NewLine, SourcePath, RangeSummary, OutputRangeText, MediaSummary);
    public string DurationText => FormatDuration(EstimatedDuration);
    public string OutputRangeText => string.Format(Strings.String_Joiner_OutputRange,
        FormatDuration(_outputStart), FormatDuration(_outputEnd));
    private double? _outputStart;
    private double? _outputEnd;

    internal void SetOutputRange(double? start, double? end)
    {
        if (_outputStart == start && _outputEnd == end)
            return;
        _outputStart = start;
        _outputEnd = end;
        OnPropertyChanged(nameof(OutputRangeText));
        OnPropertyChanged(nameof(Details));
    }
    public bool ProbeFailed => ProbeError is not null;

    public string MediaSummary
    {
        get
        {
            if (ProbeError is { } error)
                return JoinerText.FormatError(error);
            if (Info is not { } info)
                return "…";
            var video = $"{info.VideoCodec}  {info.Width}×{info.Height}";
            if (info.FrameRate > 0)
                video += $"  {info.FrameRate:0.###} fps";
            var audio = info.Audio.Select(track => track.Channels > 0
                ? string.Format(Strings.String_Joiner_AudioChannels, track.Codec, track.Channels) : track.Codec);
            return string.Join("  ·  ", audio.Prepend(video).Prepend(info.SourceFormat.ToUpperInvariant()));
        }
    }

    internal double? EstimatedDuration => EstimateDuration(_ranges, Info);

    internal static double? EstimateDuration(IReadOnlyList<KeptRange> ranges, JoinerSourceInfo? info)
    {
        if (info is null)
            return null;
        double total = 0;
        foreach (var range in ranges)
        {
            // 出点是最后一帧的起始时间，估算时长时还要加上这一帧的时长。变帧率素材按平均帧率估算。
            var end = info.Duration;
            if (range.End is { } last)
            {
                if (info.FrameRate <= 0)
                    return null;
                end = last.Time + 1 / info.FrameRate;
            }
            if (end <= range.Start.Time)
                return null;
            total += end - range.Start.Time;
        }
        return total > 0 && total < TimeSpan.MaxValue.TotalSeconds ? total : null;
    }

    internal static string FormatDuration(double? seconds)
    {
        if (seconds is not >= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            return "—";
        var time = TimeSpan.FromSeconds(Math.Round(seconds.Value, 3));
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }

    internal void SetSourceInfo(JoinerSourceInfo? info, Exception? error)
    {
        Info = info;
        ProbeError = error;
        OnPropertyChanged(nameof(ProbeFailed));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(MediaSummary));
        OnPropertyChanged(nameof(Details));
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(RangeLabel));
        OnPropertyChanged(nameof(OutputRangeText));
        OnPropertyChanged(nameof(MediaSummary));
        OnPropertyChanged(nameof(Details));
    }
}
