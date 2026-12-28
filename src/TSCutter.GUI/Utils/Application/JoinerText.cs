using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Utils.Application;

internal static class JoinerText
{
    private static LocalizationManager Strings => LocalizationManager.Instance;

    internal static string FormatRange(double start, double? end) => start == 0 && end is null
        ? Strings.String_Joiner_FullFile
        : $"{CommonUtil.FormatSeconds(start)} – {(end is { } time ? CommonUtil.FormatSeconds(time) : Strings.String_ClipPoints_EndOfFile)}";

    internal static string FormatSummary(JoinerExportInspection inspection, int adjusted)
    {
        var actions = new List<string>();
        if (inspection.Reinterleave)
            actions.Add(Strings.String_Joiner_Reinterleave);
        else if (!inspection.RequiresTranscode)
            actions.Add(Strings.String_Joiner_CopyOnly);
        var hasEdges = inspection.Notices.Any(notice => notice is JoinerVideoBoundaryNotice or JoinerTransportBoundaryNotice);
        if (hasEdges)
            actions.Add(Strings.String_Joiner_EncodeEdges);
        var patches = inspection.Notices.OfType<JoinerVideoPatchNotice>().ToArray();
        if (patches.Length > 0)
        {
            var duration = patches.Sum(patch => patch.DurationSeconds);
            actions.Add(string.Format(Strings.String_Joiner_VideoPatch, CodecNames.Get(patches[0].TargetCodec),
                CommonUtil.FormatSeconds(duration)));
            if (!hasEdges)
            {
                var copy = 1 - duration * 90000 / patches[0].TotalVideoTicks90k;
                actions.Add(string.Format(Strings.String_Joiner_VideoCopied, copy));
            }
        }
        var audio = inspection.Notices.OfType<JoinerAudioPatchNotice>().ToArray();
        if (audio.Length > 0 && patches.Length == 0 && !hasEdges)
            actions.Add(Strings.String_Joiner_CopyVideo);
        foreach (var group in audio.GroupBy(item => item.Target))
        {
            var target = group.Key;
            actions.Add(string.Format(Strings.String_Joiner_EncodeAudio, target.Slot + 1, CodecNames.Get(target.Format.Codec),
                target.Format.Layout, CommonUtil.FormatSeconds(group.Sum(item => item.Duration90k) / 90000.0)));
        }
        if (inspection.Notices.Any(notice => notice is JoinerVideoSeamVerifiedNotice))
            actions.Add(Strings.String_Joiner_SeamVerified);
        if (adjusted > 0)
            actions.Add(string.Format(Strings.String_Joiner_AdjustedCount, adjusted));
        return string.Join("  ·  ", actions);
    }

    internal static (string[] All, string[] Changed) FormatCuts(JoinerEntry[] entries, IReadOnlyList<JoinerCutPreview> cuts)
    {
        // 预检中的段号按条目内归并后的范围计算，不能直接用来索引原始范围。
        var normalized = entries.Select(entry => JoinerExportService.NormalizeEntry(entry.Ranges)).ToArray();
        var all = new List<string>();
        var changed = new List<string>();
        foreach (var cut in cuts)
        {
            var range = normalized[cut.EntryIndex][cut.RangeIndex];
            var actual = FormatRange(cut.StartSeconds, cut.EndSeconds);
            var adjusted = Math.Abs(cut.StartSeconds - range.Start.Time) > ClipRangePlanner.BoundaryTolerance ||
                range.End.HasValue != cut.EndSeconds.HasValue ||
                Math.Abs((cut.EndSeconds - range.End?.Time) ?? 0) > ClipRangePlanner.BoundaryTolerance;
            if (adjusted)
                actual = string.Format(Strings.String_Joiner_CutAdjustment, FormatRange(range.Start.Time, range.End?.Time), actual);
            var line = string.Format(Strings.String_Joiner_ActualRange, cut.EntryIndex + 1, cut.RangeIndex + 1, actual);
            all.Add(line);
            if (adjusted)
                changed.Add(line);
        }
        return (all.ToArray(), changed.ToArray());
    }

    public static string FormatNotice(JoinerExportNotice notice) => notice switch
    {
        JoinerVideoBoundaryNotice video => string.Format(Strings.String_Joiner_Notice_VideoBoundary,
            Path.GetFileName(video.SourcePath)),
        JoinerTransportBoundaryNotice boundary => string.Format(Strings.String_Joiner_Notice_TransportBoundary,
            Path.GetFileName(boundary.SourcePath), CommonUtil.FormatSeconds(boundary.StartSeconds),
            CommonUtil.FormatSeconds(boundary.EndSeconds), boundary.VideoPid),
        JoinerVideoSeamVerifiedNotice seam => string.Format(Strings.String_Joiner_Notice_SeamVerified, CodecNames.Get(seam.Codec),
            Path.GetFileName(seam.PreviousSourcePath), CommonUtil.FormatSeconds(seam.PreviousEndSeconds),
            Path.GetFileName(seam.SourcePath), CommonUtil.FormatSeconds(seam.StartSeconds)),
        JoinerVideoPatchNotice patch => string.Format(Strings.String_Joiner_Notice_VideoPatch,
            patch.EntryIndex + 1, patch.RangeIndex + 1, Path.GetFileName(patch.SourcePath),
            CommonUtil.FormatSeconds(patch.DurationSeconds), VideoProfile(patch.SourceCodec, patch.SourceProfile),
            VideoProfile(patch.TargetCodec, patch.TargetProfile),
            patch.Width, patch.Height, patch.FieldOrder == AVFieldOrder.AV_FIELD_PROGRESSIVE ? "p" : "i", patch.FrameRate),
        JoinerAudioPatchNotice audio => string.Format(Strings.String_Joiner_Notice_AudioPatch,
            audio.EntryIndex + 1, audio.RangeIndex + 1, Path.GetFileName(audio.SourcePath), audio.InputTrackIndex,
            audio.Target.Slot + 1, CommonUtil.FormatSeconds(audio.Duration90k / 90000.0), CodecNames.Get(audio.Source.Codec),
            audio.Source.Rate, audio.Source.Layout, CodecNames.Get(audio.Target.Format.Codec), audio.Target.Format.Rate,
            audio.Target.Format.Layout) + (audio.Source.Mask == audio.Target.Format.Mask ? "" : Strings.String_Joiner_Notice_ChannelMap),
        _ => throw new ArgumentOutOfRangeException(nameof(notice))
    };

    private static string VideoProfile(AVCodecID codec, string? profile) =>
        string.IsNullOrEmpty(profile) ? CodecNames.Get(codec) : $"{CodecNames.Get(codec)} {profile}";

    public static string FormatError(Exception exception)
    {
        if (DiskSpaceUtil.IsDiskFull(exception))
            return Strings.String_Export_DiskFull;
        if (JoinerExportFailure.From(exception) is { } failure)
            return FormatExportFailure(failure, exception);
        if (TsJoinFailure.From(exception) is { } transport)
            return FormatTransportFailure(transport, exception);
        if (TsPacketLayoutErrors.TryGet(exception, out var layout))
            return TsPacketLayoutExtensions.Describe(layout.Support, layout.PacketSize);

        return exception switch
        {
            MediaOutputConflictException { SameAsSource: true } => Strings.String_MergeClips_OutputMatchesSource,
            MediaOutputConflictException conflict => string.Format(Strings.String_TsServiceFilter_Error_OutputExists, conflict.Path),
            OutputDirectoryNotFoundException directory => WithPath(directory.OutputDirectory, Strings.String_Joiner_Error_DirectoryMissing),
            FileNotFoundException file => WithPath(file.FileName, Strings.String_Joiner_Error_FileMissing),
            DirectoryNotFoundException => Strings.String_Joiner_Error_DirectoryMissing,
            UnauthorizedAccessException => Log(exception, Strings.String_Joiner_Error_AccessDenied),
            InvalidDataException => Log(exception, Strings.String_Joiner_Error_InvalidSource),
            IOException => Log(exception, Strings.String_Joiner_Error_FileAccess),
            FrameAccurateExportException frame => Log(frame, FormatFrameAccurateError(frame)),
            RemuxExportException remux => Log(remux, FormatRemuxError(remux)),
            SourceTimestampException or SourceConfigurationException => ExportErrorText.Format(exception),
            TsClipMergeException merge => FormatMergeError(merge),
            MediaReadTimeoutException => Strings.String_MediaReadTimeout,
            IncompleteMatroskaSeekException => Strings.String_Matroska_SeekFailed,
            ScrambledTsException => Strings.String_ScrambledTs,
            NoVideoStreamException => Strings.String_NoVideoStream,
            VideoDecoderUnavailableException decoder => string.Format(Strings.String_VideoDecoderUnavailable, decoder.CodecName),
            TooManyDecodeFailuresException => Log(exception, Strings.String_Joiner_Error_InvalidSource),
            OperationCanceledException => Strings.String_Joiner_Cancelled,
            _ => Log(exception, Strings.String_Joiner_Error_Failed)
        };
    }

    internal static string FormatFrameAccurateSupport(FrameAccurateSupport support) => support switch
    {
        FrameAccurateSupport.Codec => Strings.String_CutMode_Reason_Codec,
        FrameAccurateSupport.Interlaced => Strings.String_CutMode_Reason_Interlaced,
        FrameAccurateSupport.PixelFormat => Strings.String_CutMode_Reason_PixelFormat,
        FrameAccurateSupport.DolbyVision => Strings.String_CutMode_Reason_DolbyVision,
        FrameAccurateSupport.DolbyVisionContainer => Strings.String_CutMode_Reason_DolbyVisionContainer,
        FrameAccurateSupport.DynamicHdr => Strings.String_CutMode_Reason_DynamicHdr,
        FrameAccurateSupport.Pulldown => Strings.String_CutMode_Reason_Pulldown,
        FrameAccurateSupport.MultipleVideo => Strings.String_CutMode_Reason_MultipleVideo,
        FrameAccurateSupport.Encoder => Strings.String_CutMode_Reason_Encoder,
        FrameAccurateSupport.GradualRefresh => Strings.String_CutMode_Reason_GradualRefresh,
        _ => Strings.String_CutMode_Reason_Container
    };

    private static string FormatExportFailure(JoinerExportFailure failure, Exception exception)
    {
        var args = failure.Arguments;
        var message = failure.Code switch
        {
            JoinerExportError.OutputChanged => Strings.String_Joiner_Error_OutputChanged,
            JoinerExportError.OutputIdentity => Strings.String_Joiner_Error_OutputIdentity,
            JoinerExportError.SourceChanged => Strings.String_Joiner_Error_JoinSourceChanged,
            JoinerExportError.PlanChanged => Strings.String_Joiner_Error_PlanChanged,
            JoinerExportError.TranscodeRequired => Strings.String_Joiner_Error_TranscodeRequired,
            JoinerExportError.RangeCount => string.Format(Strings.String_Joiner_Error_RangeCount, args),
            JoinerExportError.UnsupportedContainer => Strings.String_Joiner_Error_UnsupportedContainer,
            JoinerExportError.EmptyRange => Strings.String_Joiner_Error_EmptyRange,
            JoinerExportError.AudioPatchTooShort => string.Format(Strings.String_Joiner_Error_AudioPatchTooShort, args),
            JoinerExportError.InvalidRange => Strings.String_MergeClips_InvalidRange,
            JoinerExportError.InputContainer => Strings.String_Joiner_Error_InputContainer,
            JoinerExportError.MixedContainers => Strings.String_Joiner_Error_MixedContainers,
            JoinerExportError.VideoUnavailable => Strings.String_Joiner_Error_VideoUnavailable,
            JoinerExportError.ProgramUnavailable => Strings.String_Joiner_Error_ProgramUnavailable,
            JoinerExportError.TrackUnavailable => string.Format(Strings.String_Joiner_Error_TrackUnavailable,
                string.Join(", ", ((int[])args[0]!).Select(index => $"#{index}"))),
            JoinerExportError.TrackCount => Strings.String_Joiner_Error_TrackCount,
            JoinerExportError.TrackMatch => string.Format(Strings.String_Joiner_Error_TrackMatch, args),
            JoinerExportError.HdrMismatch => Strings.String_Joiner_Error_HdrMismatch,
            JoinerExportError.NoSafeConversion => string.Format(Strings.String_Joiner_Error_NoSafeConversion,
                args[0], FormatMismatch((RemuxStreamMismatch)args[1]!)),
            JoinerExportError.DecoderUnavailable => string.Format(Strings.String_Joiner_Error_DecoderUnavailable,
                args[0], args[1] is AVCodecID codec ? CodecNames.Get(codec) : "—"),
            JoinerExportError.FrameUnavailable => Strings.String_FrameAccurate_Error_FrameNotFound,
            JoinerExportError.NoSafeKeyframe => Strings.String_Joiner_Error_NoSafeKeyframe,
            JoinerExportError.IncompleteGop => Strings.String_Joiner_Error_IncompleteGop,
            JoinerExportError.FinalFrameDuration => Strings.String_Joiner_Error_FinalFrameDuration,
            JoinerExportError.TransportConfiguration => Strings.String_Joiner_Error_TransportConfiguration,
            JoinerExportError.UnsafeAvs2Splice => Strings.String_Joiner_Error_UnsafeAvs2Splice,
            JoinerExportError.VideoVerificationUnavailable => Strings.String_Joiner_Error_VideoVerificationUnavailable,
            JoinerExportError.VideoVerificationMismatch => Strings.String_Joiner_Error_VideoVerificationMismatch,
            JoinerExportError.TransportTimestamps => Strings.String_Joiner_Error_TransportTimestamps,
            JoinerExportError.InvalidSource => Strings.String_Joiner_Error_InvalidSource,
            _ => null
        };
        return Log(exception, WithPath(failure.Path, message ?? Strings.String_Joiner_Error_Failed));
    }

    private static string FormatTransportFailure(TsJoinFailure failure, Exception exception)
    {
        var message = failure.Code switch
        {
            TsJoinError.NoPcr => Strings.String_Joiner_Error_Ts_NoPcr,
            TsJoinError.InvalidSelection => Strings.String_Joiner_Error_Ts_InvalidSelection,
            TsJoinError.InvalidFrameDuration => Strings.String_Joiner_Error_FinalFrameDuration,
            TsJoinError.MissingProgramTables => Strings.String_Joiner_Error_Ts_MissingProgramTables,
            TsJoinError.ScrambledOrUnselectedPcr => Strings.String_Joiner_Error_Ts_ScrambledOrUnselectedPcr,
            TsJoinError.VideoTimestamps => Strings.String_Joiner_Error_Ts_VideoTimestamps,
            TsJoinError.TimestampEpoch => Strings.String_Joiner_Error_Ts_TimestampEpoch,
            TsJoinError.TracksOutsideProgram => Strings.String_Joiner_Error_Ts_TracksOutsideProgram,
            TsJoinError.ProgramLayout => Strings.String_Joiner_Error_Ts_ProgramLayout,
            TsJoinError.TrackMapping => Strings.String_Joiner_Error_Ts_TrackMapping,
            TsJoinError.PcrPid => Strings.String_Joiner_Error_Ts_PcrPid,
            TsJoinError.PcrTrack => Strings.String_Joiner_Error_Ts_PcrTrack,
            TsJoinError.DedicatedPcr => Strings.String_Joiner_Error_Ts_DedicatedPcr,
            TsJoinError.TrackSlot => string.Format(Strings.String_Joiner_Error_Ts_TrackSlot, failure.TrackNumber),
            TsJoinError.TrackNotUnique => Strings.String_Joiner_Error_Ts_TrackNotUnique,
            TsJoinError.ProgramChanged => Strings.String_Joiner_Error_Ts_ProgramChanged,
            TsJoinError.PcrEpoch => Strings.String_Joiner_Error_Ts_PcrEpoch,
            TsJoinError.PcrGap => Strings.String_Joiner_Error_Ts_PcrGap,
            TsJoinError.PcrPhase => Strings.String_Joiner_Error_Ts_PcrPhase,
            TsJoinError.PcrReset => Strings.String_Joiner_Error_Ts_PcrReset,
            TsJoinError.PcrInterval => Strings.String_Joiner_Error_Ts_PcrInterval,
            TsJoinError.LatePes => Strings.String_Joiner_Error_Ts_LatePes,
            TsJoinError.PcrDiscontinuity => Strings.String_Joiner_Error_Ts_PcrDiscontinuity,
            TsJoinError.DtsUnknown => Strings.String_Joiner_Error_Ts_DtsUnknown,
            TsJoinError.DtsPassed => Strings.String_Joiner_Error_Ts_DtsPassed,
            TsJoinError.MissingPcrSample => Strings.String_Joiner_Error_Ts_MissingPcrSample,
            TsJoinError.LeadingPes => Strings.String_Joiner_Error_Ts_LeadingPes,
            TsJoinError.TailPesLength => string.Format(Strings.String_Joiner_Error_Ts_TailPesLength, PesName(failure.Audio)),
            TsJoinError.TailPesTrim => string.Format(Strings.String_Joiner_Error_Ts_TailPesTrim, PesName(failure.Audio)),
            TsJoinError.DolbyBoundary => Strings.String_Joiner_Error_Ts_DolbyBoundary,
            TsJoinError.AudioWindow => Strings.String_Joiner_Error_Ts_AudioWindow,
            TsJoinError.AudioInterleave => Strings.String_Joiner_Error_Ts_AudioInterleave,
            TsJoinError.NativeVideoEpoch => Strings.String_Joiner_Error_Ts_NativeVideoEpoch,
            TsJoinError.NativePackets => Strings.String_Joiner_Error_Ts_NativePackets,
            TsJoinError.IncompletePacket => Strings.String_Joiner_Error_Ts_IncompletePacket,
            _ => Log(exception, Strings.String_Joiner_Error_Failed)
        };
        if (failure.Pid is { } pid)
            message = string.Format(Strings.String_Joiner_Error_Ts_WithPid, pid, message);
        return WithPath(failure.SourcePath, message);
    }

    private static string FormatFrameAccurateError(FrameAccurateExportException exception) => exception.Code switch
    {
        FrameAccurateExportError.SameFile => Strings.String_MergeClips_OutputMatchesSource,
        FrameAccurateExportError.Unsupported => string.Format(Strings.String_FrameAccurate_Error_Unsupported,
            FormatFrameAccurateSupport(exception.Support)),
        FrameAccurateExportError.UnsupportedTrack => Strings.String_RemuxExport_Error_Track,
        FrameAccurateExportError.FrameNotFound => Strings.String_FrameAccurate_Error_FrameNotFound,
        FrameAccurateExportError.NoRandomAccessPoint => Strings.String_FrameAccurate_Error_NoRandomAccessPoint,
        FrameAccurateExportError.ReencodeTooLong => string.Format(Strings.String_FrameAccurate_Error_TooLong,
            FrameAccurateExportService.MaxReencodeSeconds),
        FrameAccurateExportError.IncompatibleStream => Strings.String_FrameAccurate_Error_Incompatible,
        FrameAccurateExportError.TimestampNormalizationRequired => Strings.String_Joiner_Error_TransportTimestamps,
        FrameAccurateExportError.AudioRebuildWithDtsCorrection => Strings.String_FrameAccurate_Error_AudioRebuildWithDtsCorrection,
        FrameAccurateExportError.AudioRebuildRequiresNativeTs => Strings.String_FrameAccurate_Error_AudioRebuildRequiresNativeTs,
        FrameAccurateExportError.NonMonotonicTimestamp => Strings.String_RemuxExport_Error_Timestamp,
        FrameAccurateExportError.SourceChanged => Strings.String_MergeClips_SourceChanged,
        FrameAccurateExportError.EncodeFailed => Strings.String_FrameAccurate_Error_Encode,
        _ => Strings.String_FrameAccurate_Error_Invalid
    };

    private static string FormatRemuxError(RemuxExportException exception)
    {
        var message = exception.Code switch
        {
            RemuxExportError.InvalidRequest => Strings.String_FrameAccurate_Error_Invalid,
            RemuxExportError.SameFile => Strings.String_MergeClips_OutputMatchesSource,
            RemuxExportError.UnsupportedContainer => Strings.String_RemuxExport_Error_Container,
            RemuxExportError.UnsupportedTrack => Strings.String_RemuxExport_Error_Track,
            RemuxExportError.IncompatibleStreams => Strings.String_RemuxExport_Error_Compatibility,
            RemuxExportError.InvalidBoundary => Strings.String_RemuxExport_Error_Boundary,
            RemuxExportError.UnsafeGop => Strings.String_RemuxExport_Error_Gop,
            RemuxExportError.UnsafeDiscBoundary => Strings.String_Disc_ExportBoundary,
            RemuxExportError.MissingTimestamp or RemuxExportError.NonMonotonicTimestamp => Strings.String_RemuxExport_Error_Timestamp,
            RemuxExportError.SourceChanged => Strings.String_MergeClips_SourceChanged,
            RemuxExportError.NoPackets => Strings.String_Joiner_Error_NoPackets,
            _ => Strings.String_Joiner_Error_Failed
        };
        if (exception.UsableStarts.Count > 0)
            message += "\n" + string.Format(Strings.String_RemuxExport_Error_GopNearby,
                string.Join(" / ", exception.UsableStarts.Select(seconds => CommonUtil.FormatSeconds(seconds))));
        return message;
    }

    private static string FormatMergeError(TsClipMergeException exception) => exception.Code switch
    {
        TsClipMergeErrorCode.OutputMatchesSource => Strings.String_MergeClips_OutputMatchesSource,
        TsClipMergeErrorCode.SourceChanged => Strings.String_MergeClips_SourceChanged,
        TsClipMergeErrorCode.NoSync => Strings.String_MergeClips_NoSync,
        TsClipMergeErrorCode.InvalidRange => Strings.String_MergeClips_InvalidRange,
        TsClipMergeErrorCode.ProgramTablesUnavailable => Strings.String_Joiner_Error_Ts_MissingProgramTables,
        TsClipMergeErrorCode.AudioDelayTracksUnavailable => Strings.String_MergeClips_AudioDelayTracksUnavailable,
        _ => Log(exception, Strings.String_Joiner_Error_Failed)
    };

    private static string FormatMismatch(RemuxStreamMismatch reason) => reason switch
    {
        RemuxStreamMismatch.Codec codec => string.Format(Strings.String_Joiner_Reason_Codec,
            CodecNames.Get(codec.First), CodecNames.Get(codec.Other)),
        RemuxStreamMismatch.Dimensions size => string.Format(Strings.String_Joiner_Reason_Dimensions,
            size.FirstWidth, size.FirstHeight, size.OtherWidth, size.OtherHeight),
        RemuxStreamMismatch.SampleAspect aspect => string.Format(Strings.String_Joiner_Reason_SampleAspect,
            aspect.FirstNumerator, aspect.FirstDenominator, aspect.OtherNumerator, aspect.OtherDenominator),
        RemuxStreamMismatch.AudioFormat format => string.Format(Strings.String_Joiner_Reason_AudioFormat,
            format.FirstRate, format.FirstChannels, format.OtherRate, format.OtherChannels),
        RemuxStreamMismatch.CodecParameters => Strings.String_Joiner_Reason_CodecParameters,
        RemuxStreamMismatch.Cover => Strings.String_Joiner_Reason_Cover,
        RemuxStreamMismatch.Metadata => Strings.String_Joiner_Reason_Metadata,
        RemuxStreamMismatch.CodecSideData => Strings.String_Joiner_Reason_CodecSideData,
        RemuxStreamMismatch.ContainerCodec target => string.Format(Strings.String_Joiner_Reason_ContainerCodec,
            target.CodecName, target.Container.ToUpperInvariant()),
        _ => throw new ArgumentOutOfRangeException(nameof(reason))
    };

    private static string PesName(bool audio) => audio ? Strings.String_Joiner_Pes_Audio : Strings.String_Joiner_Pes_Other;

    private static string WithPath(string? path, string message) =>
        string.IsNullOrEmpty(path) ? message : string.Format(Strings.String_Joiner_Error_WithPath, path, message);

    private static string Log(Exception exception, string localizedMessage)
    {
        Console.Error.WriteLine($"Joiner: {exception}");
        return localizedMessage;
    }
}
