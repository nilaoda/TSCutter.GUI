using System;
using System.IO;
using System.Linq;

namespace TSCutter.FFmpeg;

/// <summary>识别写入时磁盘已满或配额用尽的异常（含 FFmpeg 返回的 ENOSPC）。</summary>
public static class DiskFullErrors
{
    internal const int FFmpegNoSpace = -28;

    /// <summary>异常（含内部异常）中是否有磁盘已满或磁盘配额用尽的写入错误。</summary>
    public static bool IsDiskFull(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++)
        {
            switch (exception)
            {
                case AggregateException aggregate:
                    return aggregate.InnerExceptions.Any(IsDiskFull);
                case IOException io when IsDiskFullCode(io.HResult):
                case FFmpegException { ErrorCode: FFmpegNoSpace }:
                    return true;
            }
            exception = exception.InnerException;
        }
        return false;
    }

    private static bool IsDiskFullCode(int hresult)
    {
        if (OperatingSystem.IsWindows())
            // ERROR_DISK_FULL、ERROR_HANDLE_DISK_FULL、ERROR_DISK_QUOTA_EXCEEDED。
            return hresult is unchecked((int)0x80070070) or unchecked((int)0x80070027) or unchecked((int)0x8007050F);
        // 其他系统的 IOException 以 errno 作为 HResult：ENOSPC 为 28，EDQUOT 在 macOS 为 69、Linux 为 122。
        return hresult == 28 || hresult == (OperatingSystem.IsMacOS() ? 69 : 122);
    }
}
