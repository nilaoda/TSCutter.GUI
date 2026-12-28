using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TSCutter.Core.IO;
using TSCutter.Core.TransportStream.Analysis;
using TSCutter.Core.TransportStream.Packets;
using TSCutter.Core.TransportStream.Psi;

namespace TSCutter.Core.TransportStream.Processing;

internal sealed partial class TsRemuxEngine
{
    private const int PacketSize = TsStreamAnalyzer.PacketSize;
    private const int ReadBufferSize = PacketSize * 32_768;
    private const int MaxTransferTailBytes = PacketSize * 1_024;

    internal TsRemuxPlan BuildPlan(TsCheckResult catalog, TsRemuxConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        catalog.PacketLayout.RequireSupported(standardOnly: true);
        ArgumentNullException.ThrowIfNull(configuration);
        var selectedServices = configuration.Services.ToArray();
        if (selectedServices.Length == 0)
            throw new TsRemuxException(TsRemuxErrorCode.NoServiceSelected);

        var serviceIds = new HashSet<int>();
        var sourcePmtPids = new HashSet<int>();
        var targetPidSources = new Dictionary<int, int>();
        var sourcePidMap = new Dictionary<int, int>();
        var sourcePidServiceIds = new Dictionary<int, int>();
        var transferChoices = new Dictionary<int, TsRemuxTransferCharacteristic?>();
        var codecChoices = new Dictionary<int, TsRemuxStreamCodec?>();
        var fullPayloadSourcePids = new HashSet<int>();
        var pcrOnlySourcePids = new HashSet<int>();
        var serviceIdMap = new Dictionary<int, int>();
        var programs = new List<TsRemuxProgramPlan>(selectedServices.Length);

        void RegisterPid(int sourcePid, int outputPid)
        {
            ValidateOutputPid(sourcePid, outputPid);
            if (sourcePidMap.TryGetValue(sourcePid, out var existingOutput) && existingOutput != outputPid)
                throw new TsRemuxException(TsRemuxErrorCode.DuplicatePid, FormatPid(outputPid));
            if (targetPidSources.TryGetValue(outputPid, out var existingSource) && existingSource != sourcePid)
                throw new TsRemuxException(TsRemuxErrorCode.DuplicatePid, FormatPid(outputPid));
            sourcePidMap[sourcePid] = outputPid;
            targetPidSources[outputPid] = sourcePid;
        }

        foreach (var item in selectedServices)
        {
            if (!catalog.Programs.TryGetValue(item.SourceServiceId, out var sourceProgram))
                throw new TsRemuxException(TsRemuxErrorCode.MissingProgram, item.SourceServiceId);
            if (item.OutputServiceId is <= 0 or > ushort.MaxValue)
                throw new TsRemuxException(TsRemuxErrorCode.InvalidServiceId, item.OutputServiceId);
            if (!serviceIds.Add(item.OutputServiceId))
                throw new TsRemuxException(TsRemuxErrorCode.DuplicateServiceId, item.OutputServiceId);

            if (!sourcePmtPids.Add(sourceProgram.PmtPid))
                throw new TsRemuxException(TsRemuxErrorCode.SharedPmtPid, FormatPid(sourceProgram.PmtPid));
            RegisterPid(sourceProgram.PmtPid, item.OutputPmtPid);
            serviceIdMap[item.SourceServiceId] = item.OutputServiceId;

            var trackConfigurations = item.Tracks.ToDictionary(track => track.SourcePid);
            var streams = new List<TsRemuxStreamPlan>();
            foreach (var definition in sourceProgram.StreamDefinitions.OrderBy(track =>
                         trackConfigurations.TryGetValue(track.Key, out var configured) ? configured.Order : int.MaxValue))
            {
                if (!trackConfigurations.TryGetValue(definition.Key, out var track) || !track.Keep)
                    continue;
                RegisterPid(track.SourcePid, track.OutputPid);
                var outputDefinition = ChangeStreamCodec(definition.Value, track);
                if (!codecChoices.TryAdd(track.OutputPid, track.OutputCodec) &&
                    codecChoices[track.OutputPid] != track.OutputCodec)
                    throw new TsRemuxException(TsRemuxErrorCode.ConflictingStreamCodecs, FormatPid(track.SourcePid));
                var transfer = track.OutputTransferCharacteristic;
                if (transfer is { } value &&
                    (outputDefinition.StreamType != TsStreamTypes.Hevc || !Enum.IsDefined(value)))
                    throw new TsRemuxException(TsRemuxErrorCode.InvalidTransferCharacteristic, FormatPid(track.SourcePid));
                if (!transferChoices.TryAdd(track.OutputPid, transfer) && transferChoices[track.OutputPid] != transfer)
                    throw new TsRemuxException(TsRemuxErrorCode.ConflictingTransferCharacteristics, FormatPid(track.SourcePid));
                fullPayloadSourcePids.Add(track.SourcePid);
                sourcePidServiceIds.TryAdd(track.SourcePid, item.SourceServiceId);
                streams.Add(new TsRemuxStreamPlan
                {
                    SourcePid = track.SourcePid,
                    OutputPid = track.OutputPid,
                    Definition = new TsStreamDefinition
                    {
                        StreamType = outputDefinition.StreamType,
                        Descriptors = UpdateLanguageDescriptor(
                            outputDefinition.Descriptors, track.OutputLanguageCode)
                    },
                    OutputLanguageCode = track.OutputLanguageCode
                });
            }
            if (streams.Count == 0)
                throw new TsRemuxException(TsRemuxErrorCode.NoTrackSelected, item.SourceServiceId);

            var outputPcrPid = sourceProgram.PcrPid;
            if (sourceProgram.PcrPid != 0x1FFF)
            {
                if (sourceProgram.PcrPid < 0 ||
                    !trackConfigurations.TryGetValue(sourceProgram.PcrPid, out var pcrTrack))
                    throw new TsRemuxException(TsRemuxErrorCode.InvalidPid, FormatPid(sourceProgram.PcrPid));
                outputPcrPid = pcrTrack.OutputPid;
                RegisterPid(sourceProgram.PcrPid, outputPcrPid);
                if (!sourceProgram.StreamDefinitions.ContainsKey(sourceProgram.PcrPid) || !pcrTrack.Keep)
                    pcrOnlySourcePids.Add(sourceProgram.PcrPid);
            }

            catalog.Services.TryGetValue(item.SourceServiceId, out var sourceService);
            // SDT/PMT 中可能残留 CA 标记，甚至把 CA_PID 指向空包 PID；只有实际媒体负载被加扰时才拒绝。
            if (streams.Any(stream =>
                    catalog.Pids.TryGetValue(stream.SourcePid, out var summary) &&
                    summary.ScrambledPayloadPacketCount > 0))
                throw new TsRemuxException(TsRemuxErrorCode.EncryptedServiceUnsupported, item.SourceServiceId);

            programs.Add(new TsRemuxProgramPlan
            {
                SourceServiceId = item.SourceServiceId,
                OutputServiceId = item.OutputServiceId,
                SourcePmtPid = sourceProgram.PmtPid,
                OutputPmtPid = item.OutputPmtPid,
                SourcePcrPid = sourceProgram.PcrPid,
                OutputPcrPid = outputPcrPid,
                Streams = streams,
                ServiceDescriptors = BuildServiceDescriptors(sourceService, item),
                SourceService = sourceService
            });
        }

        var nextVersion = (byte)((catalog.PatVersion + 1) & 0x1F);
        var pat = BuildPat(
            catalog.TransportStreamId,
            nextVersion,
            programs.OrderBy(item => item.OutputServiceId)
                .Select(item => new TsPsiSectionBuilder.PatProgram(item.OutputServiceId, item.OutputPmtPid))
                .ToArray());
        var staticSections = new Dictionary<int, byte[]> { [0] = pat };
        foreach (var program in programs)
        {
            var source = catalog.Programs[program.SourceServiceId];
            staticSections[program.SourcePmtPid] = BuildPmt(
                program.OutputServiceId,
                (byte)((source.PmtVersion + 1) & 0x1F),
                program.OutputPcrPid,
                source.ProgramDescriptors,
                program.Streams.Select(stream =>
                    new TsPsiSectionBuilder.PmtStream(stream.OutputPid, stream.Definition)).ToArray());
        }

        var needsSdt = programs.Any(item => item.SourceService is not null || item.ServiceDescriptors.Length > 0);
        if (needsSdt)
        {
            var firstService = programs.Select(item => item.SourceService).FirstOrDefault(item => item is not null);
            var sdtVersion = (byte)(((firstService?.SdtVersion ?? 0) + 1) & 0x1F);
            // 丢弃 EPG 时输出没有 EIT，SDT 不能再声明任何服务带有 EIT。
            staticSections[0x0011] = BuildSdt(
                catalog.TransportStreamId,
                sdtVersion,
                firstService?.OriginalNetworkId ?? 0,
                programs.Select(program => new TsPsiSectionBuilder.SdtService(
                    program.OutputServiceId,
                    program.ServiceDescriptors,
                    configuration.KeepEpg && (program.SourceService?.EitSchedule ?? false),
                    configuration.KeepEpg && (program.SourceService?.EitPresentFollowing ?? false),
                    program.SourceService?.RunningStatus ?? 4,
                    program.SourceService?.FreeCaMode ?? false)).ToArray());
        }

        // 节目自己占用 SDT 的 PID 时，源中没有可替换的 SDT；输出仍占用时无法再写 SDT。
        if (needsSdt && (targetPidSources.ContainsKey(0x0011) || sourcePmtPids.Contains(0x0011)))
            throw new TsRemuxException(TsRemuxErrorCode.ServiceInformationPidInUse);
        var injectSdtAfterPat = needsSdt && !(catalog.Pids.ContainsKey(0x0011) &&
            TsStreamFilterService.IsServiceInformationPid(0x0011, catalog.Programs.Values));
        if (injectSdtAfterPat && configuration.OutputMode == TsRemuxOutputMode.PreservePacketCount)
            throw new TsRemuxException(TsRemuxErrorCode.MetadataRequiresServiceInformationSlots);
        var preserveEitPackets = configuration.OutputMode == TsRemuxOutputMode.PreservePacketCount &&
                                 configuration.KeepEpg;
        if (preserveEitPackets &&
            (programs.Count != catalog.Programs.Count ||
             programs.Any(item => item.OutputServiceId != item.SourceServiceId)))
        {
            throw new TsRemuxException(TsRemuxErrorCode.PreserveEpgRequiresUnchangedServices);
        }

        return new TsRemuxPlan
        {
            Catalog = catalog,
            OutputMode = configuration.OutputMode,
            KeepEpg = configuration.KeepEpg,
            Programs = programs,
            SourcePidMap = sourcePidMap,
            SourcePidServiceIds = sourcePidServiceIds,
            TransferCharacteristicsByOutputPid = transferChoices.Where(pair => pair.Value.HasValue)
                .ToDictionary(pair => pair.Key, pair => pair.Value!.Value),
            FullPayloadSourcePids = fullPayloadSourcePids,
            PcrOnlySourcePids = pcrOnlySourcePids,
            StaticSectionsBySourcePid = staticSections,
            ServiceIdMap = serviceIdMap,
            NeedsSdt = needsSdt,
            InjectSdtAfterPat = injectSdtAfterPat,
            PreserveEitPackets = preserveEitPackets
        };
    }

    private static byte[] BuildPat(
        int transportStreamId,
        byte version,
        IReadOnlyList<TsPsiSectionBuilder.PatProgram> programs)
    {
        try
        {
            return TsPsiSectionBuilder.BuildPat(transportStreamId, version, programs);
        }
        catch (TsFilterException exception) when (exception.Code == TsFilterErrorCode.PatTooLarge)
        {
            throw new TsRemuxException(TsRemuxErrorCode.PatTooLarge);
        }
    }

    private static byte[] BuildPmt(
        int programNumber,
        byte version,
        int pcrPid,
        ReadOnlySpan<byte> programDescriptors,
        IReadOnlyList<TsPsiSectionBuilder.PmtStream> streams)
    {
        try
        {
            return TsPsiSectionBuilder.BuildPmt(
                programNumber, version, pcrPid, programDescriptors, streams);
        }
        catch (TsFilterException exception) when (exception.Code == TsFilterErrorCode.PmtTooLarge)
        {
            throw new TsRemuxException(TsRemuxErrorCode.PmtTooLarge, programNumber);
        }
    }

    internal static bool TryNormalizeLanguage(string language, out string code)
    {
        code = language.Trim().ToLowerInvariant();
        return code.Length == 0 || code.Length == 3 && code.All(character => character is >= 'a' and <= 'z');
    }

    private static byte[] UpdateLanguageDescriptor(byte[] descriptors, string? language)
    {
        if (language is null)
            return descriptors;
        if (!TryNormalizeLanguage(language, out var code))
            throw new TsRemuxException(TsRemuxErrorCode.InvalidLanguage, language);

        var output = new List<byte>(descriptors.Length + 6);
        var replaced = false;
        var offset = 0;
        while (offset + 2 <= descriptors.Length)
        {
            var tag = descriptors[offset];
            var length = descriptors[offset + 1];
            if (offset + 2 + length > descriptors.Length)
                break;
            var entrySize = tag switch { 0x56 => 5, 0x59 => 8, _ => 0 };
            if (tag == 0x0A && length >= 3)
            {
                if (code.Length != 0)
                {
                    output.Add(tag);
                    output.Add((byte)Math.Max(4, (int)length));
                    WriteCode(code);
                    if (length == 3)
                        output.Add(0);
                    for (var index = 5; index < length + 2; index++)
                        output.Add(descriptors[offset + index]);
                }
                replaced = true;
            }
            else if (entrySize > 0 && length > 0 && length % entrySize == 0)
            {
                // DVB 字幕和图文电视的语言字段与页号同处一个 descriptor，清空语言时以 und 保留结构。
                output.Add(tag);
                output.Add(length);
                for (var entry = 0; entry < length; entry += entrySize)
                {
                    WriteCode(code.Length > 0 ? code : "und");
                    for (var index = 3; index < entrySize; index++)
                        output.Add(descriptors[offset + 2 + entry + index]);
                }
                replaced = true;
            }
            else
            {
                for (var index = 0; index < length + 2; index++)
                    output.Add(descriptors[offset + index]);
            }
            offset += length + 2;
        }
        if (!replaced && code.Length != 0)
        {
            output.Add(0x0A);
            output.Add(4);
            WriteCode(code);
            output.Add(0);
        }
        // 把可能损坏的尾部留在新描述符之后。
        for (; offset < descriptors.Length; offset++)
            output.Add(descriptors[offset]);
        return output.ToArray();

        void WriteCode(string value)
        {
            output.Add((byte)value[0]);
            output.Add((byte)value[1]);
            output.Add((byte)value[2]);
        }
    }

    private static byte[] BuildSdt(
        int transportStreamId,
        byte version,
        int originalNetworkId,
        IReadOnlyList<TsPsiSectionBuilder.SdtService> services)
    {
        try
        {
            return TsPsiSectionBuilder.BuildSdt(
                transportStreamId, version, originalNetworkId, services);
        }
        catch (TsFilterException exception) when (exception.Code == TsFilterErrorCode.SdtTooLarge)
        {
            throw new TsRemuxException(TsRemuxErrorCode.SdtTooLarge);
        }
    }

    internal static async Task<TsRemuxResult> WriteAsync(
        string sourcePath,
        string outputPath,
        TsRemuxPlan plan,
        IMediaFileAccess fileAccess,
        IProgress<TsRemuxProgress>? progress,
        CancellationToken cancellationToken,
        ITsRemuxPacketEditor? transferEditor = null)
    {
        var inputBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + PacketSize);
        var outputBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize + PacketSize * 16);
        var packetScratch = new byte[PacketSize];
        var psiContinuity = new int[8192];
        Array.Fill(psiContinuity, -1);
        var eitAssembler = plan.KeepEpg && !plan.PreserveEitPackets ? new TsPsiSectionAssembler() : null;
        var eitState = eitAssembler is null
            ? null
            : new EitRewriteState(plan, outputBuffer, psiContinuity);
        var preserveSectionStates = plan.OutputMode == TsRemuxOutputMode.PreservePacketCount
            ? plan.StaticSectionsBySourcePid.ToDictionary(
                item => item.Key,
                item => new SectionSlotState(item.Value))
            : null;
        var sourceTables = new SourceTableMonitor(plan);
        var sourcePrograms = plan.Catalog.Programs.Values;
        var mediaOnSdtPid = sourcePrograms.Any(program => program.PmtPid != 0x0011 && program.Uses(0x0011));
        var mediaOnEitPid = sourcePrograms.Any(program => program.Uses(0x0012));
        var mediaOnClockPid = sourcePrograms.Any(program => program.Uses(0x0014));
        var stopwatch = Stopwatch.StartNew();
        var lastProgressTicks = 0L;
        var buffered = 0;
        var outputLength = 0;
        var scannedOutputLength = 0;
        var bytesProcessed = Math.Max(0, plan.Catalog.SyncOffset);
        var bytesWritten = 0L;
        var packetsWritten = 0L;
        var continuityErrors = 0L;
        var transportErrors = 0L;
        var validator = new ContinuityValidator();
        var outputOpened = false;

        try
        {
            await using var input = MediaFileUtil.OpenRead(
                sourcePath,
                ReadBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            cancellationToken.ThrowIfCancellationRequested();
            var output = fileAccess.OpenOutput(
                outputPath, transferEditor is null ? FileMode.Create : FileMode.CreateNew,
                FileAccess.Write, FileShare.None, transferEditor is null ? ReadBufferSize : 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan, sources: [sourcePath]);
            outputOpened = true;
            await using (output.ConfigureAwait(false))
            {
                // 使用应用层缓冲批量写入。仅当待改写的数据跨过保留范围时，才回写已落盘字节。
                var outputHandle = transferEditor is null ? null : output.SafeFileHandle;
                input.Position = Math.Max(0, plan.Catalog.SyncOffset);

                void PatchTransferByte(long position, byte value)
                {
                    if (position >= bytesWritten)
                        outputBuffer[(int)(position - bytesWritten)] = value;
                    else
                        RandomAccess.Write(outputHandle!, [value], position);
                }

                Action<long, byte>? patchTransferByte = transferEditor is null ? null : PatchTransferByte;

                async ValueTask FlushAsync(bool complete = false)
                {
                    validator.Process(outputBuffer.AsSpan(scannedOutputLength, outputLength - scannedOutputLength),
                        bytesWritten + scannedOutputLength, transferEditor, patchTransferByte, cancellationToken);
                    var writableLength = outputLength;
                    if (transferEditor is not null)
                    {
                        if (complete)
                        {
                            transferEditor.Complete(patchTransferByte!);
                        }
                        else
                        {
                            // 保留仍可能被修改的尾部整包，避免常见的跨批次 NAL 触发随机写入。
                            var pendingOffset = Math.Clamp(transferEditor.FirstPendingPosition - bytesWritten, 0, outputLength);
                            var firstPendingPacket = (int)(pendingOffset / PacketSize * PacketSize);
                            writableLength = Math.Max(firstPendingPacket, outputLength - MaxTransferTailBytes);
                        }
                    }
                    if (writableLength > 0)
                    {
                        await output.WriteAsync(outputBuffer.AsMemory(0, writableLength), cancellationToken)
                            .ConfigureAwait(false);
                        bytesWritten += writableLength;
                        outputLength -= writableLength;
                        if (outputLength > 0)
                            outputBuffer.AsSpan(writableLength, outputLength).CopyTo(outputBuffer);
                    }
                    scannedOutputLength = outputLength;
                }

                async ValueTask WritePacketAsync(byte[] source, int sourceOffset)
                {
                    if (outputLength + PacketSize > outputBuffer.Length)
                        await FlushAsync().ConfigureAwait(false);
                    source.AsSpan(sourceOffset, PacketSize).CopyTo(outputBuffer.AsSpan(outputLength, PacketSize));
                    outputLength += PacketSize;
                    packetsWritten++;
                }

                async ValueTask WriteNullPacketAsync()
                {
                    packetScratch.AsSpan().Fill(0xFF);
                    packetScratch[0] = 0x47;
                    packetScratch[1] = 0x1F;
                    packetScratch[2] = 0xFF;
                    packetScratch[3] = 0x10;
                    await WritePacketAsync(packetScratch, 0).ConfigureAwait(false);
                }

                async ValueTask WriteSectionAsync(int targetPid, byte[] section)
                {
                    if (psiContinuity[targetPid] < 0)
                        psiContinuity[targetPid] = 0;
                    var offset = 0;
                    var first = true;
                    while (offset < section.Length)
                    {
                        packetScratch.AsSpan().Fill(0xFF);
                        packetScratch[0] = 0x47;
                        packetScratch[1] = (byte)((first ? 0x40 : 0) | ((targetPid >> 8) & 0x1F));
                        packetScratch[2] = (byte)targetPid;
                        packetScratch[3] = (byte)(0x10 | psiContinuity[targetPid]);
                        psiContinuity[targetPid] = (psiContinuity[targetPid] + 1) & 0x0F;
                        var payloadOffset = 4;
                        if (first)
                            packetScratch[payloadOffset++] = 0;
                        var length = Math.Min(PacketSize - payloadOffset, section.Length - offset);
                        section.AsSpan(offset, length).CopyTo(packetScratch.AsSpan(payloadOffset));
                        offset += length;
                        await WritePacketAsync(packetScratch, 0).ConfigureAwait(false);
                        first = false;
                    }
                }

                async ValueTask WriteSectionSlotAsync(
                    int sourcePid,
                    int targetPid,
                    bool payloadStart,
                    SectionSlotState state)
                {
                    if (payloadStart)
                    {
                        if (state.IsIncomplete)
                            throw new TsRemuxException(TsRemuxErrorCode.InsufficientPsiPacketSlots, FormatPid(sourcePid));
                        state.Start();
                    }
                    if (!state.IsActive)
                    {
                        await WriteNullPacketAsync().ConfigureAwait(false);
                        return;
                    }

                    if (psiContinuity[targetPid] < 0)
                        psiContinuity[targetPid] = 0;
                    packetScratch.AsSpan().Fill(0xFF);
                    packetScratch[0] = 0x47;
                    packetScratch[1] = (byte)((state.IsFirstPacket ? 0x40 : 0) | ((targetPid >> 8) & 0x1F));
                    packetScratch[2] = (byte)targetPid;
                    packetScratch[3] = (byte)(0x10 | psiContinuity[targetPid]);
                    psiContinuity[targetPid] = (psiContinuity[targetPid] + 1) & 0x0F;
                    var payloadOffset = 4;
                    if (state.IsFirstPacket)
                        packetScratch[payloadOffset++] = 0;
                    var length = Math.Min(PacketSize - payloadOffset, state.RemainingLength);
                    state.CopyNext(packetScratch.AsSpan(payloadOffset, length));
                    await WritePacketAsync(packetScratch, 0).ConfigureAwait(false);
                }

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = await input.ReadAsync(inputBuffer.AsMemory(buffered, ReadBufferSize), cancellationToken)
                        .ConfigureAwait(false);
                    if (read == 0)
                        break;
                    buffered += read;
                    var completeLength = buffered / PacketSize * PacketSize;
                    for (var offset = 0; offset < completeLength; offset += PacketSize)
                    {
                        if ((offset & 0x3FFFF) == 0)
                            cancellationToken.ThrowIfCancellationRequested();
                        var packet = inputBuffer.AsSpan(offset, PacketSize);
                        if (!TsPacketParser.TryParse(packet, out var info))
                            throw new TsRemuxException(TsRemuxErrorCode.SyncLost, bytesProcessed + offset);

                        // 探测只读取文件前部，因此输出阶段再次检查整个文件，防止后段才出现的真实加扰被漏掉。
                        if (!info.TransportError && info.HasPayload && info.ScramblingControl >= 2 &&
                            plan.FullPayloadSourcePids.Contains(info.Pid))
                        {
                            throw new TsRemuxException(
                                TsRemuxErrorCode.EncryptedServiceUnsupported,
                                plan.SourcePidServiceIds.GetValueOrDefault(info.Pid));
                        }

                        // 编辑计划按探测时的节目表固定路由与输出表；之后生效的表与之不符时继续写出会丢轨或写出错误引用。
                        sourceTables.Observe(packet, info.Pid, bytesProcessed + offset);

                        var wrote = false;
                        if ((info.Pid != 0x0011 || !mediaOnSdtPid) &&
                            plan.StaticSectionsBySourcePid.TryGetValue(info.Pid, out var staticSection))
                        {
                            var targetPid = info.Pid == 0
                                ? 0
                                : plan.SourcePidMap.TryGetValue(info.Pid, out var mapped) ? mapped : info.Pid;
                            if (preserveSectionStates is not null)
                            {
                                await WriteSectionSlotAsync(
                                    info.Pid, targetPid, info.PayloadStart, preserveSectionStates[info.Pid])
                                    .ConfigureAwait(false);
                                wrote = true;
                            }
                            else if (info.PayloadStart)
                            {
                                await WriteSectionAsync(targetPid, staticSection).ConfigureAwait(false);
                                if (info.Pid == 0 && plan.InjectSdtAfterPat &&
                                    plan.StaticSectionsBySourcePid.TryGetValue(0x0011, out var injectedSdt))
                                {
                                    await WriteSectionAsync(0x0011, injectedSdt).ConfigureAwait(false);
                                }
                                wrote = true;
                            }
                        }
                        else if (info.Pid == 0x0012 && !mediaOnEitPid && plan.PreserveEitPackets)
                        {
                            await WritePacketAsync(inputBuffer, offset).ConfigureAwait(false);
                            wrote = true;
                        }
                        else if (info.Pid == 0x0012 && !mediaOnEitPid && eitAssembler is not null && eitState is not null)
                        {
                            if (info.HasPayload)
                            {
                                // 一个输入包最多只含少量 EIT section；预留固定空间后，回调只写内存，
                                // 避免在 section 回调中同步访问磁盘或为每个 EIT 分配新数组。
                                if (outputBuffer.Length - outputLength < EitRewriteState.RequiredOutputCapacity)
                                    await FlushAsync().ConfigureAwait(false);
                                eitState.OutputLength = outputLength;
                                eitState.PacketsWritten = packetsWritten;
                                eitState.WroteSection = false;
                                eitAssembler.Push(
                                    inputBuffer.AsSpan(offset + info.PayloadOffset, PacketSize - info.PayloadOffset),
                                    info.PayloadStart,
                                    ref eitState, WriteEitSection);
                                outputLength = eitState.OutputLength;
                                packetsWritten = eitState.PacketsWritten;
                                wrote = eitState.WroteSection;
                            }
                        }
                        else if (info.Pid == 0x0014 && !mediaOnClockPid)
                        {
                            await WritePacketAsync(inputBuffer, offset).ConfigureAwait(false);
                            wrote = true;
                        }
                        else if (plan.FullPayloadSourcePids.Contains(info.Pid))
                        {
                            packet.CopyTo(packetScratch);
                            RewritePid(packetScratch, plan.SourcePidMap[info.Pid]);
                            await WritePacketAsync(packetScratch, 0).ConfigureAwait(false);
                            wrote = true;
                        }
                        else if (plan.PcrOnlySourcePids.Contains(info.Pid) && info.HasPcr && !info.TransportError)
                        {
                            var targetPid = plan.SourcePidMap[info.Pid];
                            BuildPcrOnlyPacket(packet, packetScratch, targetPid, 0);
                            await WritePacketAsync(packetScratch, 0).ConfigureAwait(false);
                            wrote = true;
                        }

                        if (!wrote && plan.OutputMode == TsRemuxOutputMode.PreservePacketCount)
                            await WriteNullPacketAsync().ConfigureAwait(false);
                    }

                    bytesProcessed += completeLength;
                    buffered -= completeLength;
                    if (buffered > 0)
                        inputBuffer.AsSpan(completeLength, buffered).CopyTo(inputBuffer);

                    if (stopwatch.ElapsedTicks - lastProgressTicks >= Stopwatch.Frequency / 10)
                    {
                        lastProgressTicks = stopwatch.ElapsedTicks;
                        progress?.Report(new TsRemuxProgress(
                            Math.Min(bytesProcessed, plan.Catalog.FileSize), plan.Catalog.FileSize,
                            bytesWritten + outputLength, packetsWritten,
                            Math.Max(0, bytesProcessed - plan.Catalog.SyncOffset) /
                            Math.Max(0.001, stopwatch.Elapsed.TotalSeconds), stopwatch.Elapsed));
                    }
                }
                if (preserveSectionStates is not null)
                {
                    foreach (var item in preserveSectionStates)
                    {
                        if (item.Value.IsIncomplete)
                            throw new TsRemuxException(TsRemuxErrorCode.InsufficientPsiPacketSlots, FormatPid(item.Key));
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                await FlushAsync(complete: true).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                continuityErrors = validator.ContinuityErrors;
                transportErrors = validator.TransportErrors;
            }

            var result = new TsRemuxResult
            {
                BytesProcessed = Math.Min(bytesProcessed, plan.Catalog.FileSize),
                BytesWritten = bytesWritten,
                PacketsWritten = packetsWritten,
                ContinuityErrors = continuityErrors,
                TransportErrors = transportErrors,
                Elapsed = stopwatch.Elapsed
            };
            progress?.Report(new TsRemuxProgress(
                result.BytesProcessed, plan.Catalog.FileSize, result.BytesWritten, result.PacketsWritten,
                Math.Max(0, result.BytesProcessed - plan.Catalog.SyncOffset) /
                Math.Max(0.001, result.Elapsed.TotalSeconds), result.Elapsed));
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            if (outputOpened)
                DiscardFailedOutput(fileAccess, outputPath);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inputBuffer);
            ArrayPool<byte>.Shared.Return(outputBuffer);
        }
    }

    private static void WriteEitSection(Span<byte> section, ref EitRewriteState state)
    {
        if (!TryRewriteEitSection(section, state.Plan))
            return;
        const int targetPid = 0x0012;
        if (state.Continuity[targetPid] < 0)
            state.Continuity[targetPid] = 0;
        var sectionOffset = 0;
        var first = true;
        while (sectionOffset < section.Length)
        {
            var packet = state.OutputBuffer.AsSpan(state.OutputLength, PacketSize);
            packet.Fill(0xFF);
            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | ((targetPid >> 8) & 0x1F));
            packet[2] = (byte)targetPid;
            packet[3] = (byte)(0x10 | state.Continuity[targetPid]);
            state.Continuity[targetPid] = (state.Continuity[targetPid] + 1) & 0x0F;
            var payloadOffset = 4;
            if (first)
                packet[payloadOffset++] = 0;
            var length = Math.Min(PacketSize - payloadOffset, section.Length - sectionOffset);
            section.Slice(sectionOffset, length).CopyTo(packet[payloadOffset..]);
            sectionOffset += length;
            state.OutputLength += PacketSize;
            state.PacketsWritten++;
            first = false;
        }
        state.WroteSection = true;
    }

    private static bool TryRewriteEitSection(Span<byte> section, TsRemuxPlan plan)
    {
        if (section.Length < 14 || section[0] != 0x4E && section[0] is < 0x50 or > 0x5F ||
            ((section[8] << 8) | section[9]) != plan.Catalog.TransportStreamId ||
            !TsPsiSectionBuilder.HasValidCrc(section))
            return false;
        var serviceId = (section[3] << 8) | section[4];
        if (!plan.ServiceIdMap.TryGetValue(serviceId, out var outputServiceId))
            return false;
        section[3] = (byte)(outputServiceId >> 8);
        section[4] = (byte)outputServiceId;
        TsPsiSectionBuilder.WriteCrc(section);
        return true;
    }

    private static byte[] BuildServiceDescriptors(
        TsServiceSummary? source,
        TsRemuxServiceConfiguration configuration)
    {
        var sourceDescriptors = source?.Descriptors ?? [];
        var sourceHasDescriptor = TryFindServiceDescriptor(
            sourceDescriptors, out var sourceServiceType, out var sourceProvider, out var sourceName);
        var outputServiceType = configuration.OutputServiceType ??
                                (sourceHasDescriptor && sourceServiceType > 0 ? sourceServiceType : (byte)0x01);
        var unchanged = configuration.WriteServiceName == (sourceHasDescriptor && sourceName.Length > 0) &&
                        configuration.WriteProviderName == (sourceHasDescriptor && sourceProvider.Length > 0) &&
                        (!configuration.WriteServiceName || configuration.ServiceName == sourceName) &&
                        (!configuration.WriteProviderName || configuration.ProviderName == sourceProvider) &&
                        (configuration.OutputServiceType is null || outputServiceType == sourceServiceType);
        if (unchanged)
            return sourceDescriptors;

        var output = new List<byte>(sourceDescriptors.Length + 64);
        var malformedTailOffset = -1;
        for (var offset = 0; offset + 2 <= sourceDescriptors.Length;)
        {
            var length = sourceDescriptors[offset + 1];
            if (offset + 2 + length > sourceDescriptors.Length)
            {
                malformedTailOffset = offset;
                break;
            }
            if (sourceDescriptors[offset] != 0x48)
            {
                for (var index = 0; index < 2 + length; index++)
                    output.Add(sourceDescriptors[offset + index]);
            }
            offset += 2 + length;
        }

        if (configuration.OutputServiceType is not null ||
            configuration.WriteServiceName || configuration.WriteProviderName)
        {
            var provider = configuration.WriteProviderName
                ? TsDvbTextCodec.Encode(configuration.ProviderName)
                : [];
            var name = configuration.WriteServiceName
                ? TsDvbTextCodec.Encode(configuration.ServiceName)
                : [];
            var bodyLength = 3 + provider.Length + name.Length;
            if (bodyLength > byte.MaxValue)
                throw new TsRemuxException(TsRemuxErrorCode.SdtTooLarge);
            output.Add(0x48);
            output.Add((byte)bodyLength);
            output.Add(outputServiceType);
            output.Add((byte)provider.Length);
            output.AddRange(provider);
            output.Add((byte)name.Length);
            output.AddRange(name);
        }
        if (malformedTailOffset >= 0)
        {
            // 损坏尾部放在新 service_descriptor 之后：既保留厂商原始数据，也避免解析器
            // 在抵达用户新写入的名称和提供商之前就因非法长度停止。
            for (var index = malformedTailOffset; index < sourceDescriptors.Length; index++)
                output.Add(sourceDescriptors[index]);
        }
        return output.ToArray();
    }

    internal static bool TryFindServiceDescriptor(
        ReadOnlySpan<byte> descriptors,
        out byte serviceType,
        out string provider,
        out string name)
    {
        serviceType = 0;
        provider = string.Empty;
        name = string.Empty;
        for (var offset = 0; offset + 2 <= descriptors.Length;)
        {
            var tag = descriptors[offset];
            var length = descriptors[offset + 1];
            if (offset + 2 + length > descriptors.Length)
                return false;
            if (tag == 0x48 && length >= 3)
            {
                var body = descriptors.Slice(offset + 2, length);
                serviceType = body[0];
                var providerLength = body[1];
                if (2 + providerLength >= body.Length)
                    return false;
                provider = TsDvbTextCodec.Decode(body.Slice(2, providerLength));
                var nameLengthOffset = 2 + providerLength;
                var nameLength = body[nameLengthOffset];
                if (nameLengthOffset + 1 + nameLength <= body.Length)
                    name = TsDvbTextCodec.Decode(body.Slice(nameLengthOffset + 1, nameLength));
                return true;
            }
            offset += 2 + length;
        }
        return false;
    }

    private static void BuildPcrOnlyPacket(
        ReadOnlySpan<byte> source,
        Span<byte> target,
        int targetPid,
        byte continuityCounter)
    {
        target.Fill(0xFF);
        target[0] = 0x47;
        target[1] = (byte)((targetPid >> 8) & 0x1F);
        target[2] = (byte)targetPid;
        // adaptation-only 包不消耗连续计数器；固定计数可避免删去媒体负载后产生人为 CC 跳变。
        target[3] = (byte)(0x20 | (continuityCounter & 0x0F));
        target[4] = 183;
        var adaptationLength = source[4];
        source.Slice(5, adaptationLength).CopyTo(target[5..]);
    }

    private static void RewritePid(Span<byte> packet, int targetPid)
    {
        packet[1] = (byte)((packet[1] & 0xE0) | ((targetPid >> 8) & 0x1F));
        packet[2] = (byte)targetPid;
    }

    internal static bool IsEditablePid(int pid) => pid is >= 0x0020 and <= 0x1FFE;

    /// <summary>可作为修改对象的源 PID：不按 DVB 分配 PID 的录像会使用 0x0010–0x001F。</summary>
    internal static bool IsProgramPid(int pid) => pid is >= 0x0010 and <= 0x1FFE;

    // 源中已在使用的保留 PID 可以保持不变，但不能把其他 PID 改到保留范围。
    private static void ValidateOutputPid(int sourcePid, int pid)
    {
        if (!IsEditablePid(pid) && !(pid == sourcePid && IsProgramPid(pid)))
            throw new TsRemuxException(TsRemuxErrorCode.InvalidPid, FormatPid(pid));
    }

    private static string FormatPid(int pid) => pid is >= 0 and <= 0x1FFF ? $"0x{pid:X4}" : pid.ToString();

    internal static void DiscardFailedOutput(IMediaFileAccess fileAccess, string path)
    {
        try
        {
            fileAccess.DiscardOutput(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败不覆盖原始异常。
        }
    }

    /// <summary>
    /// 写出时跟踪源中当前生效的 PAT 与 PMT。PAT 的各 section 收齐后才生效，section 可以跨包。
    /// 与编辑计划依据的节目清单比较，不一致时抛出 <see cref="TsRemuxErrorCode.ProgramTableChanged"/>。
    /// 比较源表内容而不是版本号：重复广播、只换版本号或 CRC 的表不算变化；已删除节目的变化、已删除轨道的消失或改类型不影响输出，也不算。
    /// 已删除轨道改用新 PID 时，新 PID 与其他新出现的基本流一样算作新增。
    /// 保留轨道的描述符按计划中的语言修改后与计划写出的比较，用户改动的语言、PID 与节目号不会被当作源表变化。
    /// </summary>
    private sealed class SourceTableMonitor
    {
        private readonly TsRemuxPlan _plan;
        private readonly TsProgramTableTracker _tracker;
        private readonly Dictionary<int, TsRemuxProgramPlan> _programsByPmtPid;
        // 源中已有与计划一致的 PAT 生效，以及 PMT 已与计划一致过的源节目。
        private readonly HashSet<int> _matchedPrograms = [];
        private bool _patMatched;

        public SourceTableMonitor(TsRemuxPlan plan)
        {
            _plan = plan;
            _tracker = new TsProgramTableTracker(plan.Catalog);
            _programsByPmtPid = plan.Programs.ToDictionary(program => program.SourcePmtPid);
        }

        public void Observe(ReadOnlySpan<byte> packet, int pid, long offset)
        {
            if (!_tracker.IsTablePid(pid) || !_tracker.Observe(packet))
                return;
            TsRemuxProgramPlan? program = null;
            var change = pid == 0 ? CheckPat(offset) : CheckPmt(pid, offset, out program);
            if (change is null)
            {
                if (pid == 0)
                    _patMatched = true;
                else if (program is not null)
                    _matchedPrograms.Add(program.SourceServiceId);
                return;
            }
            change = change with
            {
                IsFirstTable = pid == 0 ? !_patMatched : !_matchedPrograms.Contains(change.ProgramNumber)
            };
            throw new TsRemuxException(TsRemuxErrorCode.ProgramTableChanged, change.ProgramNumber, offset)
            {
                TableChange = change
            };
        }

        private TsRemuxTableChange? CheckPat(long offset)
        {
            foreach (var program in _plan.Programs)
            {
                var number = program.SourceServiceId;
                if (!_tracker.Programs.TryGetValue(number, out var current))
                    return new TsRemuxTableChange(number, TsRemuxTableChangeKind.ProgramRemoved, offset);
                if (current.PmtPid != program.SourcePmtPid)
                {
                    return new TsRemuxTableChange(number, TsRemuxTableChangeKind.PmtPidChanged, offset,
                        program.SourcePmtPid, current.PmtPid);
                }
            }
            // 清单之外的节目不在计划中，它的轨道会被整体丢弃；清单中未保留的节目是用户删除的，不受影响。
            foreach (var (number, current) in _tracker.Programs.OrderBy(item => item.Key))
            {
                if (!_plan.Catalog.Programs.ContainsKey(number))
                    return new TsRemuxTableChange(number, TsRemuxTableChangeKind.ProgramAdded, offset, current.PmtPid);
            }
            return null;
        }

        private TsRemuxTableChange? CheckPmt(int pid, long offset, out TsRemuxProgramPlan? matched)
        {
            matched = null;
            if (!_programsByPmtPid.TryGetValue(pid, out var program) ||
                !_tracker.Programs.TryGetValue(program.SourceServiceId, out var current) || current.PmtPid != pid)
                return null;
            matched = program;
            var number = program.SourceServiceId;
            var source = _plan.Catalog.Programs[number];

            var added = current.StreamDefinitions.Keys
                .Where(item => !source.StreamDefinitions.ContainsKey(item)).Order().ToArray();
            foreach (var stream in program.Streams)
            {
                if (current.StreamDefinitions.ContainsKey(stream.SourcePid))
                    continue;
                var type = source.StreamDefinitions[stream.SourcePid].StreamType;
                foreach (var candidate in added)
                {
                    if (current.StreamDefinitions[candidate].StreamType == type)
                    {
                        return new TsRemuxTableChange(number, TsRemuxTableChangeKind.StreamPidChanged, offset,
                            stream.SourcePid, candidate, type, type);
                    }
                }
                return new TsRemuxTableChange(number, TsRemuxTableChangeKind.StreamRemoved, offset,
                    stream.SourcePid, StreamType: type);
            }
            foreach (var stream in program.Streams)
            {
                var type = current.StreamDefinitions[stream.SourcePid].StreamType;
                var sourceType = source.StreamDefinitions[stream.SourcePid].StreamType;
                if (type != sourceType)
                {
                    return new TsRemuxTableChange(number, TsRemuxTableChangeKind.StreamTypeChanged, offset,
                        stream.SourcePid, StreamType: sourceType, NewStreamType: type);
                }
            }
            if (added.Length > 0)
            {
                return new TsRemuxTableChange(number, TsRemuxTableChangeKind.StreamAdded, offset,
                    added[0], NewStreamType: current.StreamDefinitions[added[0]].StreamType);
            }
            if (current.PcrPid != program.SourcePcrPid)
            {
                return new TsRemuxTableChange(number, TsRemuxTableChangeKind.PcrPidChanged, offset,
                    program.SourcePcrPid, current.PcrPid);
            }
            if (!current.ProgramDescriptors.AsSpan().SequenceEqual(source.ProgramDescriptors))
                return new TsRemuxTableChange(number, TsRemuxTableChangeKind.ProgramDescriptorsChanged, offset);
            foreach (var stream in program.Streams)
            {
                var descriptors = UpdateLanguageDescriptor(
                    current.StreamDefinitions[stream.SourcePid].Descriptors, stream.OutputLanguageCode);
                var sourceDescriptors = UpdateLanguageDescriptor(
                    source.StreamDefinitions[stream.SourcePid].Descriptors, stream.OutputLanguageCode);
                if (!descriptors.AsSpan().SequenceEqual(sourceDescriptors))
                {
                    return new TsRemuxTableChange(number, TsRemuxTableChangeKind.StreamDescriptorsChanged, offset,
                        stream.SourcePid);
                }
            }
            return null;
        }
    }

    private sealed class SectionSlotState(byte[] section)
    {
        private int _offset = section.Length;

        public bool IsActive => _offset < section.Length;
        public bool IsIncomplete => _offset > 0 && _offset < section.Length;
        public bool IsFirstPacket => _offset == 0;
        public int RemainingLength => section.Length - _offset;

        public void Start() => _offset = 0;

        public void CopyNext(Span<byte> destination)
        {
            section.AsSpan(_offset, destination.Length).CopyTo(destination);
            _offset += destination.Length;
        }
    }

    private sealed class EitRewriteState(
        TsRemuxPlan plan,
        byte[] outputBuffer,
        int[] continuity)
    {
        // 单个 PSI section 最多占 23 包；额外空间用于同一输入包中紧随其后的短 section。
        public const int RequiredOutputCapacity = PacketSize * 48;
        public TsRemuxPlan Plan { get; } = plan;
        public byte[] OutputBuffer { get; } = outputBuffer;
        public int[] Continuity { get; } = continuity;
        public int OutputLength { get; set; }
        public long PacketsWritten { get; set; }
        public bool WroteSection { get; set; }
    }

    private sealed class ContinuityValidator
    {
        private readonly int[] _lastCounters = new int[8192];
        private readonly bool[] _hasCounter = new bool[8192];
        public long ContinuityErrors { get; private set; }
        public long TransportErrors { get; private set; }

        public void Process(ReadOnlySpan<byte> packets, long batchStart, ITsRemuxPacketEditor? editor,
            Action<long, byte>? patch, CancellationToken cancellationToken)
        {
            for (var offset = 0; offset < packets.Length; offset += PacketSize)
            {
                if ((offset & 0xFFFF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                var packet = packets.Slice(offset, PacketSize);
                var info = TsPacketParser.Parse(packet);
                editor?.ProcessPacket(packets, offset, info, batchStart, patch!);
                if (!info.IsValid)
                    continue;
                if (info.TransportError)
                {
                    TransportErrors++;
                    // TEI 包的 PID/CC 也可能不可靠，不能让它成为连续性基线或制造级联误报。
                    _hasCounter[info.Pid] = false;
                    continue;
                }
                if (!info.HasPayload || info.Pid == 0x1FFF || info.Discontinuity)
                {
                    if (info.Discontinuity)
                        _hasCounter[info.Pid] = false;
                    continue;
                }
                if (_hasCounter[info.Pid] && info.ContinuityCounter != ((_lastCounters[info.Pid] + 1) & 0x0F) &&
                    info.ContinuityCounter != _lastCounters[info.Pid])
                {
                    ContinuityErrors++;
                }
                _hasCounter[info.Pid] = true;
                _lastCounters[info.Pid] = info.ContinuityCounter;
            }
            editor?.EndBatch(packets, batchStart);
        }
    }
}

internal interface ITsRemuxPacketEditor
{
    long FirstPendingPosition { get; }
    void ProcessPacket(ReadOnlySpan<byte> packets, int offset, TsPacketInfo info, long batchStart, Action<long, byte> patch);
    void EndBatch(ReadOnlySpan<byte> packets, long batchStart);
    void Complete(Action<long, byte> patch);
}
