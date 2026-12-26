using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;

namespace TSCutter.FFmpeg.Editing.Joiner;

internal sealed record JoinerSourceInfo(string Container, JoinerPrecision DefaultPrecision, double Duration,
    string VideoCodec, int Width, int Height, double FrameRate, (string Codec, int Channels)[] Audio);

internal static partial class JoinerExportService
{
    // 根据所选轨道的流信息判断默认剪辑精度，不建立剪辑索引，也不验证接缝。
    internal static Task<JoinerSourceInfo> ProbeSourceAsync(JoinerEntry entry, CancellationToken token = default) =>
        Task.Run(() =>
        {
            using var input = Open(entry, token);
            var format = input.InputFormat?.Name;
            var container = format == "mpegts" ? "ts" : format?.Split(',').Any(name => name is "matroska" or "avi") == true ? "mkv" : "mp4";
            var tracks = SelectTracks(input, entry, container);
            var video = tracks.Video;
            var codec = video.Codecpar!;
            var indices = tracks.Tracks.Select(track => track.Index).ToList();
            var supported = tracks.Transport
                ? FrameAccurateExportService.CheckSupport(input, video.Index, indices, container) == FrameAccurateSupport.Supported
                : FrameAccurateExportService.SupportsJoinedInput(input, new FrameAccurateExportSettings
                {
                    Container = container, VideoIndex = video.Index, StreamIndices = indices
                }, entry.SourcePath);
            var duration = TimelineDuration.Resolve(video.Duration, video.TimeBase.num, video.TimeBase.den, input.Duration);
            var rate = video.AvgFrameRate;
            var fps = rate.num > 0 && rate.den > 0 ? rate.num / (double)rate.den : 0;
            var audio = tracks.Tracks.Select(track => track.Codecpar!)
                .Where(track => track.CodecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                .Select(track => (track.CodecName, track.ChLayout.nb_channels)).ToArray();
            return new JoinerSourceInfo(container, supported ? JoinerPrecision.FrameAccurate : JoinerPrecision.KeyFrame,
                duration.Seconds, codec.CodecName, codec.Width, codec.Height, fps, audio);
        }, token);
}
