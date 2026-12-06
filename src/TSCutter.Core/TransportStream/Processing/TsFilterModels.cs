using System;
using System.Collections.Generic;

namespace TSCutter.Core.TransportStream.Processing;

/// <summary>按 PID 过滤写出的计划：显式选择、实际写出（含 PAT/PMT、PCR 与服务信息）及重建的节目表。</summary>
public sealed class TsFilterPlan
{
    public HashSet<int> ExplicitPids { get; } = [];
    public HashSet<int> EffectivePids { get; } = [];
    public HashSet<int> SelectedPrograms { get; } = [];
    public HashSet<int> PcrOnlyPids { get; } = [];
    public HashSet<int> ServiceInformationPids { get; } = [];
    public Dictionary<int, byte[]> PsiSections { get; } = [];
    public long EstimatedPacketCount { get; set; }

    /// <summary>自动加入服务信息 PID；按 PID 过滤写出时，录制后段才出现的服务信息 PID 也随之加入。</summary>
    public bool IncludeServiceInformation { get; set; }
}

public readonly record struct TsFilterProgress(
    long BytesProcessed,
    long FileSize,
    long BytesWritten,
    long PacketsWritten,
    double BytesPerSecond,
    TimeSpan Elapsed)
{
    public double Percent => FileSize > 0 ? BytesProcessed * 100.0 / FileSize : 0;
}

public sealed class TsFilterResult
{
    public required long BytesProcessed { get; init; }
    public required long BytesWritten { get; init; }
    public required long PacketsWritten { get; init; }
    public required TimeSpan Elapsed { get; init; }

    /// <summary>实际写出的 PID（按数值排序）；按 PID 过滤时提供，修复写出时为空。</summary>
    public IReadOnlyList<int> WrittenPids { get; init; } = [];

    /// <summary>写出期间曾由输出 PAT 列出的节目（随源中换表，按节目号排序）。</summary>
    public IReadOnlyList<int> Programs { get; init; } = [];

    /// <summary>实际写出、且只保留了 PCR 的 PID（节目的 PCR 位于未选择的 PID 上）。</summary>
    public IReadOnlyList<int> PcrOnlyPids { get; init; } = [];
}

public sealed class TsServiceFilterOutput
{
    public required int ServiceId { get; init; }
    public required string OutputPath { get; init; }
}

public sealed class TsServiceFilterBatchResult
{
    public required long BytesProcessed { get; init; }
    public required long BytesWritten { get; init; }
    public required long PacketsWritten { get; init; }
    public required int OutputCount { get; init; }
    public required TimeSpan Elapsed { get; init; }

    /// <summary>各输出的实际结果，顺序与请求的输出相同。</summary>
    public IReadOnlyList<TsServiceFilterOutputSummary> Outputs { get; init; } = [];
}

/// <summary>
/// 一个节目输出的实际结果：结束时生效的 PMT PID 与 PCR PID（0x1FFF 表示没有 PCR），导出期间曾按节目表路由的基本流，
/// 以及实际写出的 PID（均按数值排序）。
/// </summary>
public sealed record TsServiceFilterOutputSummary(int ServiceId, int PmtPid, int PcrPid, int[] StreamPids, int[] WrittenPids);
