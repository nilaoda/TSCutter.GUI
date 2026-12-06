namespace TSCutter.FFmpeg.Media;

/// <summary>打开音轨的解码器：依次尝试运行库中该编码的各个解码器，取第一个能打开的。</summary>
internal static class AudioDecoder
{
    /// <summary>返回已打开的解码器；运行库中没有能打开该音轨的解码器时返回 null。</summary>
    public static CodecContext? TryOpen(MediaStream stream)
    {
        if (stream.Codecpar is not { } parameters)
            return null;
        foreach (var codec in Codec.FindDecoders(parameters.CodecId))
        {
            CodecContext? candidate = null;
            try
            {
                candidate = new CodecContext(codec);
                candidate.FillParameters(parameters);
                candidate.PacketTimeBase = stream.TimeBase;
                candidate.Open();
                return candidate;
            }
            catch
            {
                candidate?.Dispose();
            }
        }
        return null;
    }
}
