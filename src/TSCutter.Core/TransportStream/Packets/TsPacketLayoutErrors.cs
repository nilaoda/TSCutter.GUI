using System;
using System.Globalization;
using System.IO;

namespace TSCutter.Core.TransportStream.Packets;

/// <summary>包布局不可用的稳定标识：支持状态和识别出的包长（未找到同步点时为 0）。</summary>
public readonly record struct TsPacketLayoutError(TsPacketLayoutSupport Support, int PacketSize);

/// <summary>
/// 包布局不可用时的异常。异常类型沿用 <see cref="InvalidDataException"/> 和 <see cref="NotSupportedException"/>，
/// 标识记录在 <see cref="Exception.Data"/> 中，宿主用 <see cref="TryGet"/> 取出后呈现自己的文案。
/// </summary>
public static class TsPacketLayoutErrors
{
    private const string SupportKey = "TSCutter.Core.PacketLayoutSupport";
    private const string PacketSizeKey = "TSCutter.Core.PacketSize";

    /// <summary>
    /// 未找到同步点时创建 <see cref="InvalidDataException"/>，包长不受支持时创建 <see cref="NotSupportedException"/>。
    /// <paramref name="message"/> 为空时使用 <see cref="DefaultMessage"/> 的英文说明。
    /// </summary>
    public static Exception Create(TsPacketLayoutSupport support, int packetSize, string? message = null)
    {
        message ??= MessageProvider?.Invoke(support, packetSize) ?? DefaultMessage(support, packetSize);
        Exception exception = support switch
        {
            TsPacketLayoutSupport.NoSync => new InvalidDataException(message),
            TsPacketLayoutSupport.Unsupported or TsPacketLayoutSupport.StandardOnly => new NotSupportedException(message),
            _ => throw new ArgumentOutOfRangeException(nameof(support))
        };
        exception.Data[SupportKey] = support;
        exception.Data[PacketSizeKey] = packetSize;
        return exception;
    }

    /// <summary>
    /// 宿主提供的说明文字（例如按界面语言）；为 null 或返回 null 时使用 <see cref="DefaultMessage"/>。
    /// 无论说明如何，异常都记录相同的标识，命令行等宿主仍可按标识呈现自己的文案。
    /// </summary>
    public static Func<TsPacketLayoutSupport, int, string?>? MessageProvider { get; set; }

    /// <summary>按已记录的标识重新创建异常，说明取自 <see cref="MessageProvider"/>。</summary>
    public static Exception Create(TsPacketLayoutError error) => Create(error.Support, error.PacketSize);

    /// <summary>读取 <see cref="Create"/> 记录的标识；其他异常返回 false。</summary>
    public static bool TryGet(Exception exception, out TsPacketLayoutError error)
    {
        if (exception.Data[SupportKey] is TsPacketLayoutSupport support && exception.Data[PacketSizeKey] is int packetSize)
        {
            error = new TsPacketLayoutError(support, packetSize);
            return true;
        }
        error = default;
        return false;
    }

    /// <summary>异常的默认英文说明，不随任何语言设置变化。</summary>
    public static string DefaultMessage(TsPacketLayoutSupport support, int packetSize) => support switch
    {
        TsPacketLayoutSupport.NoSync => "No valid TS packet layout was found.",
        TsPacketLayoutSupport.StandardOnly => string.Format(CultureInfo.InvariantCulture,
            "This tool currently supports only 188-byte TS packets; {0}-byte packets are not supported.", packetSize),
        TsPacketLayoutSupport.Unsupported => string.Format(CultureInfo.InvariantCulture,
            "Unsupported {0}-byte TS packets. Only 188-byte TS and 192-byte M2TS are supported.", packetSize),
        _ => throw new ArgumentOutOfRangeException(nameof(support))
    };
}
