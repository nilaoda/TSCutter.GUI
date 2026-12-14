using System;
using System.CommandLine;
using System.Globalization;
using System.Linq;
using TSCutter.FFmpeg.Media;

namespace TSCutter.CLI;

internal sealed partial class CLICommands
{
    /// <summary>--count 的上限，避免误写成很大的数时长时间解码。</summary>
    internal const int MaximumSnapshotCount = 10_000;

    /// <summary>--width 与 --height 的上限。</summary>
    internal const int MaximumSnapshotSize = 16_384;

    private Command AddSnapshotCommand(CLIText text)
    {
        var snapshot = AddCommand("snapshot", text.String_Snapshot_Description);
        var input = AddArgument(snapshot, "input", text.String_Snapshot_Input);
        var output = AddOutput(snapshot, text.String_Snapshot_OutputOption);
        // 截图总要写出图片，-o 必填；不给 -o 时不像其他命令那样退回显示信息。
        _checks[output] = _checks[output] with { Required = true };
        var overwrite = AddOverwrite(snapshot);
        var at = new Option<string[]>("--at")
        {
            Description = text.String_Snapshot_AtOption,
            HelpName = "time",
            Arity = ArgumentArity.ZeroOrMore
        };
        snapshot.Options.Add(at);
        _checks.Add(at, (value => TryParseSnapshotTime(value, out _) ? null : text.String_Snapshot_InvalidTime(value), false, true));
        var count = AddValueOption(snapshot, "--count", text.String_Snapshot_CountOption, "N",
            value => TryParseSnapshotCount(value, out _) ? null : text.String_Snapshot_InvalidCount(value));
        var every = AddValueOption(snapshot, "--every", text.String_Snapshot_EveryOption, "seconds",
            value => TryParseSnapshotInterval(value, out _) ? null : text.String_Snapshot_InvalidEvery(value));
        var keyFrame = new Option<bool>("--keyframe") { Description = text.String_Snapshot_KeyFrameOption, Arity = ArgumentArity.Zero };
        snapshot.Options.Add(keyFrame);
        var format = AddValueOption(snapshot, "--image-format", text.String_Snapshot_ImageFormatOption, "png|jpg",
            value => TryParseImageFormat(value, out _) ? null
                : text.String_Arguments_InvalidValue(value, "--image-format", "png, jpg"));
        var quality = AddValueOption(snapshot, "--quality", text.String_Snapshot_QualityOption, "1-100",
            value => TryParseQuality(value, out _) ? null : text.String_Snapshot_InvalidQuality(value));
        var width = AddValueOption(snapshot, "--width", text.String_Snapshot_WidthOption, "pixels",
            value => TryParseSnapshotSize(value, out _) ? null : text.String_Snapshot_InvalidSize("--width", value));
        var height = AddValueOption(snapshot, "--height", text.String_Snapshot_HeightOption, "pixels",
            value => TryParseSnapshotSize(value, out _) ? null : text.String_Snapshot_InvalidSize("--height", value));
        var program = AddValueOption(snapshot, "--program", text.String_Snapshot_ProgramOption, "N",
            value => TryParseProgram(value, out _) ? null : text.String_Merge_InvalidProgram(value));
        var videoPid = AddValueOption(snapshot, "--video-pid", text.String_Snapshot_VideoPidOption, "PID",
            value => TryParsePid(value, out _) ? null : text.String_Merge_InvalidPid(value));
        _sectionedHelp.Add(snapshot);
        GroupOptions(OptionGroup.Output, output, overwrite);
        GroupOptions(OptionGroup.Frames, at, count, every, keyFrame);
        GroupOptions(OptionGroup.Image, format, quality, width, height);
        GroupOptions(OptionGroup.Tracks, program, videoPid);
        var ffmpegRoot = AddValueOption(snapshot, "--ffmpeg-root", text.String_Remux_FFmpegRootOption, "dir", _ => null);
        GroupOptions(OptionGroup.General, ffmpegRoot);
        _commandChecks.Add(snapshot, result =>
        {
            if (new Option[] { at, count, every }.Count(option => Given(result, option)) > 1)
                return text.String_Snapshot_TimeSource;
            if (Given(result, width) && Given(result, height))
                return text.String_Snapshot_WidthAndHeight;
            return Given(result, quality) && result.GetValue(format) == "png" ? text.String_Snapshot_QualityNeedsJpg : null;
        });
        snapshot.SetAction((result, token) => Commands.SnapshotAsync(text, result.GetValue(input)!, result.GetValue(output)!,
            new SnapshotRequest(
                (result.GetValue(at) ?? []).Select(value => TryParseSnapshotTime(value, out var seconds) ? seconds : 0).ToArray(),
                result.GetValue(count) is { } countText && TryParseSnapshotCount(countText, out var n) ? n : null,
                result.GetValue(every) is { } everyText && TryParseSnapshotInterval(everyText, out var step) ? step : null,
                result.GetValue(keyFrame)),
            result.GetValue(format) is { } formatText && TryParseImageFormat(formatText, out var imageFormat) ? imageFormat : null,
            result.GetValue(quality) is { } qualityText && TryParseQuality(qualityText, out var q) ? q : null,
            result.GetValue(width) is { } widthText && TryParseSnapshotSize(widthText, out var w) ? w : null,
            result.GetValue(height) is { } heightText && TryParseSnapshotSize(heightText, out var h) ? h : null,
            result.GetValue(program) is { } number && TryParseProgram(number, out var programNumber) ? programNumber : null,
            result.GetValue(videoPid) is { } pidText && TryParsePid(pidText, out var pid) ? pid : null,
            result.GetValue(ffmpegRoot), JsonResult, token, result.GetValue(overwrite)));
        return snapshot;
    }

    /// <summary>
    /// 截图时刻：十进制秒数，或 [时:]分:秒[.小数]（例如 01:02:03.500、12:30）；不受界面语言影响，不能为负。
    /// 写出小时时分钟须小于 60，秒总须小于 60。
    /// </summary>
    internal static bool TryParseSnapshotTime(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Split(':');
        if (parts.Length == 1)
            return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
                   double.IsFinite(seconds);
        if (parts.Length > 3 ||
            !double.TryParse(parts[^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var second) ||
            second >= 60 || parts[^1].Length == 0)
            return false;
        long hours = 0;
        if (!long.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) ||
            parts.Length == 3 && (minutes >= 60 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)))
            return false;
        seconds = hours * 3600.0 + minutes * 60.0 + second;
        return double.IsFinite(seconds);
    }

    internal static bool TryParseSnapshotCount(string value, out int count) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count) &&
        count is >= 1 and <= MaximumSnapshotCount;

    internal static bool TryParseSnapshotInterval(string value, out double seconds) =>
        double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds) &&
        double.IsFinite(seconds) && seconds > 0;

    internal static bool TryParseImageFormat(string value, out SnapshotImageFormat format)
    {
        format = value == "jpg" ? SnapshotImageFormat.Jpeg : SnapshotImageFormat.Png;
        return value is "png" or "jpg";
    }

    internal static bool TryParseQuality(string value, out int quality) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out quality) && quality is >= 1 and <= 100;

    internal static bool TryParseSnapshotSize(string value, out int size) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size) &&
        size is >= 1 and <= MaximumSnapshotSize;
}
