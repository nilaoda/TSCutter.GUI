using System.Collections.Generic;

namespace TSCutter.Core.Editing;

internal enum TsJoinAudioFormat { Ac3, Eac3, Mp2, Adts, Latm }

internal readonly record struct TsJoinAudioFrame(int Length, int SampleRate, int Samples,
    int StreamType = 0, int SubstreamId = 0);

internal sealed record TsJoinLatmConfig(byte[] Bits, int BitLength, int SampleRate, int Samples, int ChannelConfiguration);

internal readonly record struct TsJoinAudioSlot(long Position, byte[] Packet);

// PTS 对应在本 PES 内起始的第一个访问单元。若包头接着上一帧的尾部，最早的解码截止时间可能来自更早的 PES。
internal sealed record TsJoinAudioPesEdit(byte[] Header, byte[] Body, long? Pts90k, long Deadline90k,
    IReadOnlyList<TsJoinAudioSlot> Slots, bool StartsWithAccessUnit = false);

internal readonly record struct TsJoinAudioDeadline(long Position, long Dts90k);

internal sealed record TsJoinAudioWindow(long StartPosition, long EndPosition, long FirstPts90k, long EndPts90k,
    IReadOnlyList<TsJoinAudioPesEdit> Edits, IReadOnlyList<TsJoinAudioDeadline> Deadlines, TsJoinLatmConfig? FinalLatmConfig = null);
