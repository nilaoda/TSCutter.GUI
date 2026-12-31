using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.CLI;
using TSCutter.FFmpeg.Transcoding;
using TSCutter.GUI.Tests.FFmpeg;
using Xunit;
using static TSCutter.GUI.Tests.Transcoding.MediaMuxTranscodeTests;

namespace TSCutter.GUI.Tests.Transcoding;

/// <summary>
/// 在有显卡的电脑上收集校准画质档位所需的数据：从 TSCUTTER_ENCODER_SAMPLES 文件夹及其下一级中选出不同分辨率和动态范围的逐行视频，各取中间几秒，
/// 用软件编码的五个画质档位，以及显卡编码的五个档位和一组画质数值转码。来源片段、成品和 report.txt 写入 TSCUTTER_ENCODER_OUTPUT
/// 文件夹，画质由另外的工具评分。设置 TSCUTTER_ENCODER_FILTER 时只生成名称以它开头的成品，例如 1080-sdr-1_apple_hevc，便于分批测量。
/// </summary>
[Collection("Media file access")]
public sealed class HardwareEncoderMeasurementTests
{
    [NativeMediaFact(sampleVariable: "TSCUTTER_ENCODER_SAMPLES")]
    public async Task SamplesAreEncodedAtEveryQualityValue()
    {
        var output = Environment.GetEnvironmentVariable("TSCUTTER_ENCODER_OUTPUT");
        Assert.False(string.IsNullOrWhiteSpace(output), "TSCUTTER_ENCODER_OUTPUT");
        Directory.CreateDirectory(output);
        FFmpegNativeBootstrapper.Initialize();
        var supports = HardwareEncoderProbe.Run().ToArray();
        var report = Path.Combine(output, "report.txt");
        await File.WriteAllTextAsync(report, $"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}\n" +
            string.Concat(supports.Select(support => $"{support.Encoder} {support.Codec} {(support.TenBit ? 10 : 8)}-bit\n")) + "\n", Encoding.UTF8);
        Assert.NotEmpty(supports);

        var filter = Environment.GetEnvironmentVariable("TSCUTTER_ENCODER_FILTER") ?? "";
        var clips = await PrepareClipsAsync(Environment.GetEnvironmentVariable("TSCUTTER_ENCODER_SAMPLES")!, output, filter);
        Assert.NotEmpty(clips);
        // 显卡编码的各档以软件编码的同一档为准，来源相同时才能比较。
        var software = supports.Select(support => support with { Encoder = TranscodeVideoEncoder.Software }).Distinct();
        foreach (var (clip, hdr) in clips)
            foreach (var support in software.Concat(supports).Where(support => support.TenBit == hdr))
                foreach (var (name, settings) in Variants(support))
                {
                    var label = $"{Path.GetFileNameWithoutExtension(clip)}_{support.Encoder}_{support.Codec}_{name}".ToLowerInvariant();
                    if (label.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                        await File.AppendAllTextAsync(report, await EncodeAsync(clip, output, label, settings) + "\n");
                }
    }

    /// <summary>选出码率最高的几个文件：1080p SDR 两个，1080p HDR、4K SDR、4K HDR 各一个；各剪出中间几秒，以序号命名。</summary>
    private static async Task<List<(string Path, bool Hdr)>> PrepareClipsAsync(string folder, string output, string filter)
    {
        var sources = new List<(MediaMuxSource Source, bool Large, bool Hdr)>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true };
        foreach (var path in Directory.GetFiles(folder, "*", options).Where(path => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant())))
        {
            try
            {
                var source = await new MediaMuxService().ProbeAsync(path);
                if (source.Streams.FirstOrDefault(stream => stream.Video is not null)?.Video is
                    { IsInterlaced: false, DolbyVisionProfile: not 5 } video && source.Duration >= 10 && (!video.IsHdr || video.BitDepth > 8) &&
                    Math.Min(video.Width, video.Height) is >= 1080 and var height)
                    sources.Add((source, height > 1088, video.IsHdr));
            }
            catch (Exception)
            {
                // 文件夹中不能读取的文件不参与。
            }
        }
        var clips = new List<(string, bool)>();
        foreach (var kind in sources.GroupBy(item => (item.Large, item.Hdr)))
        {
            var number = 0;
            foreach (var (source, large, hdr) in kind.OrderByDescending(item => item.Source.Size / item.Source.Duration))
            {
                var name = $"{(large ? "2160" : "1080")}-{(hdr ? "hdr" : "sdr")}-{number + 1}";
                var clip = Path.Combine(output, name + ".mkv");
                var start = source.Duration / 2;
                if (await CommandLine.RunAsync(["cut", source.Path, "-o", clip, "--overwrite", "--range",
                        FormattableString.Invariant($"{start:0.0}:{start + (large ? 4 : 8):0.0}")], CancellationToken.None) != 0)
                    continue;
                if (name.StartsWith(filter, StringComparison.OrdinalIgnoreCase) || filter.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                    clips.Add((clip, hdr));
                else
                    File.Delete(clip);
                if (++number == (large || hdr ? 1 : 2))
                    break;
            }
        }
        return clips;
    }

    private static readonly string[] Extensions = [".mp4", ".mkv", ".mov", ".ts", ".m2ts", ".tp"];

    private static IEnumerable<(string Name, VideoTranscodeSettings Settings)> Variants(HardwareEncoderSupport support)
    {
        var settings = new VideoTranscodeSettings(support.Codec)
        {
            Encoder = support.Encoder, BitDepth = support.TenBit ? TranscodeBitDepth.Ten : TranscodeBitDepth.Eight
        };
        foreach (var quality in Enum.GetValues<TranscodeQuality>())
            yield return (quality.ToString(), settings with { Quality = quality });
        if (support.Encoder == TranscodeVideoEncoder.Software)
            yield break;
        int[] values = support.Encoder == TranscodeVideoEncoder.Apple ? [30, 40, 50, 60, 70, 80, 90]
            : support is { Encoder: TranscodeVideoEncoder.Amd, Codec: TranscodeVideoCodec.Av1 } ? [60, 90, 120, 150, 180] : [18, 22, 26, 30, 34];
        foreach (var value in values)
            yield return ($"q{value}", settings with { ConstantQuality = value });
        yield return ($"q{values[2]}-fastest", settings with { ConstantQuality = values[2], Speed = TranscodeSpeed.Fastest });
        yield return ("5000k", settings with { BitrateKbps = 5000 });
        yield return ("5000k-max6000k", settings with { BitrateKbps = 5000, MaximumBitrateKbps = 6000 });
    }

    private static async Task<string> EncodeAsync(string sample, string folder, string label, VideoTranscodeSettings settings)
    {
        try
        {
            var source = Read(sample);
            var path = Path.Combine(folder, label + ".mp4");
            var time = Stopwatch.StartNew();
            await TranscodeAsync(sample, path, settings);
            var seconds = time.Elapsed.TotalSeconds;
            var encoded = Read(path);
            var offset = source.Audio.Length == 0 || encoded.Audio.Length == 0 ? 0
                : encoded.Video[0] - encoded.Audio[0].Time - (source.Video[0] - source.Audio[0].Time);
            var irregular = encoded.Video.Where((value, index) => Math.Abs(value - encoded.Video[0] - index / encoded.Rate) > 0.0011).Count();
            return $"{label}: {new FileInfo(path).Length / 1024} KiB, {encoded.Video.Length / seconds:0.0} fps, " +
                   $"{encoded.Video.Length}/{source.Video.Length} pictures, {irregular} irregular, audio offset {offset * 1000:0.0} ms, {ColorDescription(path)}";
        }
        catch (Exception exception)
        {
            // 一种设置出错时记下原因，继续测其余的。
            return $"{label}: {(exception is TranscodeException transcode ? transcode.Code : exception.GetType().Name)} {exception.Message}";
        }
    }
}
