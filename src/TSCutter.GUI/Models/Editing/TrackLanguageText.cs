using System.Collections.Generic;
using System.Linq;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Models.Editing;

/// <summary>语言选择框中的一项；<see cref="Code"/> 为空表示没有指定语言。</summary>
public sealed record TrackLanguageOption(string Code, string Label)
{
    // 下拉框按键查找和读屏软件使用显示的名称。
    public override string ToString() => Label;
}

/// <summary>轨道语言代码在界面中的名称（使用当前界面语言）。</summary>
internal static class TrackLanguageText
{
    private static readonly string[] Codes =
    [
        "chi", "cmn", "yue", "eng", "jpn", "kor", "fre", "ger", "spa", "ita", "por", "rus", "ara", "hin", "tha", "vie", "ind", "may", "und"
    ];

    /// <summary>语言名称；没有对应名称的代码原样返回。</summary>
    public static string Name(string code)
    {
        var strings = LocalizationManager.Instance;
        return code switch
        {
            "" => strings.String_TsRemux_Language_None,
            "und" => strings.String_TsRemux_Language_Undetermined,
            "chi" => strings.String_TsRemux_Language_Chinese,
            "cmn" => strings.String_TsRemux_Language_Mandarin,
            "yue" => strings.String_TsRemux_Language_Cantonese,
            "eng" => strings.String_TsRemux_Language_English,
            "jpn" => strings.String_TsRemux_Language_Japanese,
            "kor" => strings.String_TsRemux_Language_Korean,
            "fre" => strings.String_TsRemux_Language_French,
            "ger" => strings.String_TsRemux_Language_German,
            "spa" => strings.String_TsRemux_Language_Spanish,
            "ita" => strings.String_TsRemux_Language_Italian,
            "por" => strings.String_TsRemux_Language_Portuguese,
            "rus" => strings.String_TsRemux_Language_Russian,
            "ara" => strings.String_TsRemux_Language_Arabic,
            "hin" => strings.String_TsRemux_Language_Hindi,
            "tha" => strings.String_TsRemux_Language_Thai,
            "vie" => strings.String_TsRemux_Language_Vietnamese,
            "ind" => strings.String_TsRemux_Language_Indonesian,
            "may" => strings.String_TsRemux_Language_Malay,
            _ => code
        };
    }

    /// <summary>名称后附代码，例如“粤语 (yue)”；没有对应名称时只有代码。</summary>
    public static string Label(string code)
    {
        var name = Name(code);
        return code.Length == 0 || name == code ? name : $"{name} ({code})";
    }

    /// <summary>
    /// 语言选择框的选项：第一项是 <paramref name="emptyText"/>，其后是常用语言，再列出 <paramref name="present"/> 中不常用的代码。
    /// </summary>
    public static IReadOnlyList<TrackLanguageOption> Options(IEnumerable<string> present, string emptyText) =>
    [
        new("", emptyText),
        .. Codes.Concat(present.Where(code => code.Length > 0).Except(Codes)).Select(code => new TrackLanguageOption(code, Label(code)))
    ];
}
