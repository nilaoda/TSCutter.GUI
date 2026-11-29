using System;

namespace TSCutter.GUI.Models.Preview;

public class TooManyDecodeFailuresException(string message) : Exception(message);

public sealed class NoVideoStreamException()
    : Exception("The input file does not contain a video stream.");

public sealed class VideoDecoderUnavailableException(string codecName)
    : Exception($"No usable video decoder is available for {codecName}.")
{
    public string CodecName { get; } = codecName.Replace("AV_CODEC_ID_", string.Empty, StringComparison.Ordinal);
}

public sealed class ScrambledTsException()
    : Exception("The input contains scrambled TS payload. Decrypt it before opening it for video preview.");

public sealed class MediaReadTimeoutException()
    : TimeoutException("Reading the video timed out. Try seeking to another position or check whether the file is encrypted or damaged.");

public sealed class IncompleteMatroskaSeekException(Exception innerException)
    : Exception("Unable to seek in the incomplete MKV file. Its duration or seek index may be invalid.", innerException);
