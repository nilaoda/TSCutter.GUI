using System;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>TS 过滤与节目筛选的错误类别；宿主按类别和参数呈现本地化说明。</summary>
public enum TsFilterErrorCode
{
    SameFile,
    SyncLost,
    PatTooLarge,
    PmtTooLarge,
    SdtTooLarge,
    DuplicateOutputPath,
    MissingProgram,
    OutputExists
}

public sealed class TsFilterException(TsFilterErrorCode code, params object[] arguments) : Exception
{
    public TsFilterErrorCode Code { get; } = code;
    public object[] Arguments { get; } = arguments;
}
