using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TSCutter.Core.Media;

namespace TSCutter.CLI;

/// <summary>按来源声道数检查一路输出时发现的问题。</summary>
internal enum AudioOutputProblem
{
    /// <summary>该编码与来源声道数下没有这种声道布局。</summary>
    LayoutUnavailable,
    /// <summary>无损编码（FLAC、PCM）不接受码率。</summary>
    LosslessBitrate,
    /// <summary>码率不在该编码与输出声道数的可选码率中。</summary>
    BitrateUnavailable
}

/// <summary>
/// --dolby-e-output 与 --merge-output 的一路输出：编码，以及可选的声道布局、码率（kbps）与语言，写作“编码[,布局][,码率][,语言]”。
/// 编码之后的各项按形式区分、顺序不限：布局是 original、stereo 或 mono，码率是正整数，语言是三个 ASCII 字母。
/// 省略的布局保持原声道布局，省略的码率取该编码与输出声道数的默认值，省略的语言取来源音轨的语言，与桌面端新增输出行的默认值相同。
/// </summary>
internal sealed record AudioOutputSpec(AudioOutputCodec Codec, AudioOutputLayout? Layout, int? BitrateKbps, string? Language)
{
    private static readonly Dictionary<string, AudioOutputCodec> CodecNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ac3"] = AudioOutputCodec.Ac3,
        ["eac3"] = AudioOutputCodec.Eac3,
        ["aac"] = AudioOutputCodec.Aac,
        ["flac"] = AudioOutputCodec.Flac,
        ["pcm"] = AudioOutputCodec.Pcm
    };

    private static readonly Dictionary<string, AudioOutputLayout> LayoutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["original"] = AudioOutputLayout.Original,
        ["stereo"] = AudioOutputLayout.Stereo,
        ["mono"] = AudioOutputLayout.Mono
    };

    public static bool TryParse(string value, out AudioOutputSpec? spec)
    {
        spec = null;
        var parts = value.Split(',');
        if (!CodecNames.TryGetValue(parts[0].Trim(), out var codec))
            return false;
        AudioOutputLayout? layout = null;
        int? bitrate = null;
        string? language = null;
        foreach (var raw in parts.Skip(1))
        {
            var part = raw.Trim();
            if (LayoutNames.TryGetValue(part, out var named) && layout is null)
                layout = named;
            else if (part.Length is > 0 and <= 4 && part.All(char.IsAsciiDigit) && bitrate is null &&
                     int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var kbps) && kbps > 0)
                bitrate = kbps;
            else if (part.Length == 3 && part.All(char.IsAsciiLetter) && language is null)
                language = part.ToLowerInvariant();
            else
                return false;
        }
        spec = new AudioOutputSpec(codec, layout, bitrate, language);
        return true;
    }

    /// <summary>
    /// 按来源声道数得到实际输出，检查规则与桌面端输出表格相同（<see cref="AudioOutputCodecInfo"/>）。
    /// <paramref name="sourceLanguage"/> 是来源音轨的语言，省略语言时使用。
    /// </summary>
    public AudioOutputProblem? Resolve(int sourceChannels, string? sourceLanguage, out AudioOutput output)
    {
        var layout = Layout ?? AudioOutputLayout.Original;
        var channels = AudioOutputCodecInfo.OutputChannels(Codec, layout, sourceChannels);
        output = new AudioOutput
        {
            Codec = Codec, Layout = layout,
            BitrateKbps = BitrateKbps ?? AudioOutputCodecInfo.DefaultBitrate(Codec, channels),
            Language = Language ?? AudioOutputCodecInfo.NormalizeLanguage(sourceLanguage)
        };
        if (!AudioOutputCodecInfo.Layouts(Codec, sourceChannels).Contains(layout))
            return AudioOutputProblem.LayoutUnavailable;
        if (AudioOutputCodecInfo.IsLossless(Codec))
            return BitrateKbps is null ? null : AudioOutputProblem.LosslessBitrate;
        return AudioOutputCodecInfo.Bitrates(Codec, channels).Contains(output.BitrateKbps)
            ? null : AudioOutputProblem.BitrateUnavailable;
    }

    /// <summary>与本语法相同的写法，用于结果摘要：无损编码不写码率，没有语言时不写语言。</summary>
    public static string Format(AudioOutput output) => string.Join(',', new[]
    {
        CodecName(output.Codec), LayoutName(output.Layout),
        AudioOutputCodecInfo.IsLossless(output.Codec) ? "" : output.BitrateKbps.ToString(CultureInfo.InvariantCulture),
        output.Language
    }.Where(part => part.Length > 0));

    public static string CodecName(AudioOutputCodec codec) => CodecNames.First(pair => pair.Value == codec).Key;

    public static string LayoutName(AudioOutputLayout layout) => LayoutNames.First(pair => pair.Value == layout).Key;
}

/// <summary>--dolby-e-output 的一项：杜比 E 轨的 PID、声道组（null 表示每个声道组各一路）与输出写法。</summary>
internal sealed record DolbyEOutputRequest(int Pid, int? Group, AudioOutputSpec Spec, string Text)
{
    /// <summary>解析“PID[:声道组]=输出”，声道组从 1 开始。</summary>
    public static bool TryParse(string value, out DolbyEOutputRequest? request)
    {
        request = null;
        var separator = value.IndexOf('=');
        if (separator < 1 || !AudioOutputSpec.TryParse(value[(separator + 1)..], out var spec))
            return false;
        var target = value[..separator];
        var colon = target.IndexOf(':');
        int? group = null;
        if (colon >= 0)
        {
            if (!int.TryParse(target[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number is < 1 or > 8)
                return false;
            group = number;
            target = target[..colon];
        }
        if (!CLICommands.TryParsePid(target, out var pid) || pid == 0)
            return false;
        request = new DolbyEOutputRequest(pid, group, spec!, value);
        return true;
    }
}

/// <summary>杜比 E 转码的请求：--dolby-e 与 --dolby-e-output 给出的轨道、自定义输出，以及 --dolby-e-keep 要保留原轨的轨道。</summary>
internal sealed record DolbyERequest(IReadOnlyList<int> Pids, IReadOnlyList<DolbyEOutputRequest> Outputs, IReadOnlyList<int> Keep)
{
    public static readonly DolbyERequest None = new([], [], []);

    /// <summary>要转码的轨道：--dolby-e 与 --dolby-e-output 中出现的 PID，按数值排序。</summary>
    public IReadOnlyList<int> TranscodedPids => Pids.Concat(Outputs.Select(output => output.Pid)).Distinct().Order().ToArray();
}
