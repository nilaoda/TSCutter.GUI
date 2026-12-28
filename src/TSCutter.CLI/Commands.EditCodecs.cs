using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;
using TSCutter.FFmpeg.Media;

namespace TSCutter.CLI;

internal static partial class Commands
{
    private static void WriteEditCodecs(CLIText text,
        IEnumerable<(int Program, int Pid, TsStreamDefinition Definition)> streams,
        IReadOnlyDictionary<int, TsCodecDetectionResult> detections,
        IReadOnlyDictionary<int, TsRemuxStreamCodec> changes, JsonObject? json)
    {
        var rows = json is null ? null : new JsonArray();
        if (json is not null)
            json["codecs"] = rows;
        foreach (var (program, pid, definition) in streams)
        {
            var result = detections.GetValueOrDefault(pid);
            var change = changes.TryGetValue(pid, out var target) ? CodecKey(target) : null;
            if (result is null && change is null)
                continue;
            var declared = DeclaredCodec(definition);
            var detected = result?.Codec is { } codec ? CodecKey(codec) : null;
            var layer = result?.MpegAudioLayer switch
            {
                TsMpegAudioLayer.LayerI => "mp1",
                TsMpegAudioLayer.LayerII => "mp2",
                TsMpegAudioLayer.LayerIII => "mp3",
                _ => null
            };
            var (status, label) = result switch
            {
                null => ("not_checked", ""),
                { Status: TsCodecDetectionStatus.Scrambled } => ("scrambled", text.String_Edit_CodecScrambled),
                { Status: TsCodecDetectionStatus.ConflictingCodecs } => ("conflict", text.String_Edit_CodecConflict),
                { Status: TsCodecDetectionStatus.NoPayload } => ("no_payload", text.String_Edit_NoPayload),
                { Codec: null } => ("unknown", text.String_Edit_CodecUnknown),
                _ when result.NeedsSubtitlePage(definition) => ("missing_page", text.String_Edit_PageUnknown),
                _ when TsStreamCodecDetector.MatchesDeclaration(definition, result.Codec.Value) =>
                    ("match", text.String_Edit_CodecMatch),
                _ => ("mismatch", text.String_Edit_CodecMismatch)
            };
            if (rows is not null)
            {
                rows.Add((JsonNode)new JsonObject
                {
                    ["program"] = program, ["pid"] = pid, ["declared"] = declared,
                    ["detected"] = detected, ["layer"] = layer, ["status"] = status, ["output_codec"] = change
                });
                continue;
            }
            var description = CodecDisplay(declared);
            if (result is not null)
            {
                if (detected is not null)
                {
                    // 以层名开头，括号里写出 MPEG-1 或 MPEG-2，对应输出声明中可声明的两种 MPEG 音频。
                    var name = layer is null ? CodecDisplay(detected)
                        : $"{layer.ToUpperInvariant()} (MPEG-{(detected == "mpeg1audio" ? 1 : 2)} Audio Layer {LayerNumeral(layer)})";
                    description = status == "match" ? name : $"{description} → {name}";
                }
                description += $" · {label}";
            }
            if (change is not null)
                description += $" · {text.String_Edit_OutputCodec} {CodecDisplay(change)}";
            WriteTextField($"{text.String_Probe_ProgramHeading(program)} / PID {Pid(pid)}", description);
        }
    }

    private static string LayerNumeral(string layer) => layer switch
    {
        "mp1" => "I",
        "mp2" => "II",
        _ => "III"
    };

    private static string CodecDisplay(string key) => key switch
    {
        "mpeg1audio" => "MPEG-1 Audio",
        "mpeg2audio" => "MPEG-2 Audio",
        "mpeg1video" => "MPEG-1 Video",
        "mpeg2video" => "MPEG-2 Video",
        "mpeg4video" => "MPEG-4 Video",
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "h264" => "H.264",
        "aac_latm" => "AAC (LATM)",
        "dvb_subtitle" => "DVB Subtitle",
        "dvb_teletext" => "DVB Teletext",
        _ => key.ToUpperInvariant()
    };

    private static string CodecKey(TsRemuxStreamCodec codec) =>
        CLICommands.EditCodecs.First(pair => pair.Value == codec).Key;

    private static string DeclaredCodec(TsStreamDefinition definition)
    {
        if (definition.SupplementaryStreamType is { } type)
            return type switch
            {
                TsSupplementaryStreamType.DvbSubtitle => "dvb_subtitle",
                TsSupplementaryStreamType.DvbTeletext => "dvb_teletext",
                _ => type.ToString().ToLowerInvariant()
            };
        var streamType = definition.ResolvedStreamType ?? definition.StreamType;
        if (definition.StreamType == TsStreamTypes.AacLatm && streamType == TsStreamTypes.Aac)
            return "aac_latm";
        return streamType switch
        {
            TsStreamTypes.Eac3 or TsStreamTypes.Eac3Secondary => "eac3",
            TsStreamTypes.DtsHd or TsStreamTypes.DtsHdMaster => "dts_hd",
            TsStreamTypes.PrivateData => "private",
            _ => CLICommands.EditCodecs.FirstOrDefault(pair =>
                pair.Value is not (TsRemuxStreamCodec.DvbSubtitle or TsRemuxStreamCodec.DvbTeletext) &&
                (byte)pair.Value == streamType).Key ?? PmtStreamType(streamType)
        };
    }
}
