using System;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Transcoding;

/// <summary>接收一个转码后的包，时间戳为输出轨道的时基。处理方取走或释放其内容。</summary>
internal unsafe delegate void TranscodedPacketHandler(AVPacket* packet);

/// <summary>
/// 把一条轨道的来源包转换为另一种编码。先用 <see cref="Describe"/> 填写输出轨道的参数，写出文件头之后调用一次 <see cref="Start"/>，
/// 再按顺序送入来源包，最后以 <see cref="Complete"/> 取出剩余的内容。
/// </summary>
internal unsafe interface ITrackTranscoder : IDisposable
{
    void Describe(AVStream* output, string container);

    /// <param name="timeBase">输出轨道写出文件头之后的时基。</param>
    /// <param name="delta">来源时间换算到输出时间时加上的偏移，以 <paramref name="timeBase"/> 计。</param>
    void Start(AVRational timeBase, long delta, TranscodedPacketHandler write);

    void Transcode(AVPacket* packet);

    void Complete();
}
