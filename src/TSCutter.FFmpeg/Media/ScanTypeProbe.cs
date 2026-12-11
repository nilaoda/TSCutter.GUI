using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FFmpeg.AutoGen.Abstractions;

namespace TSCutter.FFmpeg.Media;

/// <summary>媒体信息里的扫描方式：扫描类型、场的存储方式、场序与画面结构；未知的项为空。</summary>
public readonly record struct ScanDescription(string? ScanType, string? StoreMethod, string? ScanOrder,
    string? PictureStructure)
{
    // 结构化输出用的取值：小写标识，不随报告里的显示文字变化。
    public string? ScanTypeKey => ScanType switch
    {
        ScanTypeProbe.Progressive => "progressive", ScanTypeProbe.Interlaced => "interlaced", ScanTypeProbe.Mbaff => "mbaff",
        _ => null
    };

    public string? StoreMethodKey => StoreMethod switch
    {
        ScanTypeProbe.InterleavedFields => "interleaved_fields", ScanTypeProbe.SeparatedFields => "separated_fields",
        _ => null
    };

    public string? ScanOrderKey => ScanOrder switch
    {
        ScanTypeProbe.TopFieldFirst => "tff", ScanTypeProbe.BottomFieldFirst => "bff",
        ScanTypeProbe.Pulldown23 => "pulldown_2_3", _ => null
    };

    public string? PictureStructureKey => PictureStructure switch
    {
        ScanTypeProbe.FrameStructure => "frame", ScanTypeProbe.FieldStructure => "field", _ => null
    };
}

// 从开头的编码包判断扫描方式，只解析头信息、不解码图像：
// H.264 看 SPS 的场编码与 MBAFF 标志、场画面与帧画面的数量和场序、pic_timing SEI 的 pic_struct；
// MPEG-2 看序列扩展与画面编码扩展；HEVC 看 SPS 的源扫描标志。其余编码与没有读到头信息时使用 FFmpeg 给出的场序。
internal sealed class ScanTypeProbe(AVCodecID codec)
{
    internal const string Progressive = "Progressive";
    internal const string Interlaced = "Interlaced";
    internal const string Mbaff = "MBAFF";
    internal const string InterleavedFields = "Interleaved fields";
    internal const string SeparatedFields = "Separated fields";
    internal const string TopFieldFirst = "Top Field First";
    internal const string BottomFieldFirst = "Bottom Field First";
    internal const string Pulldown23 = "2:3 Pulldown";
    internal const string FrameStructure = "Frame";
    internal const string FieldStructure = "Field";
    private const int MaximumParities = 64;

    private int lengthSize;

    // H.264
    private readonly H264Splice.ParameterSets sets = new();
    private readonly Dictionary<int, H264Splice.ScanSyntax> scanSyntax = new();
    private readonly List<H264Splice.Mmco> scratch = [];
    private readonly StringBuilder fieldParities = new();
    private H264Splice.ScanSyntax? activeSps;
    private H264Splice.ScanSyntax? latestSps;
    private int framePictures;
    private int fieldPictures;
    private readonly int[] picStructCounts = new int[16];
    private readonly List<int> picStructOrder = [];
    private H264Splice.PictureInfo? firstField;

    // MPEG-2
    private bool sequenceHeader;
    private bool sequenceExtension;
    private bool progressiveSequence;
    private int codedPictures;
    private int progressivePictures;
    private int topFirst;
    private int bottomFirst;
    private int frameStructures;
    private int fieldStructures;
    private bool firstFieldFound;
    private int groupOfPictures;
    private int temporalReference;
    private int pictureType;
    private readonly List<(int Group, int Reference, bool TopFirst, bool Repeat)> codedFrames = [];

    // HEVC
    private bool? progressiveSource;
    private bool? interlacedSource;

    internal static bool Supports(AVCodecID codec) => codec is AVCodecID.AV_CODEC_ID_H264
        or AVCodecID.AV_CODEC_ID_MPEG2VIDEO or AVCodecID.AV_CODEC_ID_HEVC;

    internal void ReadConfiguration(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;
        try
        {
            if (codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO)
            {
                ReadMpeg2(data);
                return;
            }
            var hevc = codec == AVCodecID.AV_CODEC_ID_HEVC;
            var parameterSets = new List<byte[]>();
            lengthSize = VideoBitstream.ReadParameterSets(data, hevc, parameterSets);
            foreach (var nal in parameterSets)
                ReadNal(nal);
        }
        catch (InvalidDataException)
        {
            // 附加数据损坏时只依靠码流内的头信息。
        }
    }

    internal void ReadPacket(ReadOnlySpan<byte> data)
    {
        try
        {
            if (codec == AVCodecID.AV_CODEC_ID_MPEG2VIDEO)
                ReadMpeg2(data);
            else
                foreach (var range in VideoBitstream.EnumerateNals(data, lengthSize))
                    ReadNal(data[range]);
        }
        catch (InvalidDataException)
        {
            // 损坏的包只少一次抽样，不影响其他媒体信息。
        }
    }

    /// <summary>得出扫描方式；没有读到可用的头信息时按 FFmpeg 的场序描述。</summary>
    internal ScanDescription Describe(AVFieldOrder fallback) => codec switch
    {
        AVCodecID.AV_CODEC_ID_H264 => DescribeH264() ?? FromFieldOrder(fallback, codec),
        AVCodecID.AV_CODEC_ID_MPEG2VIDEO => DescribeMpeg2() ?? FromFieldOrder(fallback, codec),
        AVCodecID.AV_CODEC_ID_HEVC => DescribeHevc(fallback) ?? FromFieldOrder(fallback, codec),
        _ => FromFieldOrder(fallback, codec)
    };

    /// <summary>
    /// 按 FFmpeg 的场序描述。AV1、VP9、VP8 没有隔行编码，始终是逐行；
    /// 其余不解析码流头的编码只在隔行时给出，它们的逐行可能只是 FFmpeg 的默认值。
    /// </summary>
    internal static ScanDescription FromFieldOrder(AVFieldOrder order, AVCodecID codec) => order switch
    {
        _ when codec is AVCodecID.AV_CODEC_ID_AV1 or AVCodecID.AV_CODEC_ID_VP9 or AVCodecID.AV_CODEC_ID_VP8
            => new(Progressive, null, null, null),
        AVFieldOrder.AV_FIELD_PROGRESSIVE when Supports(codec) => new(Progressive, null, null, null),
        // TB、BT 的后一个字母是先显示的场。
        AVFieldOrder.AV_FIELD_TT or AVFieldOrder.AV_FIELD_BT => new(Interlaced, null, TopFieldFirst, null),
        AVFieldOrder.AV_FIELD_BB or AVFieldOrder.AV_FIELD_TB => new(Interlaced, null, BottomFieldFirst, null),
        _ => default
    };

    private void ReadNal(ReadOnlySpan<byte> nal)
    {
        if (nal.IsEmpty)
            return;
        if (codec == AVCodecID.AV_CODEC_ID_HEVC)
        {
            if (nal.Length > 2 && ((nal[0] >> 1) & 0x3F) == 33)
                ReadHevcSps(nal);
            return;
        }
        switch (nal[0] & 0x1F)
        {
            case 7:
                sets.Add(nal);
                if (H264Splice.TryParseScanSyntax(nal) is { } syntax)
                    scanSyntax[syntax.Id] = latestSps = syntax;
                break;
            case 8:
                sets.Add(nal);
                break;
            case 6:
                ReadH264Sei(nal);
                break;
            case 1 or 5:
                ReadH264Slice(nal);
                break;
        }
    }

    private void ReadH264Slice(ReadOnlySpan<byte> nal)
    {
        // 场标志位于切片头前部，前 256 字节足够；切片头更长时解析中断，前部字段仍然有效。
        Span<byte> rbsp = stackalloc byte[256];
        var length = H264Splice.Unescape(nal[1..Math.Min(nal.Length, 257)], rbsp);
        if (!H264Splice.TryParseSlice(rbsp[..length], nal[0], sets, scratch, out var header) &&
            (header.Sps is null || header.AfterFieldBit == 0) || header.FirstMb != 0)
            return;
        if (scanSyntax.TryGetValue(header.Sps.Id, out var syntax))
            activeSps = syntax;
        if (!header.Field)
        {
            framePictures++;
            firstField = null;
            return;
        }
        fieldPictures++;
        // 只记录配成一帧的两场：录像可能从一对场的第二场开始，单独的场不说明场序。
        var picture = new H264Splice.PictureInfo(true, header.Bottom, header.FrameNum, header.NalRefIdc != 0);
        if (H264Splice.IsSecondField(picture, ref firstField) && fieldParities.Length < MaximumParities)
            fieldParities.Append(picture.Bottom ? "TB" : "BT");
    }

    private void ReadH264Sei(ReadOnlySpan<byte> nal)
    {
        if ((activeSps ?? latestSps) is not { PicStructPresent: true } sps)
            return;
        var buffer = new byte[nal.Length];
        var rbsp = buffer.AsSpan(0, H264Splice.Unescape(nal[1..], buffer));
        var offset = 0;
        while (offset < rbsp.Length && rbsp[offset] != 0x80)
        {
            var type = ReadSeiValue(rbsp, ref offset);
            var size = ReadSeiValue(rbsp, ref offset);
            if (size > rbsp.Length - offset)
                return;
            if (type == 1)
            {
                var reader = new H264Splice.BitReader(rbsp.Slice(offset, size));
                if (sps.CpbDpbDelaysPresent)
                    reader.Skip(sps.CpbRemovalDelayLength + sps.DpbOutputDelayLength);
                var picStruct = (int)reader.ReadBits(4);
                if (picStructCounts[picStruct]++ == 0)
                    picStructOrder.Add(picStruct);
                return;
            }
            offset += size;
        }

        static int ReadSeiValue(ReadOnlySpan<byte> data, ref int offset)
        {
            var value = 0;
            while (offset < data.Length && data[offset] == 0xFF)
            {
                value += 255;
                offset++;
            }
            if (offset >= data.Length)
                throw new InvalidDataException("Truncated H.264 SEI.");
            return value + data[offset++];
        }
    }

    /// <summary>
    /// 抽样中出现最多的 pic_struct，次数相同时取先出现的。真实录像的 pic_struct 固定不变；
    /// 有的编码器只在开头几帧标出与其余画面不同的场序，取多数可避免被这几帧带偏。
    /// </summary>
    private int? DominantPicStruct()
    {
        int? dominant = null;
        foreach (var value in picStructOrder)
            if (dominant is null || picStructCounts[value] > picStructCounts[dominant.Value])
                dominant = value;
        return dominant;
    }

    private ScanDescription? DescribeH264()
    {
        if ((activeSps ?? latestSps) is not { } sps)
            return null;
        var picStruct = DominantPicStruct();
        string? scanType = null, storeMethod = null, scanOrder = null, pictureStructure = null;
        if (sps.Mbaff && framePictures > 0)
            scanType = Mbaff;
        else if (sps.FrameMbsOnly || framePictures > 0 && fieldPictures == 0)
        {
            if (picStruct is 3 or 4)
            {
                scanType = Interlaced;
                pictureStructure = FrameStructure;
            }
            else
                scanType = Progressive;
        }
        else if (fieldPictures > 0)
            scanType = Interlaced;
        if (scanType is null)
            return null;

        var parities = fieldParities.ToString();
        if (parities.StartsWith("TBTBTBTB", StringComparison.Ordinal))
            (scanOrder, storeMethod) = (TopFieldFirst, SeparatedFields);
        else if (parities.StartsWith("BTBTBTBT", StringComparison.Ordinal))
            (scanOrder, storeMethod) = (BottomFieldFirst, SeparatedFields);
        else
            (scanOrder, storeMethod) = picStruct switch
            {
                1 => (TopFieldFirst, SeparatedFields),
                2 => (BottomFieldFirst, SeparatedFields),
                3 => (TopFieldFirst, InterleavedFields),
                4 => (BottomFieldFirst, InterleavedFields),
                _ => ((string?)null, (string?)null)
            };
        return new ScanDescription(scanType, storeMethod, scanOrder, pictureStructure);
    }

    private void ReadMpeg2(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> prefix = [0, 0, 1];
        for (var index = 0; index + 3 < data.Length; index += 3)
        {
            var found = data[index..].IndexOf(prefix);
            if (found < 0 || (index += found) + 3 >= data.Length)
                return;
            var start = data[(index + 4)..];
            switch (data[index + 3])
            {
                case 0xB3:
                    sequenceHeader = true;
                    break;
                case 0xB8:
                    groupOfPictures++;
                    break;
                case 0x00 when start.Length >= 2:
                    temporalReference = (start[0] << 2) | (start[1] >> 6);
                    pictureType = (start[1] >> 3) & 7;
                    break;
                case 0xB5 when start.Length >= 2 && start[0] >> 4 == 1:
                    sequenceExtension = true;
                    progressiveSequence = (start[1] & 0x08) != 0;
                    break;
                case 0xB5 when start.Length >= 5 && start[0] >> 4 == 8 && pictureType != 0:
                    ReadPictureCodingExtension(start);
                    break;
            }
        }
    }

    private void ReadPictureCodingExtension(ReadOnlySpan<byte> extension)
    {
        var structure = extension[2] & 3;
        var top = (extension[3] & 0x80) != 0;
        var repeat = (extension[3] & 0x02) != 0;
        var progressive = (extension[4] & 0x80) != 0;
        pictureType = 0;
        codedPictures++;
        if (progressive)
        {
            progressivePictures++;
            CountOrder(top);
            frameStructures++;
        }
        else if (structure == 3)
        {
            CountOrder(top);
            frameStructures++;
            firstFieldFound = false;
        }
        else
        {
            if (!firstFieldFound)
                CountOrder(structure == 1);
            firstFieldFound = !firstFieldFound;
            fieldStructures++;
            return;
        }
        if (structure == 3)
            codedFrames.Add((groupOfPictures, temporalReference, top, repeat));
    }

    private void CountOrder(bool top)
    {
        if (top)
            topFirst++;
        else
            bottomFirst++;
    }

    private ScanDescription? DescribeMpeg2()
    {
        if (sequenceHeader && !sequenceExtension)
            return new ScanDescription(Progressive, null, null, null);
        if (codedPictures == 0)
            return null;
        // 逐行帧与隔行帧混合时不给出扫描方式。
        if (progressivePictures != 0 && progressivePictures != codedPictures)
            return default(ScanDescription);
        var consistentOrder = (topFirst > 0) != (bottomFirst > 0) ? topFirst > 0 ? TopFieldFirst : BottomFieldFirst : null;
        ScanDescription description;
        if (progressiveSequence || progressivePictures == codedPictures)
            description = new ScanDescription(Progressive, null, progressiveSequence ? null : consistentOrder, null);
        else
            description = new ScanDescription(Interlaced, null, consistentOrder,
                (fieldStructures > 0) != (frameStructures > 0) ? fieldStructures > 0 ? FieldStructure : FrameStructure : null);

        var repeats = new StringBuilder();
        foreach (var frame in codedFrames.OrderBy(frame => frame.Group).ThenBy(frame => frame.Reference))
            repeats.Append(frame.TopFirst ? 'T' : 'B').Append(frame.Repeat ? '3' : '2');
        var pattern = repeats.ToString();
        if (pattern.Contains("T2T3B2B3T2T3B2B3", StringComparison.Ordinal) ||
            pattern.Contains("B2B3T2T3B2B3T2T3", StringComparison.Ordinal))
            description = description with { ScanType = Progressive, ScanOrder = Pulldown23 };
        return description;
    }

    private void ReadHevcSps(ReadOnlySpan<byte> nal)
    {
        // VPS 编号所在字节、profile 字节和 32 位兼容标志之后，是 general_progressive_source_flag 与 general_interlaced_source_flag。
        Span<byte> rbsp = stackalloc byte[16];
        var length = H264Splice.Unescape(nal[2..Math.Min(nal.Length, 18)], rbsp);
        if (length < 7)
            return;
        progressiveSource = (rbsp[6] & 0x80) != 0;
        interlacedSource = (rbsp[6] & 0x40) != 0;
    }

    private ScanDescription? DescribeHevc(AVFieldOrder fallback)
    {
        if (progressiveSource == true && interlacedSource == false)
            return new ScanDescription(Progressive, null, null, null);
        if (interlacedSource == true && progressiveSource == false)
            return FromFieldOrder(fallback, codec) is { ScanType: Interlaced } interlaced
                ? interlaced
                : new ScanDescription(Interlaced, null, null, null);
        return null;
    }
}
