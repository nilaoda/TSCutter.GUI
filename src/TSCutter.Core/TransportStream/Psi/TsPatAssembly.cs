using System;
using System.Collections.Generic;

namespace TSCutter.Core.TransportStream.Psi;

internal sealed record PatTable(int TransportStreamId, byte Version, IReadOnlyDictionary<int, int> Programs);

internal sealed class TsPatAssembly
{
    // PAT 版本号为 5 位，每张候选表最多 256 个 section。
    private const int MaxPendingPats = 32;
    private readonly Dictionary<(int TransportStreamId, int Version), PatSections> _pendingPats = [];
    private PatSections? _activePat;

    public void ResetPending() => _pendingPats.Clear();

    public void Reset()
    {
        _activePat = null;
        ResetPending();
    }

    public PatTable? Observe(ReadOnlySpan<byte> section, bool crcVerified = false)
    {
        if (section.Length is < 12 or > 1024 || (section.Length - 12) % 4 != 0 ||
            section[0] != 0x00 || (section[1] & 0x80) == 0 || (section[5] & 1) == 0 || section[6] > section[7])
            return null;

        var number = section[6];
        var count = section[7] + 1;
        if (_activePat is { } active && count == active.Sections.Length && section.SequenceEqual(active.Sections[number]))
            return null;
        var streamId = (section[3] << 8) | section[4];
        var key = (streamId, (section[5] >> 1) & 0x1F);
        _pendingPats.TryGetValue(key, out var pending);
        if (pending is not null && count == pending.Sections.Length && section.SequenceEqual(pending.Sections[number]))
            return null;
        if (!crcVerified && !TsPsiCrc.IsValid(section))
            return null;

        if (pending is null || count != pending.Sections.Length || pending.Sections[number] is not null)
        {
            if (_pendingPats.Count == MaxPendingPats && pending is null)
                _pendingPats.Clear();
            _pendingPats[key] = pending = new PatSections(count);
        }
        pending.Sections[number] = section.ToArray();
        if (++pending.Received != count)
            return null;

        _activePat = pending;
        _pendingPats.Clear();
        var listed = new Dictionary<int, int>();
        foreach (var item in pending.Sections)
        {
            for (var offset = 8; offset < item!.Length - 4; offset += 4)
            {
                var programNumber = (item[offset] << 8) | item[offset + 1];
                if (programNumber != 0)
                    listed[programNumber] = ((item[offset + 2] & 0x1F) << 8) | item[offset + 3];
            }
        }
        return new PatTable(streamId, (byte)key.Item2, listed);
    }

    private sealed class PatSections(int count)
    {
        public byte[]?[] Sections { get; } = new byte[]?[count];
        public int Received { get; set; }
    }
}
