using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Models.TransportStream.Processing;
using TSCutter.GUI.Services.TransportStream.Analysis;
using TSCutter.GUI.Services.TransportStream.Processing;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Tests.TransportStream.Processing;

[Collection("Media file access")]
public sealed class TsRemuxServiceTests
{
    [Theory]
    [InlineData(TsRemuxStreamCodec.DvbSubtitle, "5908656E671000070009")]
    [InlineData(TsRemuxStreamCodec.DvbTeletext, "5605656E671123")]
    public void SubtitleEditsRequirePageInformationAndKeepExistingEntries(TsRemuxStreamCodec codec, string descriptor)
    {
        var catalog = CreateCatalog();
        var engine = new TsRemuxEngine();
        var error = Assert.Throws<TsRemuxException>(() => engine.BuildPlan(catalog, CreateConfiguration(audioCodec: codec)));
        Assert.Equal(TsRemuxErrorCode.MissingSubtitlePage, error.Code);
        var page = codec == TsRemuxStreamCodec.DvbSubtitle
            ? new TsRemuxSubtitlePage(7, 9) : new TsRemuxSubtitlePage(0x123, 0);
        var plan = engine.BuildPlan(catalog, CreateConfiguration(audioCodec: codec, subtitlePage: page, audioLanguage: "eng"));
        var output = plan.Programs[0].Streams.Single(track => track.SourcePid == AudioPid).Definition;
        Assert.Equal(TsStreamTypes.PrivateData, output.StreamType);
        Assert.Equal(Convert.FromHexString(descriptor), output.Descriptors);
        Assert.True(TsStreamCodecDetector.MatchesDeclaration(output, codec));

        var original = Convert.FromHexString(descriptor);
        original[5] = codec == TsRemuxStreamCodec.DvbSubtitle ? (byte)0x20 : (byte)0x29;
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = TsStreamTypes.Mpeg1Audio, Descriptors = [0x6A, 1, 0, .. original]
        };
        plan = engine.BuildPlan(catalog, CreateConfiguration(audioCodec: codec));
        Assert.Equal(original, plan.Programs[0].Streams.Single(track => track.SourcePid == AudioPid).Definition.Descriptors);
    }

    [Theory]
    [InlineData(TsRemuxStreamCodec.Ac3, 0x06, 0x6A)]
    [InlineData(TsRemuxStreamCodec.Eac3, 0x06, 0x7A)]
    [InlineData(TsRemuxStreamCodec.Av3a, 0xD5, 0x05)]
    public void CodecDeclarationsReplaceConflictingDescriptorsAndKeepTrackMetadata(
        TsRemuxStreamCodec codec, byte streamType, byte descriptorTag)
    {
        var catalog = CreateCatalog();
        byte[] metadata = [0x52, 1, 7, 0x0A, 4, (byte)'e', (byte)'n', (byte)'g', 0,
            0x05, 4, (byte)'T', (byte)'E', (byte)'S', (byte)'T', 0x99, 1, 0x42];
        byte[] sourceDescriptors = [0x6A, 1, 0, 0x7A, 1, 0, 0x05, 4, (byte)'A', (byte)'C', (byte)'-', (byte)'3',
            0x05, 4, (byte)'A', (byte)'C', (byte)'-', (byte)'4',
            0x05, 4, (byte)'D', (byte)'R', (byte)'A', (byte)'1', 0x7F, 2, 0x15, 0,
            0x59, 8, (byte)'e', (byte)'n', (byte)'g', 0x10, 0, 1, 0, 1, .. metadata];
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = 0x03, Descriptors = sourceDescriptors
        };
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioCodec: codec));
        var audio = plan.Programs[0].Streams.Single(stream => stream.SourcePid == AudioPid).Definition;
        Assert.Equal(streamType, audio.StreamType);
        Assert.Equal(metadata, audio.Descriptors[..metadata.Length]);
        Assert.Equal(descriptorTag, audio.Descriptors[metadata.Length]);
        Assert.Equal(sourceDescriptors, catalog.Programs[1].StreamDefinitions[AudioPid].Descriptors);
        if (codec == TsRemuxStreamCodec.Av3a)
            Assert.Equal([0x05, 4, (byte)'a', (byte)'v', (byte)'3', (byte)'a'], audio.Descriptors[metadata.Length..]);
        else
            Assert.Equal([descriptorTag, 1, 0], audio.Descriptors[metadata.Length..]);
    }

    [Theory]
    [InlineData(TsRemuxOutputMode.Compact)]
    [InlineData(TsRemuxOutputMode.PreservePacketCount)]
    public async Task CodecEditsRewriteRepeatedTablesAndKeepMediaPayload(TsRemuxOutputMode mode)
    {
        var head = CreateHead();
        byte[][] tail = [CreatePsiPacket(SourcePmtPid, BuildPmt(1)),
            CreatePayloadPacket(VideoPid, 1), CreatePayloadPacket(AudioPid, 1)];
        var (error, output) = await RemuxAfterProbeAsync(head, tail,
            CreateConfiguration(audioCodec: TsRemuxStreamCodec.Ac3, outputMode: mode));
        Assert.Null(error);
        var result = await AnalyzeAsync(output, includeServiceMetadata: false);
        var audio = result.Programs[1].StreamDefinitions[AudioPid];
        Assert.Equal(TsStreamTypes.PrivateData, audio.StreamType);
        Assert.Equal([0x6A, 1, 0], audio.Descriptors);
        var expected = head.Concat(tail).Where(packet => TsPacketParser.Parse(packet).Pid is VideoPid or AudioPid);
        var actual = SplitPackets(output).Where(packet => TsPacketParser.Parse(packet).Pid is VideoPid or AudioPid);
        Assert.Equal(expected.SelectMany(packet => packet[4..]), actual.SelectMany(packet => packet[4..]));
        if (mode == TsRemuxOutputMode.PreservePacketCount)
            Assert.Equal((head.Length + tail.Length) * TsPacket.Size, output.Length);
    }

    [Theory]
    [InlineData(false, TsRemuxTableChangeKind.StreamTypeChanged)]
    [InlineData(true, TsRemuxTableChangeKind.StreamDescriptorsChanged)]
    public async Task CodecEditsStillDetectChangesToTheSourceTables(bool descriptors, TsRemuxTableChangeKind kind)
    {
        var changed = descriptors
            ? BuildPmt(1, audioDescriptors: [0x6A, 1, 0])
            : BuildPmt(1, audioType: TsStreamTypes.Aac);
        var (error, _) = await RemuxAfterProbeAsync(CreateHead(),
            [CreatePsiPacket(SourcePmtPid, changed), CreatePayloadPacket(AudioPid, 1)],
            CreateConfiguration(audioCodec: TsRemuxStreamCodec.Ac3));
        Assert.NotNull(error);
        Assert.Equal(TsRemuxErrorCode.ProgramTableChanged, error.Code);
        Assert.Equal(kind, error.TableChange!.Kind);
        if (!descriptors)
            Assert.Equal(0x03, error.TableChange.StreamType);
    }

    [Fact]
    public void SharedPidsRequireTheSameOutputCodec()
    {
        var catalog = CreateCatalog();
        var second = new TsCheckProgramSummary { ProgramNumber = 2, PmtPid = 0x110, PcrPid = VideoPid, PmtVersion = 0 };
        foreach (var (pid, definition) in catalog.Programs[1].StreamDefinitions)
        {
            second.StreamDefinitions[pid] = definition;
            second.Streams[pid] = definition.StreamType;
        }
        catalog.Programs[2] = second;
        var firstConfiguration = CreateConfiguration(audioCodec: TsRemuxStreamCodec.Ac3).Services[0];
        var secondConfiguration = CreateConfiguration(sourceServiceId: 2, outputServiceId: 2, outputPmtPid: 0x110,
            audioCodec: TsRemuxStreamCodec.Av3a).Services[0];
        var error = Assert.Throws<TsRemuxException>(() => new TsRemuxEngine().BuildPlan(catalog,
            new TsRemuxConfiguration { Services = [firstConfiguration, secondConfiguration] }));
        Assert.Equal(TsRemuxErrorCode.ConflictingStreamCodecs, error.Code);
    }

    [Theory]
    [InlineData(false, TsRemuxErrorCode.InvalidStreamCodec)]
    [InlineData(true, TsRemuxErrorCode.InvalidStreamDescriptors)]
    public void InvalidCodecEditsAreRejectedBeforeWriting(bool malformedDescriptors, TsRemuxErrorCode code)
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = 0x03, Descriptors = malformedDescriptors ? [0x6A, 4, 0] : []
        };
        var codec = malformedDescriptors ? TsRemuxStreamCodec.Ac3 : (TsRemuxStreamCodec)0xFF;
        var error = Assert.Throws<TsRemuxException>(() =>
            new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioCodec: codec)));
        Assert.Equal(code, error.Code);
    }

    private const int SourcePmtPid = 0x0100;
    private const int VideoPid = 0x0101;
    private const int AudioPid = 0x0102;
    private static readonly byte[] HlgSps = Convert.FromHexString(
        "4201010220000003008000000300000300B4A001E020021C4D8DB59242362AE5525E5CCD42448241000003000100000300323F8B1280");

    [Fact]
    public void MissingServiceMetadataIsNotGeneratedByDefault()
    {
        var catalog = CreateCatalog();
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration());

        Assert.False(plan.NeedsSdt);
        Assert.DoesNotContain(0x0011, plan.StaticSectionsBySourcePid.Keys);
    }

    [Fact]
    public void ExistingServiceDescriptorIsPreservedByteForByte()
    {
        var descriptors = BuildServiceDescriptor("Provider", "Service");
        var catalog = CreateCatalog(descriptors);
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(
            writeServiceName: true,
            serviceName: "Service",
            writeProviderName: true,
            providerName: "Provider"));

        Assert.Equal(descriptors, Assert.Single(plan.Programs).ServiceDescriptors);
    }

    [Fact]
    public void MissingProviderIsOnlyAddedWhenExplicitlyEnabled()
    {
        var catalog = CreateCatalog();
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(
            writeServiceName: true,
            serviceName: "Service"));

        var descriptors = Assert.Single(plan.Programs).ServiceDescriptors;
        Assert.True(TsRemuxEngine.TryFindServiceDescriptor(
            descriptors, out _, out var provider, out var name));
        Assert.Equal(string.Empty, provider);
        Assert.Equal("Service", name);
    }

    [Fact]
    public void ServiceTypeCanBeChangedThroughTheServiceDescriptor()
    {
        var catalog = CreateCatalog(BuildServiceDescriptor("Provider", "Service"));
        var configuration = CreateConfiguration(
            writeServiceName: true,
            serviceName: "Service",
            writeProviderName: true,
            providerName: "Provider",
            outputServiceType: 0x02);

        var plan = new TsRemuxEngine().BuildPlan(catalog, configuration);

        Assert.True(TsRemuxEngine.TryFindServiceDescriptor(
            Assert.Single(plan.Programs).ServiceDescriptors,
            out var serviceType, out _, out _));
        Assert.Equal(0x02, serviceType);
    }

    [Fact]
    public void ExplicitServiceTypeCreatesMetadataWhenSourceDescriptorIsMissing()
    {
        var plan = new TsRemuxEngine().BuildPlan(CreateCatalog(), CreateConfiguration(outputServiceType: 0x02));

        Assert.True(TsRemuxEngine.TryFindServiceDescriptor(
            Assert.Single(plan.Programs).ServiceDescriptors,
            out var serviceType, out var provider, out var name));
        Assert.Equal(0x02, serviceType);
        Assert.Empty(provider);
        Assert.Empty(name);
    }

    [Fact]
    public void EditingServiceMetadataPreservesMalformedDescriptorTail()
    {
        byte[] malformedTail = [0x99, 0x05, 0x01];
        var descriptors = BuildServiceDescriptor("Provider", "Service").Concat(malformedTail).ToArray();
        var catalog = CreateCatalog(descriptors);

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(
            writeServiceName: true,
            serviceName: "Renamed",
            writeProviderName: true,
            providerName: "Provider"));

        var output = Assert.Single(plan.Programs).ServiceDescriptors;
        Assert.True(output.AsSpan().IndexOf(malformedTail) >= 0);
        Assert.True(TsRemuxEngine.TryFindServiceDescriptor(output, out _, out _, out var name));
        Assert.Equal("Renamed", name);
    }

    [Fact]
    public void RemovingPcrCarrierKeepsClockAsPcrOnlyPid()
    {
        var catalog = CreateCatalog();
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(
            keepVideo: false,
            videoOutputPid: 0x0201,
            audioOutputPid: 0x0202));

        Assert.Contains(VideoPid, plan.PcrOnlySourcePids);
        Assert.DoesNotContain(VideoPid, plan.FullPayloadSourcePids);
        Assert.Equal(0x0201, Assert.Single(plan.Programs).OutputPcrPid);
    }

    [Fact]
    public void PmtCaDescriptorWithoutScrambledPacketsIsAllowed()
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].ProgramDescriptors = [0x09, 0x04, 0x01, 0x00, 0xE1, 0x10];

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration());

        Assert.Single(plan.Programs);
    }

    [Fact]
    public void SdtFreeCaFlagWithoutScrambledPacketsIsAllowed()
    {
        var catalog = CreateCatalog(BuildServiceDescriptor("Provider", "Service"));
        catalog.Services[1].FreeCaMode = true;

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration());

        Assert.Single(plan.Programs);
    }

    [Fact]
    public void ScrambledSelectedMediaPacketsAreRejected()
    {
        var catalog = CreateCatalog();
        catalog.Pids[AudioPid].ScrambledPayloadPacketCount = 1;

        var exception = Assert.Throws<TsRemuxException>(() =>
            new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration()));

        Assert.Equal(TsRemuxErrorCode.EncryptedServiceUnsupported, exception.Code);
    }

    [Fact]
    public void ScrambledPacketsOnRemovedPcrCarrierAreAllowed()
    {
        var catalog = CreateCatalog();
        catalog.Pids[VideoPid].ScrambledPayloadPacketCount = 1;

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(keepVideo: false));

        Assert.Contains(VideoPid, plan.PcrOnlySourcePids);
    }

    [Fact]
    public void AProgramWithoutPcrKeepsTheNullPcrReference()
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].PcrPid = 0x1FFF;

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration());

        Assert.Equal(0x1FFF, Assert.Single(plan.Programs).OutputPcrPid);
        Assert.DoesNotContain(0x1FFF, plan.SourcePidMap.Keys);
        Assert.Empty(plan.PcrOnlySourcePids);
    }

    [Fact]
    public void DuplicateTargetPidIsRejectedGlobally()
    {
        var catalog = CreateCatalog();

        var exception = Assert.Throws<TsRemuxException>(() => new TsRemuxEngine().BuildPlan(
            catalog,
            CreateConfiguration(audioOutputPid: VideoPid)));

        Assert.Equal(TsRemuxErrorCode.DuplicatePid, exception.Code);
    }

    [Fact]
    public void ExistingLanguageDescriptorIsReplacedWithoutChangingOtherDescriptors()
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = 0x03,
            Descriptors = [0x52, 0x01, 0x07, 0x0A, 0x04, (byte)'e', (byte)'n', (byte)'g', 0x02]
        };

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioLanguage: "jpn"));

        var audio = Assert.Single(Assert.Single(plan.Programs).Streams, item => item.SourcePid == AudioPid);
        Assert.Equal([0x52, 0x01, 0x07, 0x0A, 0x04, (byte)'j', (byte)'p', (byte)'n', 0x02],
            audio.Definition.Descriptors);
    }

    [Fact]
    public void MissingLanguageDescriptorIsAppended()
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = 0x03,
            Descriptors = [0x52, 0x01, 0x07]
        };

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioLanguage: "chi"));

        var audio = Assert.Single(Assert.Single(plan.Programs).Streams, item => item.SourcePid == AudioPid);
        Assert.Equal([0x52, 0x01, 0x07, 0x0A, 0x04, (byte)'c', (byte)'h', (byte)'i', 0],
            audio.Definition.Descriptors);
    }

    [Fact]
    public void EmptyLanguageRemovesOnlyLanguageDescriptor()
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = 0x03,
            Descriptors = [0x52, 0x01, 0x07, 0x0A, 0x03, (byte)'e', (byte)'n', (byte)'g']
        };

        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioLanguage: string.Empty));

        var audio = Assert.Single(Assert.Single(plan.Programs).Streams, item => item.SourcePid == AudioPid);
        Assert.Equal([0x52, 0x01, 0x07], audio.Definition.Descriptors);
    }

    [Theory]
    [InlineData("jpn", "jpn")]
    [InlineData("", "und")]
    public void EditingDvbSubtitleLanguageKeepsPageIdentifiers(string requested, string expected)
    {
        var catalog = CreateCatalog();
        catalog.Programs[1].StreamDefinitions[AudioPid] = new TsStreamDefinition
        {
            StreamType = TsStreamTypes.PrivateData,
            Descriptors = [0x59, 0x08, (byte)'e', (byte)'n', (byte)'g', 0x10, 0x12, 0x34, 0x56, 0x78]
        };
        var plan = new TsRemuxEngine().BuildPlan(catalog, CreateConfiguration(audioLanguage: requested));
        var subtitle = Assert.Single(Assert.Single(plan.Programs).Streams, item => item.SourcePid == AudioPid);
        Assert.Equal(expected, TsStreamAnalyzer.ReadStreamLanguage(subtitle.Definition));
        Assert.Equal([0x10, 0x12, 0x34, 0x56, 0x78], subtitle.Definition.Descriptors[5..]);
    }

    [Fact]
    public void ConfiguredTrackOrderControlsPmtStreamOrder()
    {
        var plan = new TsRemuxEngine().BuildPlan(CreateCatalog(), CreateConfiguration(
            videoOrder: 1,
            audioOrder: 0));

        Assert.Equal([AudioPid, VideoPid], Assert.Single(plan.Programs).Streams.Select(item => item.SourcePid));
    }

    [Fact]
    public void PidAllocatorSkipsAlreadyUsedValues()
    {
        var used = new HashSet<int> { 0x0100, 0x0101, 0x0103 };

        Assert.True(TsPidAllocator.TryTakeNext(used, out var first));
        Assert.True(TsPidAllocator.TryTakeNext(used, out var second));

        Assert.Equal(0x0102, first);
        Assert.Equal(0x0104, second);
    }

    [Fact]
    public void PreservePacketCountRejectsChangedServiceIdWhileKeepingEpg()
    {
        var catalog = CreateCatalog();
        var exception = Assert.Throws<TsRemuxException>(() => new TsRemuxEngine().BuildPlan(
            catalog,
            CreateConfiguration(
                outputServiceId: 2,
                outputMode: TsRemuxOutputMode.PreservePacketCount,
                keepEpg: true)));

        Assert.Equal(TsRemuxErrorCode.PreserveEpgRequiresUnchangedServices, exception.Code);
    }

    [Fact]
    public async Task CompactRemuxCanRemovePcrCarrierWithoutAddingContinuityErrors()
    {
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0),
            CreatePayloadPacket(VideoPid, 1, pcrBase: 93_000),
            CreatePayloadPacket(AudioPid, 1)
        };
        var catalog = CreateCatalog(fileSize: sourcePackets.Length * TsStreamAnalyzer.PacketSize);
        var configuration = CreateConfiguration(
            keepVideo: false,
            outputPmtPid: 0x0200,
            videoOutputPid: 0x0201,
            audioOutputPid: 0x0202,
            keepEpg: false);

        var (result, output) = await RemuxAsync(sourcePackets, catalog, configuration);

        Assert.Equal(0, result.TransportErrors);
        Assert.Equal(0, result.ContinuityErrors);
        var packets = SplitPackets(output);
        Assert.DoesNotContain(packets, packet => TsPacketParser.Parse(packet).Pid == VideoPid);
        Assert.Equal(2, packets.Count(packet => TsPacketParser.Parse(packet) is { Pid: 0x0201, HasPcr: true }));
        Assert.All(
            packets.Where(packet => TsPacketParser.Parse(packet).Pid == 0x0201),
            packet => Assert.False(TsPacketParser.Parse(packet).HasPayload));
        Assert.Equal(2, packets.Count(packet => TsPacketParser.Parse(packet).Pid == 0x0202));
    }

    [Fact]
    public async Task PreservePacketCountProducesExactlyOneOutputPacketPerInputPacket()
    {
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0),
            CreatePayloadPacket(VideoPid, 1, pcrBase: 93_000),
            CreatePayloadPacket(AudioPid, 1)
        };
        var catalog = CreateCatalog(fileSize: sourcePackets.Length * TsStreamAnalyzer.PacketSize);
        var configuration = CreateConfiguration(
            keepVideo: false,
            outputMode: TsRemuxOutputMode.PreservePacketCount,
            keepEpg: false);

        var (result, output) = await RemuxAsync(sourcePackets, catalog, configuration);

        Assert.Equal(sourcePackets.Length * TsStreamAnalyzer.PacketSize, output.Length);
        Assert.Equal(sourcePackets.Length, result.PacketsWritten);
    }

    [Fact]
    public async Task ScramblingFoundAfterProbeCausesOutputToFail()
    {
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePayloadPacket(VideoPid, 0),
            CreatePayloadPacket(AudioPid, 0, scramblingControl: 2)
        };
        var catalog = CreateCatalog(fileSize: sourcePackets.Length * TsStreamAnalyzer.PacketSize);

        var exception = await Assert.ThrowsAsync<TsRemuxException>(async () =>
            await RemuxAsync(sourcePackets, catalog, CreateConfiguration()));

        Assert.Equal(TsRemuxErrorCode.EncryptedServiceUnsupported, exception.Code);
    }

    [Fact]
    public async Task TransportErrorDoesNotTurnUnreliableScramblingOrContinuityBitsIntoExtraErrors()
    {
        var damagedAudio = CreatePayloadPacket(AudioPid, 7, scramblingControl: 2);
        damagedAudio[1] |= 0x80;
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePayloadPacket(VideoPid, 0),
            CreatePayloadPacket(AudioPid, 0),
            damagedAudio,
            CreatePayloadPacket(AudioPid, 1)
        };
        var catalog = CreateCatalog(fileSize: sourcePackets.Length * TsStreamAnalyzer.PacketSize);

        var (result, _) = await RemuxAsync(sourcePackets, catalog, CreateConfiguration());

        Assert.Equal(1, result.TransportErrors);
        Assert.Equal(0, result.ContinuityErrors);
    }

    [Fact]
    public async Task CompactRemuxOutputCanBeScannedWithEditedServiceAndPidMetadata()
    {
        var sourceDescriptors = BuildServiceDescriptor("Provider", "Service");
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePsiPacket(0x0011, TsPsiSectionBuilder.BuildSdt(
                1, 0, 1,
                [new TsPsiSectionBuilder.SdtService(1, sourceDescriptors, true, true, 4, false)])),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0),
            CreatePayloadPacket(VideoPid, 1, pcrBase: 93_000),
            CreatePayloadPacket(AudioPid, 1)
        };
        var catalog = CreateCatalog(sourceDescriptors,
            sourcePackets.Length * TsStreamAnalyzer.PacketSize);
        var configuration = CreateConfiguration(
            outputServiceId: 2,
            outputPmtPid: 0x0200,
            videoOutputPid: 0x0201,
            audioOutputPid: 0x0202,
            writeServiceName: true,
            serviceName: "Renamed",
            writeProviderName: true,
            providerName: "Updated",
            keepEpg: false);

        var (_, output) = await RemuxAsync(sourcePackets, catalog, configuration);
        var scanned = await AnalyzeAsync(output, includeServiceMetadata: true);

        var program = Assert.Single(scanned.Programs).Value;
        Assert.Equal(2, program.ProgramNumber);
        Assert.Equal(0x0200, program.PmtPid);
        Assert.Equal(0x0201, program.PcrPid);
        Assert.Equal([0x0201, 0x0202], program.Streams.Keys.Order().ToArray());
        var service = Assert.Single(scanned.Services).Value;
        Assert.Equal("Renamed", service.ServiceName);
        Assert.Equal("Updated", service.ProviderName);
    }

    [Fact]
    public async Task CompactRemuxRewritesSelectedServiceIdInEit()
    {
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, TsPsiSectionBuilder.BuildPat(
                1, 0, [new TsPsiSectionBuilder.PatProgram(1, SourcePmtPid)])),
            CreatePsiPacket(SourcePmtPid, TsPsiSectionBuilder.BuildPmt(
                1, 0, VideoPid, [],
                [
                    new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = 0x1B }),
                    new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
                ])),
            CreatePsiPacket(0x0012, BuildEitSection(serviceId: 1)),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0)
        };
        var catalog = CreateCatalog(fileSize: sourcePackets.Length * TsStreamAnalyzer.PacketSize);

        var (_, output) = await RemuxAsync(sourcePackets, catalog, CreateConfiguration(outputServiceId: 2));

        var eitPacket = Assert.Single(SplitPackets(output), packet => TsPacketParser.Parse(packet).Pid == 0x0012);
        var info = TsPacketParser.Parse(eitPacket);
        var section = eitPacket.AsSpan(info.PayloadOffset + 1);
        var sectionLength = 3 + ((section[1] & 0x0F) << 8) + section[2];
        section = section[..sectionLength];
        Assert.Equal(2, (section[3] << 8) | section[4]);
        Assert.True(TsPsiSectionBuilder.HasValidCrc(section));
    }

    [Fact]
    public async Task TransferEditUpdatesSplitSpsAndSeiAndPreservesOtherPacketBytes()
    {
        // The transfer value (HLG) spans SPS bytes 37 and 38. BT.709 changes both bytes.
        var sps = HlgSps;
        byte[] pesHeader = [0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5, 0x21, 0, 1, 0, 1];
        byte[] seiAndSlice = [0, 0, 1, 0x4E, 1, 0x93, 1, 0, 5, 1, 0xAB, 0x80, 0, 0, 1, 2, 1, 0xAA, 0x80];
        var packets = new[]
        {
            CreateVideoPacket(pesHeader[..2], 0, start: true),
            CreateVideoPacket([.. pesHeader[2..], 0, 0], 1),
            CreateVideoPacket([1, .. sps[..38]], 2),
            CreatePayloadPacket(AudioPid, 0),
            CreateVideoPacket([.. pesHeader, .. sps[38..], .. seiAndSlice], 3, start: true),
            CreateVideoPacket([.. pesHeader, .. sps[38..], .. seiAndSlice], 3, start: true)
        };
        var catalog = CreateCatalog(fileSize: packets.Length * TsStreamAnalyzer.PacketSize, videoType: TsStreamTypes.Hevc);
        var expected = packets.Select(packet => packet.ToArray()).ToArray();
        expected[2][^1] = 0x40;
        foreach (var packet in expected[4..])
        {
            var payloadStart = TsPacketParser.Parse(packet).PayloadOffset;
            packet[payloadStart + pesHeader.Length] = 0x42;
            packet[payloadStart + pesHeader.Length + sps.Length - 38 + 7] = 1;
        }
        foreach (var packet in expected.Where(packet => TsPacketParser.Parse(packet).Pid == VideoPid))
            packet[2] = 0x11; // The transfer edit follows the remapped output PID.

        var (result, output) = await RemuxAsync(packets, catalog, CreateConfiguration(
            videoOutputPid: 0x0111, videoTransfer: TsRemuxTransferCharacteristic.Bt709));

        Assert.Equal(0, result.ContinuityErrors);
        Assert.Equal(expected.SelectMany(packet => packet).ToArray(), output);
    }

    [Fact]
    public async Task TruncatedMetadataPesKeepsTheExistingOutputAndRemovesTheTemporaryFile()
    {
        var directory = Directory.CreateTempSubdirectory("ts-remux-transfer-");
        try
        {
            var sourcePath = Path.Combine(directory.FullName, "source.ts");
            var outputPath = Path.Combine(directory.FullName, "output.ts");
            byte[] previousOutput = [0xAB, 0xCD];
            byte[] videoPesHeader = [0, 0, 1, 0xE0, 0, 0, 0x80, 0, 0];
            var packets = new[]
            {
                CreateVideoPacket([.. videoPesHeader, 0, 0, 1, .. HlgSps, 0, 0, 1, 2, 1, 0x80], 0, start: true),
                CreatePayloadPacket(AudioPid, 0),
                CreatePayloadPacket(AudioPid, 1),
                CreatePayloadPacket(AudioPid, 2),
                CreatePayloadPacket(AudioPid, 3),
                // The SEI looks complete, but EOF arrived before the declared end of its PES.
                CreateVideoPacket([0, 0, 1, 0xE0, 0, 20, 0x80, 0, 0, 0, 0, 1, 0x4E, 1, 0x93, 1, 0, 0x80],
                    1, start: true)
            };
            var data = packets.SelectMany(packet => packet).ToArray();
            await File.WriteAllBytesAsync(sourcePath, data);
            await File.WriteAllBytesAsync(outputPath, previousOutput);
            var catalog = CreateCatalog(fileSize: data.Length, videoType: TsStreamTypes.Hevc);

            var exception = await Assert.ThrowsAsync<TsRemuxException>(() => new TsRemuxService().RemuxAsync(
                sourcePath, outputPath, catalog, CreateConfiguration(videoTransfer: TsRemuxTransferCharacteristic.Hlg)));

            Assert.Equal(TsRemuxErrorCode.TransferCharacteristicRewriteFailed, exception.Code);
            Assert.Equal(previousOutput, await File.ReadAllBytesAsync(outputPath));
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AudioMovedToANewPidAfterTheProbeStopsTheEditAndKeepsTheExistingOutput()
    {
        var directory = Directory.CreateTempSubdirectory("ts-remux-tables-");
        try
        {
            var head = CreateHead();
            byte[][] tail =
            [
                CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioPid: 0x0103)),
                CreatePayloadPacket(VideoPid, 1),
                CreatePayloadPacket(0x0103, 0),
                CreatePayloadPacket(0x0103, 1)
            ];
            var catalog = await AnalyzeAsync([.. head.SelectMany(packet => packet)], includeServiceMetadata: false);
            var data = head.Concat(tail).SelectMany(packet => packet).ToArray();
            catalog.FileSize = data.Length;
            var sourcePath = Path.Combine(directory.FullName, "source.ts");
            var outputPath = Path.Combine(directory.FullName, "output.ts");
            byte[] previousOutput = [0xAB, 0xCD];
            await File.WriteAllBytesAsync(sourcePath, data);
            await File.WriteAllBytesAsync(outputPath, previousOutput);

            var exception = await Assert.ThrowsAsync<TsRemuxException>(() => new TsRemuxService().RemuxAsync(
                sourcePath, outputPath, catalog, CreateConfiguration(videoOutputPid: 0x0201)));

            Assert.Equal(TsRemuxErrorCode.ProgramTableChanged, exception.Code);
            Assert.Equal(
                new TsRemuxTableChange(1, TsRemuxTableChangeKind.StreamPidChanged, 4L * TsStreamAnalyzer.PacketSize,
                    AudioPid, 0x0103, 0x03, 0x03),
                exception.TableChange);
            Assert.Equal(previousOutput, await File.ReadAllBytesAsync(outputPath));
            Assert.Equal(data, await File.ReadAllBytesAsync(sourcePath));
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ASuccessfulEditReplacesTheExistingOutput()
    {
        var directory = Directory.CreateTempSubdirectory("ts-remux-replace-");
        try
        {
            var data = CreateHead().SelectMany(packet => packet).ToArray();
            var sourcePath = Path.Combine(directory.FullName, "source.ts");
            var outputPath = Path.Combine(directory.FullName, "output.ts");
            await File.WriteAllBytesAsync(sourcePath, data);
            await File.WriteAllBytesAsync(outputPath, [0xAB, 0xCD]);
            var catalog = await AnalyzeAsync(data, includeServiceMetadata: false);

            var result = await new TsRemuxService().RemuxAsync(sourcePath, outputPath, catalog, CreateConfiguration());

            Assert.Equal(result.BytesWritten, new FileInfo(outputPath).Length);
            Assert.Equal(4 * TsStreamAnalyzer.PacketSize, result.BytesWritten);
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TablesThatChangedWithinTheProbeAreReportedWhereTheFileStarts()
    {
        // 节目清单取探测范围内最后一版 PMT（音频 0x0103），文件开头生效的是旧版（音频 0x0102）。
        byte[][] packets =
        [
            .. CreateHead(),
            CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioPid: 0x0103)),
            CreatePayloadPacket(0x0103, 0)
        ];
        var catalog = await AnalyzeAsync([.. packets.SelectMany(packet => packet)], includeServiceMetadata: false);
        Assert.Equal([VideoPid, 0x0103], catalog.Programs[1].StreamDefinitions.Keys.Order());

        var exception = await Assert.ThrowsAsync<TsRemuxException>(() => RemuxAsync(packets, catalog,
            new TsRemuxConfiguration
            {
                Services =
                [
                    new TsRemuxServiceConfiguration
                    {
                        SourceServiceId = 1, OutputServiceId = 1, OutputPmtPid = SourcePmtPid,
                        WriteServiceName = false, ServiceName = "", WriteProviderName = false, ProviderName = "",
                        Tracks =
                        [
                            new TsRemuxTrackConfiguration { SourcePid = VideoPid, OutputPid = VideoPid, Keep = true },
                            new TsRemuxTrackConfiguration { SourcePid = 0x0103, OutputPid = 0x0103, Keep = true, Order = 1 }
                        ]
                    }
                ]
            }));

        Assert.Equal(
            new TsRemuxTableChange(1, TsRemuxTableChangeKind.StreamPidChanged, TsStreamAnalyzer.PacketSize,
                0x0103, AudioPid, 0x03, 0x03, IsFirstTable: true),
            exception.TableChange);
    }

    [Theory]
    [InlineData("type", TsRemuxTableChangeKind.StreamTypeChanged)]
    [InlineData("removed", TsRemuxTableChangeKind.StreamRemoved)]
    [InlineData("added", TsRemuxTableChangeKind.StreamAdded)]
    [InlineData("pcr", TsRemuxTableChangeKind.PcrPidChanged)]
    [InlineData("program-descriptors", TsRemuxTableChangeKind.ProgramDescriptorsChanged)]
    [InlineData("language", TsRemuxTableChangeKind.StreamDescriptorsChanged)]
    [InlineData("pmt-pid", TsRemuxTableChangeKind.PmtPidChanged)]
    [InlineData("withdrawn", TsRemuxTableChangeKind.ProgramRemoved)]
    [InlineData("new-program", TsRemuxTableChangeKind.ProgramAdded)]
    public async Task TableChangesTheFixedPlanCannotRepresentStopTheEdit(string change, TsRemuxTableChangeKind kind)
    {
        var table = change switch
        {
            "type" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioType: 0x0F)),
            "removed" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioPid: -1)),
            "added" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, extraPid: 0x0104)),
            "pcr" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, pcrPid: AudioPid)),
            "program-descriptors" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, programDescriptors: [0x05, 4, 0x48, 0x44, 0x4D, 0x56])),
            "language" => CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioDescriptors: LanguageDescriptor("eng"))),
            "pmt-pid" => CreatePsiPacket(0, BuildPat(1, (1, 0x0110))),
            "withdrawn" => CreatePsiPacket(0, BuildPat(1)),
            _ => CreatePsiPacket(0, BuildPat(1, (1, SourcePmtPid), (3, 0x0300)))
        };

        // 输出 PID 与节目号都改了，比较仍以源表为准。
        var (error, _) = await RemuxAfterProbeAsync(
            CreateHead(), [CreatePayloadPacket(VideoPid, 1), table, CreatePayloadPacket(AudioPid, 1)],
            CreateConfiguration(outputServiceId: 5, outputPmtPid: 0x0200, videoOutputPid: 0x0201, audioOutputPid: 0x0202));

        Assert.NotNull(error);
        Assert.Equal(TsRemuxErrorCode.ProgramTableChanged, error.Code);
        var tableChange = Assert.IsType<TsRemuxTableChange>(error.TableChange);
        Assert.Equal(kind, tableChange.Kind);
        Assert.Equal(kind == TsRemuxTableChangeKind.ProgramAdded ? 3 : 1, tableChange.ProgramNumber);
        Assert.Equal(5L * TsStreamAnalyzer.PacketSize, tableChange.Offset);
        Assert.False(tableChange.IsFirstTable);
    }

    [Theory]
    [InlineData("resend")]
    [InlineData("pmt-version")]
    [InlineData("pat-version")]
    [InlineData("not-yet-current")]
    [InlineData("bad-crc")]
    [InlineData("overridden-language")]
    [InlineData("dropped-track")]
    public async Task TableUpdatesThatKeepThePlanValidDoNotStopTheEdit(string change)
    {
        byte[][] tables = change switch
        {
            "resend" => [CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid))), CreatePsiPacket(SourcePmtPid, BuildPmt(0))],
            "pmt-version" => [CreatePsiPacket(SourcePmtPid, BuildPmt(1))],
            "pat-version" => [CreatePsiPacket(0, BuildPat(1, (1, SourcePmtPid)))],
            "not-yet-current" => [CreatePsiPacket(SourcePmtPid, NotYetCurrent(BuildPmt(1, audioPid: 0x0103)))],
            "bad-crc" => [CreatePsiPacket(SourcePmtPid, CorruptCrc(BuildPmt(1, audioPid: 0x0103)))],
            "overridden-language" => [CreatePsiPacket(SourcePmtPid, BuildPmt(1, audioDescriptors: LanguageDescriptor("eng")))],
            _ => [CreatePsiPacket(SourcePmtPid, BuildPmt(1, withVideo: false))]
        };

        var (error, output) = await RemuxAfterProbeAsync(
            CreateHead(),
            [.. tables, CreatePayloadPacket(VideoPid, 1), CreatePayloadPacket(AudioPid, 1), CreatePayloadPacket(AudioPid, 2)],
            CreateConfiguration(
                keepVideo: change != "dropped-track", outputServiceId: 5, outputPmtPid: 0x0200,
                videoOutputPid: 0x0201, audioOutputPid: 0x0202,
                audioLanguage: change == "overridden-language" ? "fra" : null));

        Assert.Null(error);
        Assert.Equal(3, SplitPackets(output).Count(packet => TsPacketParser.Parse(packet).Pid == 0x0202));
    }

    [Fact]
    public async Task ChangesConfinedToADeletedProgramDoNotStopTheEdit()
    {
        var secondPmt = TsPsiSectionBuilder.BuildPmt(2, 0, 0x0301, [],
            [new TsPsiSectionBuilder.PmtStream(0x0301, new TsStreamDefinition { StreamType = 0x1B })]);
        var changedSecondPmt = TsPsiSectionBuilder.BuildPmt(2, 1, 0x0302, [],
            [new TsPsiSectionBuilder.PmtStream(0x0302, new TsStreamDefinition { StreamType = 0x02 })]);
        byte[][] head =
        [
            CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid), (2, 0x0300))),
            CreatePsiPacket(SourcePmtPid, BuildPmt(0)),
            CreatePsiPacket(0x0300, secondPmt),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0)
        ];

        // 只保留节目 1：节目 2 先换了流，随后被 PAT 撤销。
        var (error, output) = await RemuxAfterProbeAsync(head,
            [
                CreatePsiPacket(0x0300, changedSecondPmt),
                CreatePayloadPacket(AudioPid, 1),
                CreatePsiPacket(0, BuildPat(1, (1, SourcePmtPid))),
                CreatePayloadPacket(AudioPid, 2)
            ],
            CreateConfiguration());

        Assert.Null(error);
        Assert.Equal(3, SplitPackets(output).Count(packet => TsPacketParser.Parse(packet).Pid == AudioPid));
    }

    [Fact]
    public async Task ChangesInAPmtSpanningSeveralPacketsAreFoundWhenTheSectionCompletes()
    {
        // 节目描述符让 PMT 占两个包；相同内容跨包重发不算变化，新增基本流在第二个包补全 section 时才生效。
        byte[] programDescriptors = [0xF0, 200, .. Enumerable.Repeat((byte)0x11, 200)];
        var original = CreatePsiPackets(SourcePmtPid, BuildPmt(0, programDescriptors: programDescriptors), 0);
        var changed = CreatePsiPackets(SourcePmtPid, BuildPmt(1, programDescriptors: programDescriptors, extraPid: 0x0104), 4);
        Assert.Equal(2, original.Length);
        Assert.Equal(2, changed.Length);
        byte[][] head =
        [
            CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid))),
            .. original,
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0)
        ];

        var (error, _) = await RemuxAfterProbeAsync(head,
            [.. CreatePsiPackets(SourcePmtPid, BuildPmt(0, programDescriptors: programDescriptors), 2),
             CreatePayloadPacket(AudioPid, 1), .. changed, CreatePayloadPacket(AudioPid, 2)],
            CreateConfiguration());

        Assert.NotNull(error);
        Assert.Equal(
            new TsRemuxTableChange(1, TsRemuxTableChangeKind.StreamAdded, 9L * TsStreamAnalyzer.PacketSize,
                0x0104, NewStreamType: 0x06),
            error.TableChange);
    }

    [Theory]
    [InlineData(TsRemuxOutputMode.Compact, true)]
    [InlineData(TsRemuxOutputMode.Compact, false)]
    [InlineData(TsRemuxOutputMode.PreservePacketCount, true)]
    [InlineData(TsRemuxOutputMode.PreservePacketCount, false)]
    public async Task SdtDeclaresEitOnlyWhenTheOutputKeepsTheEpg(TsRemuxOutputMode mode, bool keepEpg)
    {
        var descriptors = BuildServiceDescriptor("Provider", "Service");
        var sourcePackets = new[]
        {
            CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid))),
            CreatePsiPacket(SourcePmtPid, BuildPmt(0)),
            CreatePsiPacket(0x0011, TsPsiSectionBuilder.BuildSdt(
                1, 0, 1, [new TsPsiSectionBuilder.SdtService(1, descriptors, true, true, 4, false)])),
            CreatePsiPacket(0x0012, BuildEitSection(serviceId: 1)),
            CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
            CreatePayloadPacket(AudioPid, 0)
        };
        var catalog = await AnalyzeAsync([.. sourcePackets.SelectMany(packet => packet)], includeServiceMetadata: true);
        Assert.True(catalog.Services[1] is { EitSchedule: true, EitPresentFollowing: true });

        var (_, output) = await RemuxAsync(sourcePackets, catalog,
            CreateConfiguration(outputMode: mode, keepEpg: keepEpg, writeServiceName: true, serviceName: "Service",
                writeProviderName: true, providerName: "Provider"));

        var packets = SplitPackets(output);
        var eit = packets.Where(packet => TsPacketParser.Parse(packet) is { Pid: 0x0012, HasPayload: true }).ToArray();
        Assert.Equal(keepEpg ? 1 : 0, eit.Length);
        if (keepEpg)
            Assert.Equal(BuildEitSection(serviceId: 1), ReadSection(eit[0]));
        var sdt = ReadSection(Assert.Single(packets, packet => TsPacketParser.Parse(packet).Pid == 0x0011));
        Assert.True(TsPsiSectionBuilder.HasValidCrc(sdt));
        Assert.Equal(1, (sdt[11] << 8) | sdt[12]);
        Assert.Equal(keepEpg, (sdt[13] & 0x02) != 0);
        Assert.Equal(keepEpg, (sdt[13] & 0x01) != 0);
        Assert.Equal(4, sdt[14] >> 5);
        Assert.Equal(descriptors, sdt.AsSpan(16, sdt[15]).ToArray());
        if (mode == TsRemuxOutputMode.PreservePacketCount)
            Assert.Equal(sourcePackets.Length, packets.Count);
    }

    [Fact]
    public async Task DesktopAndCLIRewriteTransferCharacteristicsIdentically()
    {
        var directory = Directory.CreateTempSubdirectory("ts-remux-transfer-parity-");
        try
        {
            byte[] pes = [0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5, 0x21, 0, 1, 0, 1, 0, 0, 1, .. HlgSps, 0, 0, 1, 2, 1, 0xAA, 0x80];
            var hevcPmt = TsPsiSectionBuilder.BuildPmt(1, 0, VideoPid, [],
            [
                new TsPsiSectionBuilder.PmtStream(VideoPid, new TsStreamDefinition { StreamType = TsStreamTypes.Hevc }),
                new TsPsiSectionBuilder.PmtStream(AudioPid, new TsStreamDefinition { StreamType = 0x03 })
            ]);
            var data = new[]
            {
                CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid))),
                CreatePsiPacket(SourcePmtPid, hevcPmt),
                CreateVideoPacket(pes, 0, start: true),
                CreatePayloadPacket(AudioPid, 0),
                CreateVideoPacket(pes, 1, start: true),
                CreatePayloadPacket(AudioPid, 1)
            }.SelectMany(packet => packet).ToArray();
            var sourcePath = Path.Combine(directory.FullName, "source.ts");
            var desktopPath = Path.Combine(directory.FullName, "desktop.ts");
            var cliPath = Path.Combine(directory.FullName, "cli.ts");
            await File.WriteAllBytesAsync(sourcePath, data);
            var catalog = await AnalyzeAsync(data, includeServiceMetadata: true);

            await new TsRemuxService().RemuxAsync(sourcePath, desktopPath, catalog,
                CreateConfiguration(videoTransfer: TsRemuxTransferCharacteristic.Bt709));
            Assert.Equal(0, await TSCutter.CLI.CommandLine.RunAsync(
                ["edit", sourcePath, "--transfer", "0x0101=BT709", "-o", cliPath, "--format", "json", "--lang", "en-US"],
                CancellationToken.None));

            var desktop = await File.ReadAllBytesAsync(desktopPath);
            Assert.Equal(desktop, await File.ReadAllBytesAsync(cliPath));
            var sourceVideo = SplitPackets(data).Where(packet => TsPacketParser.Parse(packet).Pid == VideoPid).ToArray();
            var outputVideo = SplitPackets(desktop).Where(packet => TsPacketParser.Parse(packet).Pid == VideoPid).ToArray();
            Assert.Equal(2, outputVideo.Length);
            Assert.All(sourceVideo.Zip(outputVideo), pair => Assert.NotEqual(pair.First, pair.Second));
            Assert.Equal(3, directory.GetFiles().Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static byte[][] CreateHead() =>
    [
        CreatePsiPacket(0, BuildPat(0, (1, SourcePmtPid))),
        CreatePsiPacket(SourcePmtPid, BuildPmt(0)),
        CreatePayloadPacket(VideoPid, 0, pcrBase: 90_000),
        CreatePayloadPacket(AudioPid, 0)
    ];

    /// <summary>节目清单只取自 <paramref name="head"/>，模拟探测结束后才出现的变化。</summary>
    private static async Task<(TsRemuxException? Error, byte[] Output)> RemuxAfterProbeAsync(
        byte[][] head, byte[][] tail, TsRemuxConfiguration configuration)
    {
        var catalog = await AnalyzeAsync([.. head.SelectMany(packet => packet)], includeServiceMetadata: false);
        var packets = head.Concat(tail).ToArray();
        catalog.FileSize = packets.Length * TsStreamAnalyzer.PacketSize;
        try
        {
            var (_, output) = await RemuxAsync(packets, catalog, configuration);
            return (null, output);
        }
        catch (TsRemuxException error)
        {
            return (error, []);
        }
    }

    private static byte[] BuildPat(byte version, params (int Program, int PmtPid)[] programs) =>
        TsPsiSectionBuilder.BuildPat(1, version,
            programs.Select(item => new TsPsiSectionBuilder.PatProgram(item.Program, item.PmtPid)).ToArray());

    private static byte[] BuildPmt(
        byte version,
        int audioPid = AudioPid,
        byte audioType = 0x03,
        int pcrPid = VideoPid,
        byte[]? audioDescriptors = null,
        bool withVideo = true,
        int extraPid = -1,
        byte[]? programDescriptors = null)
    {
        var streams = new List<TsPsiSectionBuilder.PmtStream>();
        if (withVideo)
            streams.Add(new(VideoPid, new TsStreamDefinition { StreamType = 0x1B }));
        if (audioPid >= 0)
            streams.Add(new(audioPid, new TsStreamDefinition { StreamType = audioType, Descriptors = audioDescriptors ?? [] }));
        if (extraPid >= 0)
            streams.Add(new(extraPid, new TsStreamDefinition { StreamType = 0x06 }));
        return TsPsiSectionBuilder.BuildPmt(1, version, pcrPid, programDescriptors ?? [], streams);
    }

    private static byte[] LanguageDescriptor(string code) => [0x0A, 4, (byte)code[0], (byte)code[1], (byte)code[2], 0];

    private static byte[] NotYetCurrent(byte[] section)
    {
        section[5] &= 0xFE;
        TsPsiSectionBuilder.WriteCrc(section);
        return section;
    }

    private static byte[] CorruptCrc(byte[] section)
    {
        section[^1] ^= 0xFF;
        return section;
    }

    private static byte[][] CreatePsiPackets(int pid, byte[] section, int counter)
    {
        var packets = new List<byte[]>();
        for (var offset = 0; offset < section.Length;)
        {
            var packet = new byte[TsStreamAnalyzer.PacketSize];
            Array.Fill(packet, (byte)0xFF);
            packet[0] = 0x47;
            packet[1] = (byte)((offset == 0 ? 0x40 : 0) | (pid >> 8));
            packet[2] = (byte)pid;
            packet[3] = (byte)(0x10 | ((counter + packets.Count) & 0x0F));
            var start = 4;
            if (offset == 0)
                packet[start++] = 0;
            var length = Math.Min(packet.Length - start, section.Length - offset);
            section.AsSpan(offset, length).CopyTo(packet.AsSpan(start));
            offset += length;
            packets.Add(packet);
        }
        return [.. packets];
    }

    private static byte[] ReadSection(byte[] packet)
    {
        var info = TsPacketParser.Parse(packet);
        var section = packet.AsSpan(info.PayloadOffset + 1 + packet[info.PayloadOffset]);
        return section[..(3 + ((section[1] & 0x0F) << 8) + section[2])].ToArray();
    }

    private static byte[] CreateVideoPacket(ReadOnlySpan<byte> payload, int counter, bool start = false)
    {
        var packet = CreatePayloadPacket(VideoPid, counter, pcrBase: 90_000);
        if (start)
            packet[1] |= 0x40;
        packet[4] = (byte)(packet.Length - 5 - payload.Length);
        packet.AsSpan(12, packet[4] - 7).Fill(0xFF);
        payload.CopyTo(packet.AsSpan(packet.Length - payload.Length));
        return packet;
    }

    private static TsCheckResult CreateCatalog(
        byte[]? serviceDescriptors = null, long fileSize = 0, byte videoType = TsStreamTypes.H264)
    {
        var result = new TsCheckResult
        {
            FilePath = string.Empty,
            FileSize = fileSize,
            TransportStreamId = 1,
            PatVersion = 0,
            SyncOffset = 0
        };
        var program = new TsCheckProgramSummary
        {
            ProgramNumber = 1,
            PmtPid = SourcePmtPid,
            PcrPid = VideoPid,
            PmtVersion = 0
        };
        program.Streams[VideoPid] = videoType;
        program.Streams[AudioPid] = 0x03;
        program.StreamDefinitions[VideoPid] = new TsStreamDefinition { StreamType = videoType };
        program.StreamDefinitions[AudioPid] = new TsStreamDefinition { StreamType = 0x03 };
        result.Programs[1] = program;
        result.Pids[VideoPid] = new TsCheckPidSummary { Pid = VideoPid };
        result.Pids[AudioPid] = new TsCheckPidSummary { Pid = AudioPid };
        if (serviceDescriptors is not null)
        {
            result.Services[1] = new TsServiceSummary
            {
                ServiceId = 1,
                ServiceName = "Service",
                ProviderName = "Provider",
                ServiceType = 1,
                SdtVersion = 0,
                OriginalNetworkId = 1,
                RunningStatus = 4,
                Descriptors = serviceDescriptors
            };
            result.Pids[0x0011] = new TsCheckPidSummary { Pid = 0x0011 };
        }
        return result;
    }

    private static TsRemuxConfiguration CreateConfiguration(
        bool keepVideo = true,
        int outputServiceId = 1,
        int outputPmtPid = SourcePmtPid,
        int videoOutputPid = VideoPid,
        int audioOutputPid = AudioPid,
        bool writeServiceName = false,
        string serviceName = "",
        bool writeProviderName = false,
        string providerName = "",
        byte? outputServiceType = null,
        TsRemuxOutputMode outputMode = TsRemuxOutputMode.Compact,
        bool keepEpg = true,
        string? audioLanguage = null,
        int videoOrder = 0,
        int audioOrder = 1,
        TsRemuxTransferCharacteristic? videoTransfer = null,
        TsRemuxStreamCodec? audioCodec = null,
        int sourceServiceId = 1,
        TsRemuxSubtitlePage? subtitlePage = null) => new()
    {
        KeepEpg = keepEpg,
        OutputMode = outputMode,
        Services =
        [
            new TsRemuxServiceConfiguration
            {
                SourceServiceId = sourceServiceId,
                OutputServiceId = outputServiceId,
                OutputPmtPid = outputPmtPid,
                OutputServiceType = outputServiceType,
                WriteServiceName = writeServiceName,
                ServiceName = serviceName,
                WriteProviderName = writeProviderName,
                ProviderName = providerName,
                Tracks =
                [
                    new TsRemuxTrackConfiguration
                    {
                        SourcePid = VideoPid,
                        OutputPid = videoOutputPid,
                        Keep = keepVideo,
                        OutputTransferCharacteristic = videoTransfer,
                        Order = videoOrder
                    },
                    new TsRemuxTrackConfiguration
                    {
                        SourcePid = AudioPid,
                        OutputPid = audioOutputPid,
                        Keep = true,
                        OutputLanguageCode = audioLanguage,
                        OutputCodec = audioCodec,
                        SubtitlePage = subtitlePage,
                        Order = audioOrder
                    }
                ]
            }
        ]
    };

    private static byte[] BuildServiceDescriptor(string provider, string name)
    {
        var providerBytes = TsDvbTextCodec.Encode(provider);
        var nameBytes = TsDvbTextCodec.Encode(name);
        return
        [
            0x48,
            (byte)(3 + providerBytes.Length + nameBytes.Length),
            0x01,
            (byte)providerBytes.Length,
            .. providerBytes,
            (byte)nameBytes.Length,
            .. nameBytes
        ];
    }

    private static byte[] BuildEitSection(int serviceId)
    {
        var section = new byte[18];
        section[0] = 0x4E;
        section[1] = 0xB0;
        section[2] = 15;
        section[3] = (byte)(serviceId >> 8);
        section[4] = (byte)serviceId;
        section[5] = 0xC1;
        section[6] = 0;
        section[7] = 0;
        section[8] = 0;
        section[9] = 1;
        section[10] = 0;
        section[11] = 1;
        section[12] = 0;
        section[13] = 0x4E;
        TsPsiSectionBuilder.WriteCrc(section);
        return section;
    }

    private static byte[] CreatePsiPacket(int pid, byte[] section)
    {
        Assert.True(section.Length <= 183);
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = 0x10;
        packet[4] = 0;
        section.CopyTo(packet, 5);
        return packet;
    }

    private static byte[] CreatePayloadPacket(
        int pid,
        int continuityCounter,
        long? pcrBase = null,
        int scramblingControl = 0)
    {
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0x55);
        packet[0] = 0x47;
        packet[1] = (byte)(pid >> 8);
        packet[2] = (byte)pid;
        packet[3] = (byte)((scramblingControl << 6) | 0x10 | continuityCounter);
        if (pcrBase is not { } pcr)
            return packet;

        packet[3] = (byte)((scramblingControl << 6) | 0x30 | continuityCounter);
        packet[4] = 7;
        packet[5] = 0x10;
        packet[6] = (byte)(pcr >> 25);
        packet[7] = (byte)(pcr >> 17);
        packet[8] = (byte)(pcr >> 9);
        packet[9] = (byte)(pcr >> 1);
        packet[10] = (byte)(((pcr & 1) << 7) | 0x7E);
        packet[11] = 0;
        return packet;
    }

    private static async Task<(TsRemuxResult Result, byte[] Output)> RemuxAsync(
        IReadOnlyList<byte[]> packets,
        TsCheckResult catalog,
        TsRemuxConfiguration configuration)
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"ts-remux-source-{Guid.NewGuid():N}.ts");
        var outputPath = Path.Combine(Path.GetTempPath(), $"ts-remux-output-{Guid.NewGuid():N}.ts");
        try
        {
            await using (var source = new FileStream(sourcePath, FileMode.CreateNew, FileAccess.Write))
            {
                foreach (var packet in packets)
                    await source.WriteAsync(packet);
            }
            var result = await new TsRemuxService().RemuxAsync(
                sourcePath, outputPath, catalog, configuration);
            return (result, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            File.Delete(sourcePath);
            File.Delete(outputPath);
        }
    }

    private static async Task<TsCheckResult> AnalyzeAsync(
        byte[] data, bool includeServiceMetadata)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ts-remux-scan-{Guid.NewGuid():N}.ts");
        try
        {
            await File.WriteAllBytesAsync(path, data);
            return await new TsStreamAnalyzer().AnalyzeAsync(path, options: new TsStreamAnalyzeOptions
            {
                InventoryOnly = true,
                IncludeServiceMetadata = includeServiceMetadata,
                MinimumBytes = long.MaxValue,
                Features = TsStreamAnalyzeFeatures.None
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IReadOnlyList<byte[]> SplitPackets(byte[] data)
    {
        Assert.Equal(0, data.Length % TsStreamAnalyzer.PacketSize);
        var packets = new byte[data.Length / TsStreamAnalyzer.PacketSize][];
        for (var index = 0; index < packets.Length; index++)
            packets[index] = data.AsSpan(index * TsStreamAnalyzer.PacketSize, TsStreamAnalyzer.PacketSize).ToArray();
        return packets;
    }
}
