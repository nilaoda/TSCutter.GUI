using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TSCutter.CLI;

/// <summary>remux 的一条输入轨道：来源编号（-i 出现的顺序，从 0 开始）与该来源的原始 FFmpeg 流索引。</summary>
internal readonly record struct TrackId(int Source, int Index)
{
    public string Text => string.Create(CultureInfo.InvariantCulture, $"{Source}:{Index}");
}

/// <summary>逐轨设置的属性。</summary>
internal enum TrackProperty
{
    Language,
    Title,
    Delay,
    Default,
    Forced
}

/// <summary>一条逐轨设置：选项名、属性、轨道与已规范化的取值（语言为小写三字母或空串，延迟为毫秒数，标记为 yes/no）。</summary>
internal sealed record TrackSetting(string Option, TrackProperty Property, TrackId Track, string Value);

/// <summary>
/// remux 的选轨与逐轨设置。<see cref="Tracks"/> 为 null 表示没有给 --track：单来源沿用默认选轨，多来源只查看可选轨道。
/// 设置绑定到输入轨道，与选项在命令行上的位置无关。
/// </summary>
internal sealed record RemuxSelection(IReadOnlyList<TrackId>? Tracks, IReadOnlyList<TrackSetting> Settings)
{
    /// <summary>
    /// 按参数本身能确定的规则检查并建立选择：省略来源编号只用于单来源，来源编号须在 -i 的个数之内，
    /// 同一轨道不能映射两次，设置须针对已选的轨道（给了 --track 时），同一轨道的同一属性只能设置一次。
    /// 轨道是否存在、可否选择要读取来源后才能判断，由 remux 检查。有问题时返回 null 并给出诊断；
    /// 写法本身无效的取值已由各选项的检查报告，此时返回 null 而不重复给出诊断。
    /// </summary>
    public static RemuxSelection? Create(CLIText text, int inputCount, IReadOnlyList<string>? tracks,
        IReadOnlyList<(string Option, TrackProperty Property, string Value)> settings, out string? error)
    {
        error = null;
        string? problem = null;

        TrackId? Resolve((int? Source, int Index) track, string written)
        {
            if (track.Source is null && inputCount != 1)
            {
                problem = text.String_Remux_TrackNeedsSource(written,
                    string.Create(CultureInfo.InvariantCulture, $"0:{track.Index}"));
                return null;
            }
            var id = new TrackId(track.Source ?? 0, track.Index);
            if (id.Source >= inputCount)
            {
                problem = text.String_Remux_InvalidSource(written, inputCount);
                return null;
            }
            return id;
        }

        List<TrackId>? selected = null;
        if (tracks is not null)
        {
            selected = [];
            foreach (var written in tracks)
            {
                if (!CLICommands.TryParseTrackReference(written, out var reference) || Resolve(reference, written) is not { } id)
                {
                    error = problem;
                    return null;
                }
                if (selected.Contains(id))
                {
                    error = text.String_Remux_DuplicateTrack(id.Text);
                    return null;
                }
                selected.Add(id);
            }
        }

        var parsed = new List<TrackSetting>();
        foreach (var (option, property, written) in settings)
        {
            if (!CLICommands.TryParseTrackSetting(written, property, out var reference, out var value) ||
                Resolve(reference, written[..written.IndexOf('=')]) is not { } id)
            {
                error = problem;
                return null;
            }
            // 多来源没有 --track 时还没有映射，任何设置都针对未选的轨道。
            if (selected is not null ? !selected.Contains(id) : inputCount > 1)
            {
                error = text.String_Remux_SettingUnselected(option, id.Text);
                return null;
            }
            if (parsed.Any(item => item.Track == id && item.Property == property))
            {
                error = text.String_Remux_DuplicateSetting(option, id.Text);
                return null;
            }
            parsed.Add(new TrackSetting(option, property, id, value));
        }
        return new RemuxSelection(selected, parsed);
    }
}
