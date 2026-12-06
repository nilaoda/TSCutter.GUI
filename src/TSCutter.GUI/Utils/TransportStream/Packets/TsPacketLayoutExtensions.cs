using System;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Utils.TransportStream.Packets;

/// <summary>以界面语言说明不可用的包布局；按路径探测与检查见共用库的 <see cref="TsPacketLayoutFiles"/>。</summary>
internal static class TsPacketLayoutExtensions
{
    /// <summary>界面显示的错误说明：共用库抛出的包布局异常改用界面语言，其他异常返回原说明。</summary>
    public static string DescribeError(Exception exception) =>
        TsPacketLayoutErrors.TryGet(exception, out var error) ? Localize(error).Message : exception.Message;

    /// <summary>以界面语言重建共用库抛出的包布局异常，异常类型、支持状态和包长保持不变。</summary>
    public static Exception Localize(TsPacketLayoutError error) =>
        TsPacketLayoutErrors.Create(error.Support, error.PacketSize, Describe(error.Support, error.PacketSize));

    internal static string Describe(TsPacketLayoutSupport support, int packetSize)
    {
        // 服务也可脱离界面运行；未注册本地化服务时使用共用库的英文说明。
        if (App.LocalizationService is null)
            return TsPacketLayoutErrors.DefaultMessage(support, packetSize);
        var strings = LocalizationManager.Instance;
        return support switch
        {
            TsPacketLayoutSupport.NoSync => strings.String_TsLayout_NoSync,
            TsPacketLayoutSupport.StandardOnly => string.Format(strings.String_TsLayout_StandardOnly, packetSize),
            _ => string.Format(strings.String_TsLayout_Unsupported, packetSize)
        };
    }
}
