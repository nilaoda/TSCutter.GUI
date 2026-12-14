using System;
using System.Collections.Generic;
using System.Linq;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Processing;

namespace TSCutter.Core.TransportStream.Psi;

/// <summary>生成单节目输出使用的 PAT、PMT 与 SDT section（含 CRC）。超过一个 section 的容量时抛出 <see cref="TsFilterException"/>。</summary>
public static class TsPsiSectionBuilder
{
    public readonly record struct PatProgram(int ProgramNumber, int PmtPid);
    public readonly record struct PmtStream(int Pid, TsStreamDefinition Definition);
    public readonly record struct SdtService(
        int ServiceId,
        byte[] Descriptors,
        bool EitSchedule,
        bool EitPresentFollowing,
        byte RunningStatus,
        bool FreeCaMode);

    public static byte[] BuildPat(int transportStreamId, byte version, IReadOnlyList<PatProgram> programs)
    {
        var sectionLength = 9 + programs.Count * 4;
        if (sectionLength > 1021)
            throw new TsFilterException(TsFilterErrorCode.PatTooLarge);

        var section = new byte[3 + sectionLength];
        section[0] = 0x00;
        section[1] = (byte)(0xB0 | (sectionLength >> 8));
        section[2] = (byte)sectionLength;
        section[3] = (byte)(transportStreamId >> 8);
        section[4] = (byte)transportStreamId;
        section[5] = (byte)(0xC1 | ((version & 0x1F) << 1));
        section[6] = 0;
        section[7] = 0;
        var offset = 8;
        foreach (var program in programs)
        {
            section[offset++] = (byte)(program.ProgramNumber >> 8);
            section[offset++] = (byte)program.ProgramNumber;
            section[offset++] = (byte)(0xE0 | (program.PmtPid >> 8));
            section[offset++] = (byte)program.PmtPid;
        }
        WriteCrc(section);
        return section;
    }

    public static byte[] BuildPmt(
        int programNumber,
        byte version,
        int pcrPid,
        ReadOnlySpan<byte> programDescriptors,
        IReadOnlyList<PmtStream> streams)
    {
        var sectionLength = 13 + programDescriptors.Length +
                            streams.Sum(item => 5 + item.Definition.Descriptors.Length);
        if (sectionLength > 1021)
            throw new TsFilterException(TsFilterErrorCode.PmtTooLarge, programNumber);

        var section = new byte[3 + sectionLength];
        section[0] = 0x02;
        section[1] = (byte)(0xB0 | (sectionLength >> 8));
        section[2] = (byte)sectionLength;
        section[3] = (byte)(programNumber >> 8);
        section[4] = (byte)programNumber;
        section[5] = (byte)(0xC1 | ((version & 0x1F) << 1));
        section[6] = 0;
        section[7] = 0;
        section[8] = (byte)(0xE0 | (pcrPid >> 8));
        section[9] = (byte)pcrPid;
        section[10] = (byte)(0xF0 | (programDescriptors.Length >> 8));
        section[11] = (byte)programDescriptors.Length;
        var offset = 12;
        programDescriptors.CopyTo(section.AsSpan(offset));
        offset += programDescriptors.Length;
        foreach (var stream in streams)
        {
            section[offset++] = stream.Definition.StreamType;
            section[offset++] = (byte)(0xE0 | (stream.Pid >> 8));
            section[offset++] = (byte)stream.Pid;
            section[offset++] = (byte)(0xF0 | (stream.Definition.Descriptors.Length >> 8));
            section[offset++] = (byte)stream.Definition.Descriptors.Length;
            stream.Definition.Descriptors.CopyTo(section, offset);
            offset += stream.Definition.Descriptors.Length;
        }
        WriteCrc(section);
        return section;
    }

    public static byte[] BuildSdt(
        int transportStreamId,
        byte version,
        int originalNetworkId,
        IReadOnlyList<SdtService> services)
    {
        var sectionLength = 12 + services.Sum(item => 5 + item.Descriptors.Length);
        if (sectionLength > 1021)
            throw new TsFilterException(TsFilterErrorCode.SdtTooLarge);

        var section = new byte[3 + sectionLength];
        section[0] = 0x42;
        section[1] = (byte)(0xF0 | (sectionLength >> 8));
        section[2] = (byte)sectionLength;
        section[3] = (byte)(transportStreamId >> 8);
        section[4] = (byte)transportStreamId;
        section[5] = (byte)(0xC1 | ((version & 0x1F) << 1));
        section[6] = 0;
        section[7] = 0;
        section[8] = (byte)(originalNetworkId >> 8);
        section[9] = (byte)originalNetworkId;
        section[10] = 0xFF;
        var offset = 11;
        foreach (var service in services)
        {
            section[offset++] = (byte)(service.ServiceId >> 8);
            section[offset++] = (byte)service.ServiceId;
            section[offset++] = (byte)(0xFC |
                                       (service.EitSchedule ? 0x02 : 0) |
                                       (service.EitPresentFollowing ? 0x01 : 0));
            section[offset++] = (byte)(((service.RunningStatus & 0x07) << 5) |
                                       (service.FreeCaMode ? 0x10 : 0) |
                                       (service.Descriptors.Length >> 8));
            section[offset++] = (byte)service.Descriptors.Length;
            service.Descriptors.CopyTo(section, offset);
            offset += service.Descriptors.Length;
        }
        WriteCrc(section);
        return section;
    }

    public static void WriteCrc(Span<byte> section) => TsPsiCrc.Write(section);

    public static bool HasValidCrc(ReadOnlySpan<byte> section) => TsPsiCrc.IsValid(section);

    /// <summary>只列出所选节目的 PAT，版本号在源 PAT 的基础上加 1。</summary>
    public static byte[] BuildPatSection(TsCheckResult catalog, IReadOnlySet<int> selectedPrograms)
    {
        var programs = catalog.Programs.Values
            .Where(item => selectedPrograms.Contains(item.ProgramNumber))
            .OrderBy(item => item.ProgramNumber)
            .Select(item => new PatProgram(item.ProgramNumber, item.PmtPid))
            .ToArray();
        return BuildPat(
            catalog.TransportStreamId,
            (byte)((catalog.PatVersion + 1) & 0x1F),
            programs);
    }

    /// <summary>只保留所选基本流的 PMT，版本号在源 PMT 的基础上加 1；节目没有 PCR PID 时写 0x1FFF。</summary>
    public static byte[] BuildPmtSection(TsCheckProgramSummary program, IReadOnlySet<int> selectedPids)
    {
        var streams = program.StreamDefinitions
            .Where(item => selectedPids.Contains(item.Key))
            .OrderBy(item => item.Key)
            .Select(item => new PmtStream(item.Key, item.Value))
            .ToArray();
        return BuildPmt(
            program.ProgramNumber,
            (byte)((program.PmtVersion + 1) & 0x1F),
            program.PcrPid >= 0 ? program.PcrPid : 0x1FFF,
            program.ProgramDescriptors,
            streams);
    }

    /// <summary>只描述一个服务的 SDT；源中没有该服务的描述时使用空描述和“运行中”状态。</summary>
    public static byte[] BuildSdtSection(TsCheckResult catalog, TsServiceSummary? service, int serviceId)
    {
        var descriptors = service?.Descriptors ?? [];
        return BuildSdt(
            catalog.TransportStreamId,
            (byte)(((service?.SdtVersion ?? 0) + 1) & 0x1F),
            service?.OriginalNetworkId ?? 0,
            [new SdtService(
                serviceId,
                descriptors,
                service?.EitSchedule == true,
                service?.EitPresentFollowing == true,
                service?.RunningStatus ?? 4,
                service?.FreeCaMode == true)]);
    }
}
