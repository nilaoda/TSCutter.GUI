using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Linq;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.CLI;

internal enum EditField
{
    Pid, PmtPid, Program, ServiceName, ProviderName, Language, Transfer, Codec, DropProgram, DropPid
}

internal readonly record struct EditOperation(EditField Field, string Option, int Source, int Number, string Value)
{
    public bool SelectsProgram => SelectsProgramNumber(Field);

    public static bool SelectsProgramNumber(EditField field) =>
        field is EditField.PmtPid or EditField.Program or EditField.ServiceName or EditField.ProviderName or EditField.DropProgram;

    public string SourceLabel => SelectsProgram ? FormattableString.Invariant($"{Source}") : FormattableString.Invariant($"0x{Source:X4}");
}

internal sealed partial class CLICommands
{
    /// <summary>--transfer 接受的传输特性名称，与桌面端流编辑器的选项一一对应。</summary>
    internal static readonly IReadOnlyDictionary<string, TsRemuxTransferCharacteristic> TransferNames =
        new Dictionary<string, TsRemuxTransferCharacteristic>(StringComparer.OrdinalIgnoreCase)
        {
            ["bt709"] = TsRemuxTransferCharacteristic.Bt709,
            ["bt601"] = TsRemuxTransferCharacteristic.Bt601,
            ["srgb"] = TsRemuxTransferCharacteristic.Srgb,
            ["pq"] = TsRemuxTransferCharacteristic.Pq,
            ["hlg"] = TsRemuxTransferCharacteristic.Hlg
        };

    internal static readonly IReadOnlyDictionary<string, TsRemuxStreamCodec> EditCodecs =
        new Dictionary<string, TsRemuxStreamCodec>(StringComparer.OrdinalIgnoreCase)
        {
            ["mpeg1video"] = TsRemuxStreamCodec.Mpeg1Video,
            ["mpeg2video"] = TsRemuxStreamCodec.Mpeg2Video,
            ["mpeg4video"] = TsRemuxStreamCodec.Mpeg4Video,
            ["h264"] = TsRemuxStreamCodec.H264,
            ["hevc"] = TsRemuxStreamCodec.Hevc,
            ["cavs"] = TsRemuxStreamCodec.Cavs,
            ["avs2"] = TsRemuxStreamCodec.Avs2,
            ["avs3"] = TsRemuxStreamCodec.Avs3,
            ["mpeg1audio"] = TsRemuxStreamCodec.Mpeg1Audio,
            ["mpeg2audio"] = TsRemuxStreamCodec.Mpeg2Audio,
            ["aac"] = TsRemuxStreamCodec.Aac,
            ["aac_latm"] = TsRemuxStreamCodec.AacLatm,
            ["ac3"] = TsRemuxStreamCodec.Ac3,
            ["eac3"] = TsRemuxStreamCodec.Eac3,
            ["dts"] = TsRemuxStreamCodec.Dts,
            ["av3a"] = TsRemuxStreamCodec.Av3a,
            ["dvb_subtitle"] = TsRemuxStreamCodec.DvbSubtitle,
            ["dvb_teletext"] = TsRemuxStreamCodec.DvbTeletext
        };

    private Command AddEditCommand()
    {
        var command = AddCommand("edit", _text.String_Edit_Description);
        var input = AddArgument(command, "input", _text.String_Edit_Input);
        var output = AddOutput(command, _text.String_Parameters_Output);
        var overwrite = AddOverwrite(command);
        var ffmpegRoot = AddValueOption(command, "--ffmpeg-root", _text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, ffmpegRoot);
        var detect = AddFlag("--detect-codecs", _text.String_Edit_DetectCodecs);
        var fix = AddFlag("--fix-codecs", _text.String_Edit_FixCodecs);
        var operations = new List<(Option<string[]> Option, EditField Field)>();
        AddOperation("--map-pid", _text.String_Edit_MapPid, "PID=PID", EditField.Pid, OptionGroup.Tracks);
        AddOperation("--pmt-pid", _text.String_Edit_PmtPid, "N=PID", EditField.PmtPid, OptionGroup.Tracks);
        AddOperation("--map-program", _text.String_Edit_MapProgram, "N=N", EditField.Program, OptionGroup.Tracks);
        AddOperation("--service-name", _text.String_Edit_ServiceName, "N=name", EditField.ServiceName, OptionGroup.Metadata);
        AddOperation("--provider-name", _text.String_Edit_ProviderName, "N=name", EditField.ProviderName, OptionGroup.Metadata);
        AddOperation("--language", _text.String_Edit_Language, "PID=code", EditField.Language, OptionGroup.Metadata);
        AddOperation("--codec", _text.String_Edit_Codec(string.Join(", ", EditCodecs.Keys)), "PID=name",
            EditField.Codec, OptionGroup.Metadata);
        AddOperation("--transfer", _text.String_Edit_Transfer, "PID=bt709|bt601|srgb|pq|hlg", EditField.Transfer, OptionGroup.Metadata);
        AddOperation("--drop-program", _text.String_Edit_DropProgram, "N", EditField.DropProgram, OptionGroup.Tracks);
        AddOperation("--drop-pid", _text.String_Edit_DropPid, "PID", EditField.DropPid, OptionGroup.Tracks);
        var preserve = AddFlag("--preserve-packet-count", _text.String_Edit_Preserve);
        var dropEpg = AddFlag("--drop-epg", _text.String_Edit_DropEpg);
        _sectionedHelp.Add(command);
        GroupOptions(OptionGroup.Output, output, overwrite, preserve);
        GroupOptions(OptionGroup.Metadata, detect, fix, dropEpg);
        Option[] jobOptions = [.. operations.Select(item => item.Option), preserve, dropEpg, fix];
        _commandChecks.Add(command, result =>
        {
            if (OutputRequiredFor(result, output, [.. jobOptions, overwrite]) is { } missing)
                return missing;
            if (Given(result, output) && !jobOptions.Any(option => Given(result, option)))
                return _text.String_Edit_NoOperations;
            var seen = new HashSet<(EditField, int)>();
            foreach (var operation in ReadOperations(result))
                if (!seen.Add((operation.Field, operation.Source)))
                    return _text.String_Edit_Duplicate(operation.Option, operation.SourceLabel);
            return null;
        });
        command.SetAction((result, token) => Commands.EditAsync(_text, result.GetValue(input)!, result.GetValue(output),
            ReadOperations(result).ToArray(), result.GetValue(preserve), result.GetValue(dropEpg), JsonResult, token,
            result.GetValue(overwrite), result.GetValue(detect), result.GetValue(fix), result.GetValue(ffmpegRoot)));
        return command;

        void AddOperation(string name, string description, string helpName, EditField field, OptionGroup group)
        {
            var option = new Option<string[]>(name)
            {
                Description = description, HelpName = helpName, Arity = ArgumentArity.ZeroOrMore
            };
            operations.Add((option, field));
            GroupOptions(group, option);
            command.Options.Add(option);
            _checks.Add(option, (value =>
            {
                if (!TryParseEdit(field, name, value, out var operation))
                    return _text.String_Edit_InvalidValue(name, value);
                if (!operation.SelectsProgram && !TsRemuxEngine.IsEditablePid(operation.Source))
                    return _text.String_Edit_ReservedPid(name, operation.SourceLabel);
                if (field is EditField.Pid or EditField.PmtPid && !TsRemuxEngine.IsEditablePid(operation.Number))
                    return _text.String_Edit_ReservedPid(name, FormattableString.Invariant($"0x{operation.Number:X4}"));
                return null;
            }, false, true));
        }

        Option<bool> AddFlag(string name, string description)
        {
            var option = new Option<bool>(name) { Description = description, Arity = ArgumentArity.Zero };
            command.Options.Add(option);
            return option;
        }

        IEnumerable<EditOperation> ReadOperations(ParseResult result)
        {
            foreach (var (option, field) in operations)
                foreach (var value in result.GetValue(option) ?? [])
                    if (TryParseEdit(field, option.Name, value, out var operation))
                        yield return operation;
        }
    }

    private static bool TryParseEdit(EditField field, string option, string argument, out EditOperation operation)
    {
        operation = default;
        var drop = field is EditField.DropProgram or EditField.DropPid;
        var separator = argument.IndexOf('=');
        if (drop ? separator >= 0 : separator < 1)
            return false;
        var target = drop ? argument : argument[..separator];
        var value = drop ? "" : argument[(separator + 1)..];
        var parsed = EditOperation.SelectsProgramNumber(field)
            ? TryParseProgram(target, out var source) : TryParsePid(target, out source);
        if (!parsed)
            return false;

        var number = 0;
        if (field is EditField.Pid or EditField.PmtPid && !TryParsePid(value, out number) ||
            field == EditField.Program && !TryParseProgram(value, out number))
            return false;
        if (field == EditField.Language && !TsRemuxEngine.TryNormalizeLanguage(value, out value))
            return false;
        if (field == EditField.Transfer && !TransferNames.ContainsKey(value))
            return false;
        if (field == EditField.Codec && !EditCodecs.ContainsKey(value))
            return false;
        if (field is EditField.Transfer or EditField.Codec)
            value = value.ToLowerInvariant();
        operation = new EditOperation(field, option, source, number, value);
        return true;
    }
}
