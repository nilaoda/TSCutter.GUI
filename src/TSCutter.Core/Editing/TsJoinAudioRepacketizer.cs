using System;
using System.IO;
using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.Core.Editing;

internal sealed record TsJoinAudioPacket(byte[] Original, byte[] Replacement);

internal static class TsJoinAudioRepacketizer
{
    // 只在当前 PES 完整无误时复用其载荷包位。重新封包不能掩盖 CC 异常、丢弃重要适配字段或修补源流错包。
    internal static TsJoinAudioPacket[] Repack(TsJoinAudioPesEdit edit, string path, int pid)
    {
        var old = edit.Header.AsSpan();
        if (old.Length < 9 || old.Length != 9 + old[8] || !old.StartsWith((ReadOnlySpan<byte>)[0, 0, 1]) ||
            (old[6] & 0xF0) != 0x80 || (old[7] & 0x3F) != 0 || edit.Slots.Count == 0 || edit.Body.Length == 0)
            throw Unsafe("The boundary PES header cannot be safely rebuilt.");

        var flags = old[7] >> 6;
        var oldTimestampBytes = flags switch { 0 => 0, 2 => 5, 3 => 10, _ => -1 };
        if (oldTimestampBytes < 0 || old[8] < oldTimestampBytes ||
            old[(9 + oldTimestampBytes)..].ContainsAnyExcept(byte.MaxValue) ||
            flags != 0 && !TsTimestampFieldCodec.HasValidPesTimestampHeader(old, out _) ||
            flags == 3 && TsTimestampFieldCodec.ReadPesTimestamp(old[9..]) != TsTimestampFieldCodec.ReadPesTimestamp(old[14..]))
            throw Unsafe("The boundary PES contains additional timing or header data that cannot be replaced.");

        var timestampBytes = edit.Pts90k.HasValue ? (flags == 3 ? 10 : 5) : 0;
        var headerLength = 9 + timestampBytes;
        var dataLength = headerLength + edit.Body.Length;
        if (dataLength - 6 > ushort.MaxValue || dataLength - edit.Slots.Count + 1 < headerLength)
            throw Unsafe("The retained audio data cannot use all original PES packet slots.");

        var slots = new (TsPacketInfo Info, int Capacity)[edit.Slots.Count];
        var available = 0;
        for (var index = 0; index < slots.Length; index++)
        {
            var slot = edit.Slots[index];
            var info = TsPacketParser.Parse(slot.Packet);
            if (!info.IsValid || info.Pid != pid || info.TransportError || info.ScramblingControl != 0 ||
                !info.HasPayload || info.PayloadStart != (index == 0) || (info.AdaptationFlags & ~0x60) != 0 ||
                (info.RandomAccess && (index != 0 || !edit.StartsWithAccessUnit)) ||
                (info.AdaptationLength > 1 && slot.Packet.AsSpan(6, info.AdaptationLength - 1).ContainsAnyExcept(byte.MaxValue)) ||
                (index > 0 && (slot.Position <= edit.Slots[index - 1].Position ||
                    info.ContinuityCounter != ((slots[index - 1].Info.ContinuityCounter + 1) & 15) ||
                    ((info.AdaptationFlags ^ slots[0].Info.AdaptationFlags) & 0x20) != 0 ||
                    ((slot.Packet[1] ^ edit.Slots[0].Packet[1]) & 0x20) != 0)))
                throw Unsafe("The original audio packet slots have unverified continuity or adaptation data.");
            var capacity = TsPacket.Size - info.PayloadOffset;
            if (index == 0)
                capacity = Math.Max(capacity, headerLength);
            slots[index] = (info, capacity);
            available += capacity;
        }
        // 仅在空间不足时借用填充字节，优先选用靠后的原包位，避免音频过早到达。
        for (var index = slots.Length - 1; index >= 0 && available < dataLength; index--)
        {
            ref var slot = ref slots[index];
            var limit = slot.Info.AdaptationFlags == 0 ? 184 : 182;
            var extra = Math.Min(limit - slot.Capacity, dataLength - available);
            slot.Capacity += extra;
            available += extra;
        }
        if (dataLength > available)
            throw Unsafe("The rebuilt audio PES does not fit its original packet slots.");
        var payload = new byte[dataLength];
        old[..9].CopyTo(payload);
        payload[4] = (byte)((dataLength - 6) >> 8);
        payload[5] = (byte)(dataLength - 6);
        payload[6] = (byte)((old[6] & ~4) | (edit.StartsWithAccessUnit ? 4 : 0));
        payload[7] = timestampBytes == 10 ? (byte)0xC0 : timestampBytes == 5 ? (byte)0x80 : (byte)0;
        payload[8] = (byte)timestampBytes;
        if (edit.Pts90k is { } pts)
        {
            payload[9] = timestampBytes == 10 ? (byte)0x31 : (byte)0x21;
            TsTimestampFieldCodec.WritePesTimestamp(payload.AsSpan(9, 5), pts, preserveFirstMarkerBit: false);
            if (timestampBytes == 10)
            {
                payload[14] = 0x11;
                TsTimestampFieldCodec.WritePesTimestamp(payload.AsSpan(14, 5), pts, preserveFirstMarkerBit: false);
            }
        }
        edit.Body.CopyTo(payload, headerLength);
        var result = new TsJoinAudioPacket[slots.Length];
        var offset = 0;
        for (var index = 0; index < result.Length; index++)
        {
            var (info, capacity) = slots[index];
            var original = edit.Slots[index].Packet;
            var count = Math.Min(capacity, dataLength - offset - (result.Length - index - 1));
            if (count <= 0 || (index == 0 && count < headerLength))
                throw Unsafe("The PES header or retained payload does not fit its original packet slots.");
            var packet = new byte[TsPacket.Size];
            packet.AsSpan().Fill(0xFF);
            original.AsSpan(0, 4).CopyTo(packet);
            packet[3] = (byte)((packet[3] & 0xCF) | (count == 184 ? 0x10 : 0x30));
            if (count < 184)
            {
                packet[4] = (byte)(183 - count);
                if (packet[4] != 0)
                    packet[5] = info.AdaptationFlags;
            }
            payload.AsSpan(offset, count).CopyTo(packet.AsSpan(TsPacket.Size - count));
            offset += count;
            result[index] = new(original, packet);
        }
        if (offset != payload.Length)
            throw Unsafe("The rebuilt PES exceeds its original payload slots.");
        return result;

        InvalidDataException Unsafe(string diagnostic) =>
            TsJoinFailure.Create(TsJoinError.AudioWindow, path, diagnostic, pid, audio: true);
    }
}
