using System;
using System.Collections.Generic;
using System.Linq;

namespace TSCutter.Core.Editing;

/// <summary>
/// 导出时为音轨与字幕轨指定的语言：键是源 PID（TS 来源）或流序号（其他来源），值是三个小写字母的语言代码。
/// 只包含指定了语言的轨道，其余轨道保持来源的语言；没有指定时为 null。
/// </summary>
public static class AudioTrackLanguages
{
    public static bool IsValid(IReadOnlyDictionary<int, string>? languages) => languages is null ||
        languages.Count <= 256 && languages.All(entry => entry.Key >= 0 &&
            IsCode(entry.Value));

    /// <summary>语言代码须是三个小写字母。</summary>
    public static bool IsCode(string? code) => code is { Length: 3 } && code.All(char.IsAsciiLetterLower);

    /// <summary>复制一份并按键排序，使相同的设置写出相同的工程内容；没有指定时返回 null。</summary>
    public static Dictionary<int, string>? Snapshot(IReadOnlyDictionary<int, string>? languages) =>
        languages is { Count: > 0 } ? new Dictionary<int, string>(languages.OrderBy(entry => entry.Key)) : null;
}
