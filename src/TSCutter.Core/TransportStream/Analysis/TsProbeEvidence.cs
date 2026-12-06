using System.Collections.Generic;
using System.Linq;

namespace TSCutter.Core.TransportStream.Analysis;

/// <summary>探测窗口中的内容证据，不代表整份录制中 PID 始终保持相同状态。</summary>
public sealed class TsProbeEvidence
{
    internal TsProbeEvidence(TsScramblingResult summary, bool confirmed, HashSet<int> scrambled, HashSet<int> clearPes, bool knownContainer = false)
    {
        Summary = summary;
        HasContainerHeader = knownContainer;
        IsTransportStream = confirmed;
        ScrambledPids = scrambled;
        ClearPesPids = clearPes;
    }

    public TsScramblingResult Summary { get; }
    public bool IsTransportStream { get; }
    public bool HasContainerHeader { get; }
    public IReadOnlySet<int> ScrambledPids { get; }
    public IReadOnlySet<int> ClearPesPids { get; }
    public bool HasClearPes => ClearPesPids.Any(pid => !ScrambledPids.Contains(pid));
    public bool HasClearPesFor(int pid) => ClearPesPids.Contains(pid) && !ScrambledPids.Contains(pid);
}
