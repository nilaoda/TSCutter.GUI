using System;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Services.Discs;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Preview;

/// <summary>预览打开、定位与解码失败时显示的文字。</summary>
internal static class PreviewFailureText
{
    /// <param name="isJoinerEntry">正在编辑合并队列条目，使用拼接的错误说明。</param>
    public static string FormatDecode(Exception exception, bool isJoinerEntry) => isJoinerEntry ? JoinerText.FormatError(exception) : exception switch
    {
        IncompleteMatroskaSeekException => LocalizationManager.Instance.String_Matroska_SeekFailed,
        MediaReadTimeoutException => LocalizationManager.Instance.String_MediaReadTimeout,
        _ => exception.Message
    };

    public static string DecodeTitle(Exception exception) => exception is IncompleteMatroskaSeekException
        ? LocalizationManager.Instance.String_Preview_SeekFailedTitle : LocalizationManager.Instance.String_FailedToDecode;

    /// <summary>打开视频或切换轨道失败的说明。</summary>
    public static string FormatOpen(Exception exception) => exception switch
    {
        NotSupportedException => exception.Message,
        MediaReadTimeoutException => LocalizationManager.Instance.String_MediaReadTimeout,
        IncompleteMatroskaSeekException => LocalizationManager.Instance.String_Matroska_SeekFailed,
        ScrambledTsException => LocalizationManager.Instance.String_ScrambledTs,
        NoVideoStreamException => LocalizationManager.Instance.String_NoVideoStream,
        VideoDecoderUnavailableException decoder => string.Format(
            LocalizationManager.Instance.String_VideoDecoderUnavailable, decoder.CodecName),
        DiscScanException => DiscScanService.DescribeFailure(exception),
        DiscOpenException open => string.Format(
            LocalizationManager.Instance.String_Disc_OpenFailed, open.Message),
        _ => FFmpegNativeBootstrapper.BuildLoadFailureMessage(exception)
    };
}
