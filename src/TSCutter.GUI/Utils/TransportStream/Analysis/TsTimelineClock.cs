using System;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Utils.TransportStream.Analysis;

// 仅为图表选择横轴时钟，不参与错误判定或源文件修复。
// PCR 可疑时等待同节目多个 DTS 佐证，只保留时钟锚点，不缓存媒体包。
internal sealed class TsTimelineClock
{
    private const long TicksPerSecond = 90_000;
    private const long ConfirmationSpan = TicksPerSecond / 4;
    private const long AgreementTolerance = TicksPerSecond / 10;
    private const int ConfirmationSamples = 5;
    private const long MaximumWaitPackets = 131_072;
    private long _rawPcr = long.MinValue;
    private long _pcrOffset;
    private long _pcr;
    private long _lastPcrPacket;
    private long _rawDts = long.MinValue;
    private long _dtsOffset;
    private long _dts = long.MinValue;
    private long _dtsPacket = -1;
    private long _dtsSamples;
    private long _largeDtsStepPacket = -1;
    private long _damagePacket = -1;
    private int _dtsEpoch;
    private int _shortPcrIntervals;
    private long _committedPcr;
    private long _committedPacket;
    private MediaAnchor _anchor;
    private bool _pending;
    private bool _mediaClock;
    private long _pendingPcr;
    private long _pendingPacket;

    internal readonly record struct Interval(double Seconds, bool Estimated, bool MediaClock, bool Unreliable, bool Break);
    private readonly record struct MediaAnchor(long Dts, long Packet, long Samples, int Epoch);
    private MediaAnchor Media => new(_dts, _dtsPacket, _dtsSamples, _dtsEpoch);

    public void Reset()
    {
        _rawPcr = _rawDts = _dts = long.MinValue;
        _pcrOffset = _dtsOffset = _pcr = _lastPcrPacket = _dtsSamples = 0;
        _dtsPacket = _largeDtsStepPacket = _damagePacket = -1;
        _dtsEpoch = _shortPcrIntervals = 0;
        _committedPcr = _committedPacket = _pendingPcr = _pendingPacket = 0;
        _anchor = default;
        _pending = _mediaClock = false;
    }

    public void ResetMedia()
    {
        _rawDts = _dts = long.MinValue;
        _dtsOffset = _dtsSamples = 0;
        _dtsPacket = -1;
        _dtsEpoch++;
    }

    public void ObserveDts(long raw, long packet)
    {
        var value = TsTimestampFieldCodec.UnwrapTimestamp(raw, _rawDts, _dtsOffset);
        if (_dts != long.MinValue)
        {
            var delta = value - _dts;
            if (delta < 0)
            {
                _dtsEpoch++;
                _dtsSamples = 0;
            }
            if (delta > ConfirmationSpan)
                _largeDtsStepPacket = packet;
            if (delta != 0)
                _dtsSamples++;
        }
        else
            _dtsSamples = 1;
        _rawDts = raw;
        _dtsOffset = value - raw;
        _dts = value;
        _dtsPacket = packet;
    }

    public void MarkDamage(long packet) => _damagePacket = packet;

    public void Start(long pcr, long packet)
    {
        _rawPcr = pcr & ((1L << 33) - 1);
        _pcrOffset = pcr - _rawPcr;
        _pcr = _committedPcr = pcr;
        _lastPcrPacket = _committedPacket = packet;
        _anchor = Media;
    }

    private bool Fresh(long packet) => _dts != long.MinValue && packet >= _dtsPacket && packet - _dtsPacket <= MaximumWaitPackets;
    // PCR 提交后仍可能沿用较早的 DTS，损坏前的媒体锚点不能因此重新变得可靠。
    private bool SameMedia(long packet) => Fresh(packet) && _anchor.Dts != long.MinValue &&
        _anchor.Epoch == _dtsEpoch && _damagePacket <= _anchor.Packet;
    private bool ContinuousMedia => _largeDtsStepPacket <= _anchor.Packet;

    public bool TryAdvance(long raw, long packet, bool discontinuity, double secondsPerPacket, out Interval interval)
    {
        raw &= (1L << 33) - 1;
        var value = TsTimestampFieldCodec.UnwrapTimestamp(raw, _rawPcr, _pcrOffset);
        var delta = value - _pcr;
        _rawPcr = raw;
        _pcrOffset = value - raw;
        _pcr = value;
        _lastPcrPacket = packet;
        interval = default;
        if (delta > 0 && delta <= ConfirmationSpan)
            _shortPcrIntervals = Math.Min(ConfirmationSamples, _shortPcrIntervals + 1);

        if (_mediaClock)
        {
            var mediaSpan = _dts - _anchor.Dts;
            var pcrSpan = value - _committedPcr;
            if (SameMedia(packet) && mediaSpan > 0 &&
                (ContinuousMedia || Math.Abs(mediaSpan - pcrSpan) <= AgreementTolerance))
            {
                interval = new(mediaSpan / (double)TicksPerSecond, true, true, false, !ContinuousMedia);
                Commit(packet);
                return true;
            }
            // PCR 已不可靠，不能再用它的跳变量判断等待 DTS 是否超时；仅保留有界前读。
            if (SameMedia(packet) && mediaSpan == 0 && packet - _committedPacket <= MaximumWaitPackets)
                return false;
            _mediaClock = false;
            interval = RawInterval(packet, secondsPerPacket, true, true);
            Commit(packet);
            return true;
        }

        var suspicious = delta <= 0 || delta > 10 * TicksPerSecond ||
                         _shortPcrIntervals >= ConfirmationSamples && delta > ConfirmationSpan;
        if (!_pending && suspicious && _anchor.Samples >= ConfirmationSamples && SameMedia(packet))
        {
            _pending = true;
            _pendingPcr = value;
            _pendingPacket = packet;
        }
        if (_pending)
        {
            var mediaSpan = _dts - _anchor.Dts;
            var pcrSpan = value - _committedPcr;
            if (SameMedia(packet) && _dtsSamples - _anchor.Samples >= ConfirmationSamples && mediaSpan >= ConfirmationSpan)
            {
                if (Math.Abs(mediaSpan - pcrSpan) <= AgreementTolerance)
                    interval = new(pcrSpan / (double)TicksPerSecond, false, false, false, !ContinuousMedia);
                else if (ContinuousMedia && (pcrSpan <= 0 || pcrSpan - mediaSpan >= ConfirmationSpan))
                {
                    _mediaClock = true;
                    interval = new(mediaSpan / (double)TicksPerSecond, true, true, false, true);
                }
                else
                    interval = RawInterval(packet, secondsPerPacket, true, true);
                Commit(packet);
                return true;
            }
            if (SameMedia(packet) && Math.Abs(value - _pendingPcr) <= TicksPerSecond && packet - _pendingPacket <= MaximumWaitPackets)
                return false;
            interval = RawInterval(packet, secondsPerPacket, true, true);
            Commit(packet);
            return true;
        }

        // 单独置位 discontinuity 不是时钟错误；DTS 能佐证连续时不必切断曲线。
        var corroborated = _anchor.Samples >= ConfirmationSamples && SameMedia(packet) && ContinuousMedia &&
                           Math.Abs((_dts - _anchor.Dts) - delta) <= AgreementTolerance;
        var abnormal = delta <= 0 || delta > 10 * TicksPerSecond;
        interval = RawInterval(packet, secondsPerPacket, abnormal || discontinuity && !corroborated,
            suspicious && !corroborated);
        Commit(packet);
        return true;
    }

    private Interval RawInterval(long packet, double secondsPerPacket, bool breaks, bool unreliable)
    {
        var span = _pcr - _committedPcr;
        var estimated = span <= 0 || span > 10 * TicksPerSecond;
        var seconds = estimated ? Math.Max(0, packet - _committedPacket) * secondsPerPacket : span / (double)TicksPerSecond;
        return new(seconds, estimated, false, unreliable, breaks);
    }

    private void Commit(long packet)
    {
        _committedPcr = _pcr;
        _committedPacket = packet;
        _anchor = Media;
        _pending = false;
    }

    public Interval Finish(long packet, double secondsPerPacket)
    {
        if (_mediaClock && !_pending && SameMedia(packet) && _pcr - _committedPcr is >= 0 and <= TicksPerSecond / 2)
            return new(Math.Max(0, packet - _committedPacket) * secondsPerPacket, true, true, false, false);
        if (_pending || _mediaClock && _lastPcrPacket > _committedPacket)
        {
            var interval = RawInterval(_lastPcrPacket, secondsPerPacket, true, true);
            return interval with { Seconds = interval.Seconds + Math.Max(0, packet - _lastPcrPacket) * secondsPerPacket };
        }
        var unreliable = _mediaClock && !SameMedia(packet);
        return new(Math.Max(0, packet - _committedPacket) * secondsPerPacket,
            _mediaClock, _mediaClock, unreliable, unreliable);
    }
}
