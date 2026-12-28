using System;
using System.Collections.Generic;
using System.IO;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Editing.Joiner;

/// <summary>同一源文件中要保留的区间。终点为最后保留的一帧，null 表示保留到文件末尾。</summary>
internal sealed record JoinerEntry(string SourcePath, IReadOnlyList<KeptRange> Ranges, int? ProgramId = null,
    int? VideoStreamIndex = null, IReadOnlyList<int>? StreamIndices = null, IReadOnlyList<int>? ExcludedStreamPids = null,
    int? VideoPid = null);

internal enum JoinerPrecision { FrameAccurate, KeyFrame }

/// <summary>预检确定的实际切点，时间相对于各自源文件的时间轴原点。</summary>
internal sealed record JoinerCutPreview(int EntryIndex, int RangeIndex, double StartSeconds, double? EndSeconds);

// 核对预检结果时比较通知中的字段值，提示文本由界面按当前语言生成。
internal abstract record JoinerExportNotice(string SourcePath);

internal sealed record JoinerVideoBoundaryNotice(string SourcePath) : JoinerExportNotice(SourcePath);

internal sealed record JoinerTransportBoundaryNotice(string SourcePath, double StartSeconds, double EndSeconds, int VideoPid)
    : JoinerExportNotice(SourcePath);

internal sealed record JoinerVideoSeamVerifiedNotice(string SourcePath, string PreviousSourcePath,
    double PreviousEndSeconds, double StartSeconds, AVCodecID Codec, string VerificationIdentity) : JoinerExportNotice(SourcePath);

internal sealed record JoinerVideoPatchNotice(string SourcePath, int EntryIndex, int RangeIndex,
    AVCodecID SourceCodec, AVCodecID TargetCodec, double DurationSeconds, int Width, int Height, double FrameRate,
    AVFieldOrder FieldOrder, long TotalVideoTicks90k, string? SourceProfile, string? TargetProfile) : JoinerExportNotice(SourcePath);

internal sealed record JoinerAudioFormat(AVCodecID Codec, int Rate, int Channels, ulong Mask, int Profile,
    int FrameSize, string Configuration)
{
    public string Layout => Mask switch
    {
        4 => "1.0", 3 => "2.0", 0x3f => "5.1", 0x60f => "5.1(side)", 0x63f => "7.1",
        _ => $"{Channels} ch (0x{Mask:X})"
    };
}

internal sealed record JoinerAudioTarget(int Slot, int DonorEntry, int StreamIndex, JoinerAudioFormat Format, long BitRate);

internal sealed record JoinerAudioPatchNotice(string SourcePath, int EntryIndex, int RangeIndex, int InputTrackIndex,
    JoinerAudioFormat Source, JoinerAudioTarget Target, long Duration90k) : JoinerExportNotice(SourcePath);

internal enum JoinerInspectionStage { PreparingTransport, VerifyingVideo }
internal readonly record struct JoinerInspectionProgress(JoinerInspectionStage Stage, double? Percent = null);

internal sealed record JoinerSourceStamp(string Path, long Length, DateTime Modified, FileVersionStamp? Version);

internal record JoinerExportInspection(bool RequiresTranscode, IReadOnlyList<JoinerExportNotice> Notices,
    IReadOnlyList<JoinerCutPreview> Cuts)
{
    internal IReadOnlyList<JoinerSourceStamp> Sources { get; init; } = [];
    internal bool Reinterleave { get; init; }
    internal string? AudioPlanIdentity { get; init; }
}

// 文件标识只能判断文件是否被替换；还要核对长度和修改时间，以免覆盖确认后被原地改写的文件。
internal sealed class JoinerApprovedTarget(OutputFileOwnership identity, long length, DateTime lastWriteTimeUtc) : IDisposable
{
    public bool Matches(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length == length && file.LastWriteTimeUtc == lastWriteTimeUtc && identity.Matches(path);
    }

    public void Dispose() => identity.Dispose();
}

internal enum JoinerExportError
{
    OutputChanged, OutputIdentity, SourceChanged, PlanChanged, TranscodeRequired, RangeCount, UnsupportedContainer,
    EmptyRange, AudioPatchTooShort, InvalidRange, InputContainer, MixedContainers, VideoUnavailable, ProgramUnavailable,
    TrackUnavailable, TrackCount, TrackMatch, NoSafeConversion, DecoderUnavailable, FrameUnavailable, NoSafeKeyframe,
    IncompleteGop, FinalFrameDuration, TransportConfiguration, TransportTimestamps, InvalidSource, UnsafeAvs2Splice,
    VideoVerificationUnavailable, VideoVerificationMismatch, HdrMismatch
}

internal sealed record JoinerExportFailure(JoinerExportError Code, string? Path, object?[] Arguments)
{
    // 保留原异常类型和诊断信息，另存错误码及参数供界面生成本地化提示。
    public static T WithJoinerError<T>(T exception, JoinerExportError code, string? path = null, params object?[] arguments)
        where T : Exception
    {
        exception.Data[typeof(JoinerExportFailure)] = new JoinerExportFailure(code, path, arguments);
        return exception;
    }

    public static JoinerExportFailure? From(Exception exception) =>
        exception.Data[typeof(JoinerExportFailure)] as JoinerExportFailure;
}
