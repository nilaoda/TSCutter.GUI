using System;
using System.Collections.Generic;
using System.IO;

namespace TSCutter.Core.IO;

/// <summary>
/// TS 输出文件的统一打开入口。导出流程可在当前异步上下文中接管输出（例如写出时重建音轨的输出流），
/// 未接管时按宿主规则（<see cref="MediaFileAccessHost"/>）直接打开。
/// </summary>
public static class TsOutputFiles
{
    /// <summary>接管输出的处理器；返回 null 表示当前上下文没有接管，按普通方式打开。</summary>
    public static Func<string, FileMode, FileAccess, FileShare, int, FileOptions, IEnumerable<string>?, FileStream?>? Interceptor
    {
        get;
        set;
    }

    public static FileStream Create(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize,
        FileOptions options, IEnumerable<string>? sources = null) =>
        Interceptor?.Invoke(path, mode, access, share, bufferSize, options, sources) ??
        MediaFileAccessHost.Current.OpenOutput(path, mode, access, share, bufferSize, options, sources);
}
