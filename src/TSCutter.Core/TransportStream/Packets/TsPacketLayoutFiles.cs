using System.Threading;
using TSCutter.Core.IO;

namespace TSCutter.Core.TransportStream.Packets;

/// <summary>按文件路径探测包布局。</summary>
public static class TsPacketLayoutFiles
{
    extension(TsPacketLayout)
    {
        /// <summary>经 <see cref="MediaFileUtil.OpenRead"/> 打开文件后探测，宿主的读取规则（如远程工作区限制）同样适用。</summary>
        public static TsPacketLayout Detect(string path, CancellationToken token = default, long startPosition = 0)
        {
            using var input = MediaFileUtil.OpenRead(path);
            return TsPacketLayout.Detect(input, token, startPosition);
        }
    }

    extension(TsPacketLayout layout)
    {
        /// <summary>与 <see cref="TsPacketLayout.EnsureSupported"/> 相同；保留桌面端原有的调用名称。</summary>
        public void RequireSupported(bool standardOnly = false) => layout.EnsureSupported(standardOnly);
    }
}
