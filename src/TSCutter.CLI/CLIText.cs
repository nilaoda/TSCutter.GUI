using TSCutter.Core.TransportStream.Packets;

namespace TSCutter.CLI;

/// <summary>
/// 一次调用使用的文案。各条目由生成器从 Resources/Messages*.resx 生成为 String_&lt;领域&gt;_&lt;名称&gt; 成员：
/// 无占位符的条目是属性，含占位符的条目是固定参数个数、按固定区域格式化的方法。
/// 成员按实例所属语言返回译文，不经过线程文化，运行时也不读取资源。
/// </summary>
internal sealed partial class CLIText
{
    private static readonly CLIText[] Instances = [new(""), new("zh-Hans"), new("zh-Hant")];

    /// <summary>按 <see cref="CLILanguage"/> 的顺序对应英文默认资源、简体和繁体资源。</summary>
    internal static CLIText For(CLILanguage language) => Instances[(int)language];

    internal string LayoutError(TsPacketLayoutError error) => error.Support switch
    {
        TsPacketLayoutSupport.NoSync => String_Transport_Layout_NoSync,
        TsPacketLayoutSupport.StandardOnly => String_Transport_Layout_StandardOnly(error.PacketSize),
        _ => String_Transport_Layout_Unsupported(error.PacketSize)
    };
}
