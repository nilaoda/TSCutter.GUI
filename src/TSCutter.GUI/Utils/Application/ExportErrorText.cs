using System;
using System.Linq;
using TSCutter.FFmpeg.Editing.Export;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Utils.Files;
using TSCutter.GUI.ViewModels.Media;

namespace TSCutter.GUI.Utils.Application;

/// <summary>导出失败原因的本地化说明。</summary>
internal static class ExportErrorText
{
    public static string Format(Exception exception)
    {
        var strings = LocalizationManager.Instance;
        if (DiskSpaceUtil.IsDiskFull(exception))
            return strings.String_Export_DiskFull;
        if (exception is RemuxExportException remuxException)
            return Format(remuxException);
        if (exception is FrameAccurateExportException frameAccurateException)
            return Format(frameAccurateException);
        if (exception is SourceTimestampException timestamps)
            return string.Format(strings.String_FlvTimestampRestart, CommonUtil.FormatSeconds(timestamps.Seconds));
        if (exception is SourceConfigurationException change)
            return string.Format(strings.String_FlvConfigurationChange, CommonUtil.FormatSeconds(change.Seconds));
        if (exception is MediaMuxException { Code: MediaMuxError.InvalidRequest })
            return strings.String_RemuxExport_Error_Container;
        if (exception is MediaMuxException or MediaMuxFailureException)
            return MediaMuxWindowViewModel.FormatError(exception);
        if (exception is TranscodeException transcodeException)
            return Format(transcodeException);
        if (exception is TranscodeOutputFolderException output)
            return output.InnerException is { } writeError
                ? string.Format(strings.String_Transcoder_Error_OutputFolderNotWritable, output.Folder) + "\n\n" + writeError.Message
                : string.Format(strings.String_Transcoder_Error_OutputFolder, output.Folder);
        if (exception is ClipExportPlanException { Code: ClipExportPlanError.PcmContainer } pcm)
            return string.Format(strings.String_TsTracks_PcmContainer,
                pcm.Arguments[2].ToString()!.ToUpperInvariant());
        if (exception is TsFilterException filterException)
        {
            var format = filterException.Code switch
            {
                TsFilterErrorCode.SameFile => strings.String_TsFilter_Error_SameFile,
                TsFilterErrorCode.SyncLost => strings.String_TsFilter_Error_SyncLost,
                TsFilterErrorCode.PatTooLarge => strings.String_TsFilter_Error_PatTooLarge,
                TsFilterErrorCode.PmtTooLarge => strings.String_TsFilter_Error_PmtTooLarge,
                TsFilterErrorCode.SdtTooLarge => strings.String_TsServiceFilter_Error_SdtTooLarge,
                TsFilterErrorCode.MissingProgram => strings.String_TsServiceFilter_Error_MissingProgram,
                _ => null
            };
            return format is null ? filterException.Message : string.Format(format, filterException.Arguments);
        }
        if (exception is not TsClipMergeException mergeException)
            return exception.Message;
        return mergeException.Code switch
        {
            TsClipMergeErrorCode.OutputMatchesSource =>
                strings.String_MergeClips_OutputMatchesSource,
            TsClipMergeErrorCode.ProgramTablesUnavailable =>
                strings.String_TsExport_TablesUnavailable,
            TsClipMergeErrorCode.NoSync =>
                strings.String_MergeClips_NoSync,
            TsClipMergeErrorCode.InvalidRange =>
                strings.String_MergeClips_InvalidRange,
            TsClipMergeErrorCode.AudioDelayTracksUnavailable =>
                strings.String_MergeClips_AudioDelayTracksUnavailable,
            _ => strings.String_MergeClips_SourceChanged
        };
    }

    public static string Format(TranscodeException exception)
    {
        var strings = LocalizationManager.Instance;
        var message = exception.Code switch
        {
            TranscodeError.DecoderUnavailable => strings.String_Transcoder_Error_Decoder,
            TranscodeError.EncoderUnavailable => strings.String_Transcoder_Error_Encoder,
            TranscodeError.NoPicture => strings.String_Transcoder_Error_NoPicture,
            TranscodeError.HdrRequiresTenBit => strings.String_Transcoder_Problem_HdrWithH264,
            TranscodeError.DolbyVisionBaseLayerIncompatible => strings.String_Transcoder_Problem_DolbyVision,
            TranscodeError.RangeNotFound => strings.String_Transcoder_Error_RangeNotFound,
            TranscodeError.HardwareEncoderFailed => strings.String_Transcoder_Error_HardwareEncoder,
            _ => strings.String_Transcoder_Error_Encode
        };
        return string.IsNullOrWhiteSpace(exception.Message) ? message : message + "\n\n" + exception.Message;
    }

    public static string Format(RemuxExportException exception)
    {
        var strings = LocalizationManager.Instance;
        var message = exception.Code switch
        {
            RemuxExportError.SameFile => strings.String_MergeClips_OutputMatchesSource,
            RemuxExportError.UnsupportedContainer => strings.String_RemuxExport_Error_Container,
            RemuxExportError.UnsupportedTrack => strings.String_RemuxExport_Error_Track,
            RemuxExportError.IncompatibleStreams => strings.String_RemuxExport_Error_Compatibility,
            RemuxExportError.InvalidBoundary => strings.String_RemuxExport_Error_Boundary,
            RemuxExportError.UnsafeGop => strings.String_RemuxExport_Error_Gop,
            RemuxExportError.UnsafeDiscBoundary => strings.String_Disc_ExportBoundary,
            RemuxExportError.SourceChanged => strings.String_MergeClips_SourceChanged,
            _ => strings.String_RemuxExport_Error_Timestamp
        };
        if (exception.UsableStarts.Count > 0)
            message += "\n" + string.Format(strings.String_RemuxExport_Error_GopNearby,
                string.Join(" / ", exception.UsableStarts.Select(seconds => CommonUtil.FormatSeconds(seconds))));
        return string.IsNullOrWhiteSpace(exception.Message) ? message : message + "\n\n" + exception.Message;
    }

    public static string Format(FrameAccurateExportException exception)
    {
        var strings = LocalizationManager.Instance;
        var message = exception.Code switch
        {
            FrameAccurateExportError.SameFile => strings.String_MergeClips_OutputMatchesSource,
            FrameAccurateExportError.Unsupported => string.Format(strings.String_FrameAccurate_Error_Unsupported,
                Format(exception.Support)),
            FrameAccurateExportError.UnsupportedTrack => strings.String_RemuxExport_Error_Track,
            FrameAccurateExportError.FrameNotFound => strings.String_FrameAccurate_Error_FrameNotFound,
            FrameAccurateExportError.NoRandomAccessPoint => strings.String_FrameAccurate_Error_NoRandomAccessPoint,
            FrameAccurateExportError.ReencodeTooLong => string.Format(strings.String_FrameAccurate_Error_TooLong,
                FrameAccurateExportService.MaxReencodeSeconds),
            FrameAccurateExportError.IncompatibleStream => strings.String_FrameAccurate_Error_Incompatible,
            FrameAccurateExportError.TimestampNormalizationRequired => strings.String_FrameAccurate_Timestamps_Warning,
            FrameAccurateExportError.AudioRebuildWithDtsCorrection => strings.String_FrameAccurate_Error_AudioRebuildWithDtsCorrection,
            FrameAccurateExportError.AudioRebuildRequiresNativeTs => strings.String_FrameAccurate_Error_AudioRebuildRequiresNativeTs,
            FrameAccurateExportError.NonMonotonicTimestamp => strings.String_RemuxExport_Error_Timestamp,
            FrameAccurateExportError.SourceChanged => strings.String_MergeClips_SourceChanged,
            FrameAccurateExportError.EncodeFailed => strings.String_FrameAccurate_Error_Encode,
            _ => strings.String_FrameAccurate_Error_Invalid
        };
        return string.IsNullOrWhiteSpace(exception.Detail) ? message : message + "\n\n" + exception.Detail;
    }

    public static string Format(FrameAccurateSupport support)
    {
        var strings = LocalizationManager.Instance;
        return support switch
        {
            FrameAccurateSupport.Codec => strings.String_CutMode_Reason_Codec,
            FrameAccurateSupport.Interlaced => strings.String_CutMode_Reason_Interlaced,
            FrameAccurateSupport.PixelFormat => strings.String_CutMode_Reason_PixelFormat,
            FrameAccurateSupport.DolbyVision => strings.String_CutMode_Reason_DolbyVision,
            FrameAccurateSupport.DolbyVisionContainer => strings.String_CutMode_Reason_DolbyVisionContainer,
            FrameAccurateSupport.DynamicHdr => strings.String_CutMode_Reason_DynamicHdr,
            FrameAccurateSupport.Pulldown => strings.String_CutMode_Reason_Pulldown,
            FrameAccurateSupport.MultipleVideo => strings.String_CutMode_Reason_MultipleVideo,
            FrameAccurateSupport.Encoder => strings.String_CutMode_Reason_Encoder,
            FrameAccurateSupport.GradualRefresh => strings.String_CutMode_Reason_GradualRefresh,
            _ => strings.String_CutMode_Reason_Container
        };
    }
}
