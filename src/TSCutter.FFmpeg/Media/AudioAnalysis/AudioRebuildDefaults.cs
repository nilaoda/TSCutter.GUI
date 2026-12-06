using System.Linq;

namespace TSCutter.FFmpeg.Media;

/// <summary>杜比 E 转码与多轨合并的默认输出：每个来源一路保持原声道布局的 AC3，语言取来源音轨的语言。</summary>
internal static class AudioRebuildDefaults
{
    /// <summary>某个来源的默认输出：保持原声道布局，码率取该编码与声道数的默认值。</summary>
    public static AudioOutput Output(int sourceChannels, string? language, AudioOutputCodec codec = AudioOutputCodec.Ac3) => new()
    {
        Codec = codec, Layout = AudioOutputLayout.Original,
        BitrateKbps = AudioOutputCodecInfo.DefaultBitrate(codec,
            AudioOutputCodecInfo.OutputChannels(codec, AudioOutputLayout.Original, sourceChannels)),
        Language = AudioOutputCodecInfo.NormalizeLanguage(language)
    };

    /// <summary>一条杜比 E 轨：每个声道组一路默认输出；<paramref name="transcode"/> 为假时不处理（原样保留）。</summary>
    public static DolbyETrackSettings DolbyE(DolbyETrackInfo info, bool transcode = false) => new()
    {
        Pid = info.Pid, ProgramConfig = info.Header.ProgramConfig, Transcode = transcode,
        Outputs = info.Programs.Select(program =>
            Output(program.ChannelCount, info.Language).CopyTo(new DolbyEOutput { Program = program.Number })).ToList()
    };

    /// <summary>合并后的 5.1 音轨的默认输出：一路 5.1 的 AC3，语言取前置来源音轨的语言。</summary>
    public static AudioOutput ChannelMerge(string? language) => Output(6, language);
}
