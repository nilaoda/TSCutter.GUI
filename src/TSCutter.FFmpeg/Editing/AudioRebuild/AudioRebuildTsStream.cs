using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TSCutter.FFmpeg.Editing.AudioRebuild;

/// <summary>
/// 一次导出的 TS 重组设置与结果：重建音轨（杜比 E 转码、多轨合并）、删去未选的轨道，以及起始时间归零、去除空包等输出处理。
/// </summary>
internal sealed class AudioRebuildSetup(AudioRebuildPlan? plan, string sourcePath, string outputPath, ExportTsCheckSession? session,
    IReadOnlyCollection<int>? excludedPids = null, TsOutputProcessing processing = TsOutputProcessing.None,
    AudioRebuildSideFiles? sideFiles = null, IReadOnlyDictionary<int, string>? audioLanguages = null,
    TransportFlacTracks? flacTracks = null)
{
    public AudioRebuildPlan Plan { get; } = plan ?? new AudioRebuildPlan();
    /// <summary>不输出的轨道（PID）：这些包从输出中删去，节目表中的对应条目一并去掉。</summary>
    public IReadOnlySet<int> ExcludedPids { get; } = new HashSet<int>(excludedPids ?? []);
    /// <summary>要在节目表中改写语言的来源轨道（PID），见 <see cref="AudioTrackLanguages"/>；新音轨的语言在重建设置中。</summary>
    public IReadOnlyDictionary<int, string> AudioLanguages { get; } = audioLanguages ?? new Dictionary<int, string>();
    /// <summary>对最终输出字节做的附加处理（重组之后、写入文件与检测之前）。</summary>
    public TsOutputProcessing Processing { get; } = processing;
    /// <summary>进入输出处理流程并确认包长的流个数。</summary>
    public int ProcessedStreamCount { get; internal set; }
    /// <summary>去除空包时删去的空包个数。</summary>
    public long NullPacketsRemoved { get; internal set; }
    public long StuffingPacketsRemoved { get; internal set; }
    /// <summary>实际删去了未选轨道的包或节目表条目。</summary>
    public bool TracksRemoved { get; internal set; }
    /// <summary>导出的源文件：开头的节目表决定来源音轨所在的节目与可用的 PID。</summary>
    public string SourcePath { get; } = sourcePath;
    public AudioRebuildSideFiles SideFiles { get; } = sideFiles ?? new AudioRebuildSideFiles(outputPath);
    /// <summary>写出的 TS 直接交给封装器时不为 null：FLAC 音轨放在 TS 中并在此登记，不写独立文件。</summary>
    public TransportFlacTracks? FlacTracks { get; } = flacTracks;
    public ExportTsCheckSession? Session { get; } = session;
    /// <summary>经工厂打开的输出流个数；为 0 说明这条导出路径没有经过重组。</summary>
    public int StreamCount { get; internal set; }
    /// <summary>写出的内容中有来源音轨，并加入了新音轨。</summary>
    public bool Changed { get; internal set; }
    /// <summary>加入了杜比 E 转码的新音轨。</summary>
    public bool DolbyETranscoded { get; internal set; }
    /// <summary>加入了多轨合并的新音轨。</summary>
    public bool ChannelsMerged { get; internal set; }
    public int DecodedFrames { get; internal set; }
    /// <summary>写出结束时（释放输出流时）发生的错误。</summary>
    public Exception? Error { get; internal set; }

    /// <summary>
    /// 计划中要重建的音轨（按未选的轨道筛选），各种重建方式各自生成；替换来源的合并在新音轨未选时把来源一并加入
    /// <paramref name="excludedPids"/>。
    /// </summary>
    internal List<AudioRebuildTrack> Tracks(HashSet<int> excludedPids) =>
    [
        .. DolbyE.DolbyERebuild.Tracks(Plan, excludedPids),
        .. ChannelMerge.ChannelMergeRebuild.Tracks(Plan, excludedPids)
    ];
}

/// <summary>一路重建输出：编码设置、来源声道布局与独立 FLAC 文件名的后缀（加在输出文件名之后）。</summary>
internal sealed record AudioRebuildOutput(AudioOutput Output, AudioSourceLayout Source, string FlacSuffix);

/// <summary>来源音轨在节目表中的条目：流类型与描述符，转码器据此选择解码器。</summary>
internal sealed record AudioRebuildSource(int Pid, int StreamType, byte[] Descriptors);

/// <summary>
/// 一条要重建的音轨：来源 PID（第一个为锚定 PID，新音轨的包放在它的 PES 位置上）、是否保留来源、
/// 新音轨在节目表中排在锚定来源之前还是之后，以及各路输出。转码器在输出链建好后创建。
/// </summary>
internal sealed record AudioRebuildTrack(int[] SourcePids, bool KeepOriginal, bool NewEntriesFirst,
    IReadOnlyList<AudioRebuildOutput> Outputs,
    Func<IReadOnlyList<AudioOutputChain>, IReadOnlyList<AudioRebuildSource>, IAudioRebuildTranscoder> CreateTranscoder,
    Action<AudioRebuildSetup> MarkChanged)
{
    public int AnchorPid => SourcePids[0];
}

/// <summary>
/// TS 导出服务打开输出文件的入口。没有音轨重建、轨道选择与输出处理时返回普通文件流，参数与原来完全相同；
/// 导出窗口设置了其中任何一项时返回重组流，导出服务的写出代码不变。
/// </summary>
internal static class TsOutputFile
{
    private static readonly AsyncLocal<AudioRebuildSetup?> CurrentSetup = new();

    // 共用库中的 TS 写出（如按节目筛选）经 TsOutputFiles 打开输出；设置了重组时由这里接管。
    static TsOutputFile() => TsOutputFiles.Interceptor = (path, mode, access, share, bufferSize, options, sources) =>
        CurrentSetup.Value is null ? null : Create(path, mode, access, share, bufferSize, options, sources);

    /// <summary>当前异步流程中的重组设置；在导出窗口中设置，随调用传到导出服务。</summary>
    public static AudioRebuildSetup? Current
    {
        get => CurrentSetup.Value;
        set => CurrentSetup.Value = value;
    }

    public static FileStream Create(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize,
        FileOptions options, IEnumerable<string>? sources = null)
    {
        var fileAccess = MediaFileAccessHost.Current;
        if (CurrentSetup.Value is not { } setup)
            return fileAccess.OpenOutput(path, mode, access, share, bufferSize, options, sources);
        if (setup.StreamCount++ > 0)
            throw new InvalidOperationException("Audio rebuilding supports a single output stream per export.");
        mode = fileAccess.PrepareOutput(path, mode, sources ?? [setup.SourcePath]);
        AudioRebuildTsStream stream;
        try
        {
            stream = new AudioRebuildTsStream(path, mode, access, share, bufferSize, options, setup);
        }
        catch (IOException error) when (mode == FileMode.CreateNew && fileAccess.IsOutputConflict(path))
        {
            throw fileAccess.OutputConflict(path, error);
        }
        if (mode == FileMode.CreateNew)
            fileAccess.OutputCreated(path, stream);
        return stream;
    }

    /// <summary>
    /// 由封装器重新生成的 TS 输出（轨道已按选择建立）：不做重组，只按当前设置做输出处理。
    /// 没有设置输出处理时返回 null，由调用方按原来的方式打开输出。
    /// </summary>
    public static FileStream? CreateProcessedOnly(string path, int packetSize)
    {
        if (CurrentSetup.Value is not { Processing: not TsOutputProcessing.None } setup)
            return null;
        var fileAccess = MediaFileAccessHost.Current;
        fileAccess.DemandOutput(path);
        var stream = new AudioRebuildTsStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.SequentialScan, setup, packetSize);
        fileAccess.OutputCreated(path, stream);
        return stream;
    }
}

/// <summary>写出时重组的 TS 输出文件：写入的字节经 <see cref="AudioRebuildTsRewriter"/> 重组后写入文件。</summary>
internal sealed class AudioRebuildTsStream : FileStream
{
    private readonly AudioRebuildTsRewriter rewriter;

    internal AudioRebuildTsStream(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize,
        FileOptions options, AudioRebuildSetup setup, int processedOnlyPacketSize = 0)
        : base(path, mode, access, share, bufferSize, options) =>
        rewriter = new AudioRebuildTsRewriter(setup, processedOnlyPacketSize,
            (buffer, offset, count) => base.Write(buffer, offset, count), () => base.Flush(false));

    public override bool CanSeek => false;

    public override long Position
    {
        get => base.Position;
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => rewriter.Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer) => rewriter.Write(buffer);

    public override void WriteByte(byte value) => rewriter.Write([value]);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        rewriter.Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        rewriter.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush() => Flush(false);

    public override void Flush(bool flushToDisk)
    {
        rewriter.Flush();
        base.Flush(flushToDisk);
    }

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        rewriter.Flush();
        return base.FlushAsync(cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            rewriter.Complete();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        rewriter.Complete();
        return base.DisposeAsync();
    }
}

/// <summary>
/// 写出时重组的 TS 顺序写入调用方的流（如送往封装器的管道），重组规则与写文件时相同；不拥有目标流。
/// 释放时写完剩余部分；写出方失败时改用 <see cref="Abandon"/>，不再写出。
/// </summary>
internal sealed class AudioRebuildTransportStream : Stream
{
    private readonly Stream target;
    private readonly AudioRebuildSetup setup;
    private readonly AudioRebuildTsRewriter rewriter;
    private bool started;

    internal AudioRebuildTransportStream(Stream target, AudioRebuildSetup setup)
    {
        this.target = target;
        this.setup = setup;
        rewriter = new AudioRebuildTsRewriter(setup, 0, target.Write, target.Flush);
    }

    internal bool HasAudioRebuild => setup.Plan.HasWork;

    /// <summary>
    /// 由封装器写出的 TS（帧精确导出改由复用器写出时）：与写文件时一样不经重组，直接写入目标流；
    /// 这类输出已按轨道选择建立输出流。
    /// </summary>
    public Stream Bypass() => target;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        // 与写文件时打开输出一样计数：经过重组的输出流个数。
        if (!started)
        {
            started = true;
            if (setup.StreamCount++ > 0)
                throw new InvalidOperationException("Audio rebuilding supports a single output stream per export.");
        }
        rewriter.Write(buffer);
    }

    public override void WriteByte(byte value) => Write([value]);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
        rewriter.Flush();
        target.Flush();
    }

    public void Abandon() => rewriter.Complete(abandon: true);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            rewriter.Complete();
        base.Dispose(disposing);
    }
}

/// <summary>
/// 写出时重建音轨的输出流。每条重建音轨由一个或几个来源 PID 解码、编码而成（杜比 E 转码：杜比 E 轨本身；
/// 多轨合并：三条立体声音轨），第一个来源为锚定 PID，新音轨的包放在锚定 PID 的 PES 位置上。
/// 导出服务写入的 TS 字节逐包处理，除下面几类包外全部原样写出，保留原有的传输错误（CC 跳号、TEI、重复包、时间戳与 PCR 跳变）：
/// <list type="bullet">
/// <item>含来源音轨的 PMT：只换负载，保留各包包头（含 TEI 与 CC）和适配字段；新节目表变长时在后面补包、变短时去掉多余的包，
/// 该 PID 之后的 CC 按偏移接续，原有的跳号不变。CRC 错误、结构不完整的 PMT 原样保留。</item>
/// <item>来源包：保留原轨时原样复制；替换时由新音轨的包依次占用它们的位置，多余的位置删去，
/// 载有 PCR 的包改为只含适配字段的包，PCR 原样保留。</item>
/// <item>新音轨：每个编码帧一个 PES，放在与其时间对应的锚定 PES 之前；新 PID 的 CC 从 0 连续。</item>
/// <item>未选的轨道：包全部删去，PMT 中的条目一并去掉；若它承载节目的 PCR，带 PCR 的包改为只含适配字段的包。</item>
/// <item>指定了语言的轨道：只改写 PMT 中的语言，轨道的包原样写出。</item>
/// </list>
/// 来源包写入时即解码、编码。新音轨要比对应的来源帧提前放入，因此输出暂存到解码领先若干个锚定 PES 后再写出，
/// 暂存量有上限。损坏或缺失的来源帧在新音轨中表现为同样的间隙。检测会话收到的是最终写出的字节。
/// 重组后的字节经 <c>output</c> 写出：写文件时是 <see cref="AudioRebuildTsStream"/> 的基础文件流，
/// 写入调用方的流时是 <see cref="AudioRebuildTransportStream"/> 的目标流。
/// </summary>
internal sealed class AudioRebuildTsRewriter
{
    private const int PrescanBytes = 64 << 20;
    // 写出某个锚定 PES 前，解码至少要领先这么多个 PES，确保编码器延迟内的帧都已产生。
    private const int LookaheadPes = 8;
    // 暂存超过这个量（来源长时间中断）时不再等待解码，按已有的编码帧写出。
    private const int MaxHeldBytes = 64 << 20;
    private const int PacketBodySize = TsUtil.TsPacketSize;

    private sealed record EsEntry(int StreamType, int Pid, byte[] Info);

    private sealed record PmtInfo(int ProgramNumber, int PcrPid, IReadOnlyList<EsEntry> Streams);

    private sealed class OutputStream(int pid, int streamType, byte[] descriptors, byte streamId)
    {
        public int Pid { get; } = pid;
        public int StreamType { get; } = streamType;
        public byte[] Descriptors { get; } = descriptors;
        public byte StreamId { get; } = streamId;
        public int Continuity { get; set; }
    }

    private sealed class Track
    {
        public required int[] SourcePids { get; init; }
        public int AnchorPid => SourcePids[0];
        public required bool KeepOriginal { get; init; }
        /// <summary>新音轨在节目表中排在锚定来源之前（播放器默认选它）；否则排在之后。</summary>
        public required bool NewEntriesFirst { get; init; }
        /// <summary>承载节目 PCR 的来源 PID。</summary>
        public required HashSet<int> PcrPids { get; init; }
        public required List<AudioOutputChain> Chains { get; init; }
        // 按输出序号（Chains 下标）对应的 TS 输出；FLAC 独立文件没有。
        public required Dictionary<int, OutputStream> Streams { get; init; }
        public required Action<AudioRebuildSetup> MarkChanged { get; init; }
        public IAudioRebuildTranscoder? Transcoder { get; set; }
        // 解码端状态：各来源 PID 的 PES 组装。
        public Dictionary<int, PesAssembler> Assemblers { get; } = [];
        public Queue<(EncodedAudioUnit Unit, int Slot)> Units { get; } = new();
        public int ProcessedIndex => Transcoder?.ProcessedAnchorIndex ?? -1;
        // 写出端状态：锚定 PES 计数、各来源 PID 的上一个包（判断重复包）。
        public int PesIndex = -1;
        public Dictionary<int, byte[]> LastPackets { get; } = [];
        public Queue<byte[]> Pending { get; } = new();
    }

    private readonly AudioRebuildSetup setup;
    private readonly Action<byte[], int, int> output;
    private readonly Action flushOutput;
    private TsPacketLayout layout;
    private List<Track> tracks = [];
    // 来源 PID（含锚定 PID）到所属重建音轨。
    private Dictionary<int, Track> byPid = [];
    private PmtRewriter? pmt;
    private PacketWriter? writer;
    // 各节目的 PCR PID：删去的轨道若承载 PCR，PCR 仍要保留。
    private readonly HashSet<int> pcrPids = [];
    // 按 PID 索引的未选轨道表：逐包判断，比查集合快。
    private readonly bool[] excluded = new bool[0x2000];
    private bool initialized;
    private bool active;
    // 输出处理：重组后的字节经它写入文件与检测会话；没有设置输出处理时为 null。
    private TsOutputPostProcessor? processor;
    // 只做输出处理（封装器的输出）时的包长；为 0 表示按源文件检测并按设置重组。
    private readonly int processedOnlyPacketSize;
    private bool finishing;
    private bool closed;
    // 未凑满一个包的输入字节。
    private byte[] partial = [];
    private int partialLength;
    // 暂存的包（环形队列，包长固定）。
    private byte[] held = [];
    private int heldHead;
    private int heldCount;

    /// <param name="output">写出重组后的字节。</param>
    /// <param name="flushOutput">写出结束时刷新输出（只交给系统缓存，不强制落盘）。</param>
    internal AudioRebuildTsRewriter(AudioRebuildSetup setup, int processedOnlyPacketSize, Action<byte[], int, int> output,
        Action flushOutput)
    {
        this.setup = setup;
        this.processedOnlyPacketSize = processedOnlyPacketSize;
        this.output = output;
        this.flushOutput = flushOutput;
    }

    // 刷新只写出已确定的部分；暂存的包要等解码领先或写出结束。
    public void Flush() => writer?.Flush();

    /// <summary>
    /// 写出结束：冲出解码与编码器，写出全部暂存的包与剩余的新音轨。错误记入设置，不在释放时抛出。
    /// <paramref name="abandon"/> 为 true 时（写出方已失败）不再写出，只释放转码器与独立文件。
    /// </summary>
    public void Complete(bool abandon = false)
    {
        if (closed)
            return;
        closed = true;
        try
        {
            if (abandon)
                return;
            if (active && setup.Error is null)
            {
                foreach (var track in tracks)
                {
                    foreach (var pid in track.SourcePids)
                        if (track.Assemblers[pid].Index >= 0)
                            Deliver(track, pid);
                    track.Transcoder!.Finish((unit, slot) => track.Units.Enqueue((unit, slot)));
                    setup.DecodedFrames += track.Transcoder.DecodedFrames;
                }
                finishing = true;
                Drain();
                pmt!.FlushAll(writer!);
                foreach (var track in tracks)
                {
                    FlushPending(track, writer!, null);
                    EnqueueUnits(track, int.MaxValue);
                    FlushPending(track, writer!, null);
                }
                if (partialLength > 0)
                    writer!.WriteRaw(partial.AsSpan(0, partialLength));
                writer!.Flush();
                CompleteProcessing();
                flushOutput();
                // 节目表取自源文件，写出的内容可能不含其中一些来源音轨（例如只写出另一个节目）。
                foreach (var track in tracks.Where(track => track.Transcoder!.DecodedFrames > 0))
                {
                    setup.Changed = true;
                    track.MarkChanged(setup);
                }
            }
            else if (setup.Error is null)
            {
                CompleteProcessing();
                flushOutput();
            }
        }
        catch (Exception exception)
        {
            setup.Error ??= exception;
        }
        finally
        {
            foreach (var track in tracks)
            {
                track.Transcoder?.Dispose();
                if (track.Transcoder is null)
                    foreach (var chain in track.Chains)
                        chain.Dispose();
            }
            tracks = [];
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (!initialized)
            Initialize();
        if (!active)
        {
            Emit(data);
            return;
        }
        try
        {
            var size = layout.PacketSize;
            if (partialLength > 0)
            {
                var take = Math.Min(size - partialLength, data.Length);
                data[..take].CopyTo(partial.AsSpan(partialLength));
                partialLength += take;
                data = data[take..];
                if (partialLength < size)
                    return;
                Process(partial);
                partialLength = 0;
            }
            while (data.Length >= size)
            {
                // 只删轨道或改写语言时，连续的普通包（不删去、不是节目表）整块写出。
                var run = tracks.Count == 0 ? PlainRun(data) : 0;
                if (run > 0)
                {
                    writer!.WriteRun(data[..run]);
                    data = data[run..];
                    continue;
                }
                Process(data[..size]);
                data = data[size..];
            }
            data.CopyTo(partial);
            partialLength = data.Length;
        }
        catch (Exception exception)
        {
            setup.Error ??= exception;
            throw;
        }
    }

    /// <summary>开头连续可原样写出的包的总长度：同步字节正确、不是未选轨道、不是 PAT/PMT。</summary>
    private int PlainRun(ReadOnlySpan<byte> data)
    {
        var size = layout.PacketSize;
        var run = 0;
        while (run + size <= data.Length)
        {
            var body = layout.GetPacketBody(data.Slice(run, size));
            var pid = ((body[1] & 0x1F) << 8) | body[2];
            if (body[0] != TsUtil.TsSyncByte || pid == 0 || excluded[pid] || pmt!.IsPmtPid(pid))
                break;
            run += size;
        }
        return run;
    }

    // 输出只接受数组：派生的文件流中，基类的 Span 重载会转回派生类覆盖的数组重载。
    private void Emit(ReadOnlySpan<byte> data)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Length);
        try
        {
            data.CopyTo(buffer);
            EmitBlock(buffer, data.Length);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void EmitBlock(byte[] buffer, int count)
    {
        if (processor is not null)
            processor.Write(buffer.AsSpan(0, count));
        else
            WriteOutput(buffer, 0, count);
    }

    private void WriteOutput(byte[] buffer, int offset, int count)
    {
        output(buffer, offset, count);
        setup.Session?.Append(buffer.AsSpan(offset, count));
    }

    /// <summary>写出输出处理暂存的全部字节，并记下处理结果。</summary>
    private void CompleteProcessing()
    {
        if (processor is null)
            return;
        processor.Complete();
        setup.NullPacketsRemoved += processor.NullPacketsRemoved;
        setup.StuffingPacketsRemoved += processor.StuffingPacketsRemoved;
    }

    private void CreateProcessor(int packetSize)
    {
        var processing = setup.Processing;
        if (processing == TsOutputProcessing.None)
            return;
        setup.ProcessedStreamCount++;
        if (packetSize != PacketBodySize)
            processing &= ~TsOutputProcessing.RemoveStuffingPackets;
        if (processing != TsOutputProcessing.None)
            processor = new TsOutputPostProcessor(processing, packetSize, WriteOutput);
    }

    /// <summary>
    /// 首次写入时读取源文件开头的节目表，为每条要重建的音轨准备输出；既没有要重建的音轨、也没有要删去的轨道时原样写出。
    /// </summary>
    private void Initialize()
    {
        initialized = true;
        try
        {
            // 封装器的输出只做输出处理，不读取源文件。
            if (processedOnlyPacketSize > 0)
            {
                CreateProcessor(processedOnlyPacketSize);
                return;
            }
            layout = TsPacketLayout.Detect(setup.SourcePath);
            layout.RequireSupported();
            CreateProcessor(layout.PacketSize);
            var excludedPids = new HashSet<int>(setup.ExcludedPids);
            var work = setup.Tracks(excludedPids);
            // 只做输出处理时不重组，也不必预扫描源文件的节目表。
            if (work.Count == 0 && excludedPids.Count == 0 && setup.AudioLanguages.Count == 0)
                return;
            // 只删轨道时不分配新 PID，读到全部节目表即可停止预扫描。
            var programs = Prescan(setup.SourcePath, layout, CancellationToken.None, work.Count > 0, out var usedPids,
                out var pmtPids);
            pcrPids.UnionWith(programs.Values.Select(program => program.PcrPid));
            foreach (var pid in excludedPids.Where(pid => pid is >= 0 and < 0x2000))
                excluded[pid] = true;
            var atsc = programs.Values.Any(program => program.Streams.Any(stream => stream.StreamType is 0x81 or 0x87));
            var claimed = new HashSet<int>();
            foreach (var spec in work)
            {
                // 全部来源要在同一个节目中（分属不同节目的不合并）；一个 PID 只能属于一条重建音轨。
                var containing = programs.Values.Where(program =>
                    spec.SourcePids.All(pid => program.Streams.Any(stream => stream.Pid == pid))).ToArray();
                if (containing.Length == 0 || spec.SourcePids.Any(claimed.Contains))
                    continue;
                var track = CreateTrack(spec, containing, usedPids, atsc, setup, work.Count > 1);
                tracks.Add(track);
                claimed.UnionWith(spec.SourcePids);
                var sources = spec.SourcePids.Select(pid => containing.SelectMany(program => program.Streams)
                    .First(stream => stream.Pid == pid)).Select(stream => new AudioRebuildSource(stream.Pid, stream.StreamType, stream.Info))
                    .ToArray();
                track.Transcoder = spec.CreateTranscoder(track.Chains, sources);
            }
            if (tracks.Count == 0 && excludedPids.Count == 0 && setup.AudioLanguages.Count == 0)
                return;
            byPid = tracks.SelectMany(track => track.SourcePids.Select(pid => (pid, track)))
                .ToDictionary(pair => pair.pid, pair => pair.track);
            pmt = new PmtRewriter(byPid, excludedPids, setup.AudioLanguages, pcrPids, layout, pmtPids,
                () => setup.TracksRemoved = true);
            writer = new PacketWriter(EmitBlock, layout);
            partial = new byte[layout.PacketSize];
            // 只删轨道或改写语言时逐包直接写出，不需要暂存。
            if (tracks.Count > 0)
                held = new byte[layout.PacketSize * 4096];
            active = true;
        }
        catch (Exception exception)
        {
            setup.Error ??= exception;
            throw;
        }
    }

    // ---- 解码端：包写入时立即组装 PES 并解码 ----

    private void Process(ReadOnlySpan<byte> packet)
    {
        // 没有要重建的音轨时不必等待解码，直接写出。
        if (tracks.Count == 0)
        {
            WritePacket(packet);
            return;
        }
        var body = layout.GetPacketBody(packet);
        var pid = ((body[1] & 0x1F) << 8) | body[2];
        if (body[0] == TsUtil.TsSyncByte && byPid.TryGetValue(pid, out var track))
        {
            var assembler = track.Assemblers[pid];
            if (!assembler.IsDuplicate(body))
            {
                if ((body[1] & 0x40) != 0 && TryGetPayloadOffset(body, out _))
                {
                    if (assembler.Index >= 0)
                        Deliver(track, pid);
                    assembler.Start();
                }
                assembler.Append(body);
            }
        }
        Hold(packet);
        Drain();
    }

    private static void Deliver(Track track, int pid)
    {
        var assembler = track.Assemblers[pid];
        if (assembler.TryGetPayload(out var payload, out var pts))
            track.Transcoder!.Feed(pid, payload, pts, assembler.Index, (unit, slot) => track.Units.Enqueue((unit, slot)));
        else
            track.Transcoder!.Skip(pid, assembler.Index);
    }

    private void Hold(ReadOnlySpan<byte> packet)
    {
        var size = layout.PacketSize;
        var capacity = held.Length / size;
        if (heldCount == capacity)
        {
            var grown = new byte[held.Length * 2];
            for (var i = 0; i < heldCount; i++)
                held.AsSpan((heldHead + i) % capacity * size, size).CopyTo(grown.AsSpan(i * size));
            held = grown;
            heldHead = 0;
            capacity *= 2;
        }
        packet.CopyTo(held.AsSpan((heldHead + heldCount) % capacity * size, size));
        heldCount++;
    }

    // ---- 写出端：按顺序处理暂存的包，遇到还没解码到的锚定 PES 起点就停下 ----

    private void Drain()
    {
        var size = layout.PacketSize;
        while (heldCount > 0)
        {
            var capacity = held.Length / size;
            var packet = held.AsSpan(heldHead * size, size);
            if (!finishing && heldCount * (long)size < MaxHeldBytes && !Ready(packet))
                return;
            WritePacket(packet);
            heldHead = (heldHead + 1) % capacity;
            heldCount--;
        }
    }

    /// <summary>锚定 PES 起点要等解码领先到所需的位置；其他包随时可以写出。</summary>
    private bool Ready(ReadOnlySpan<byte> packet)
    {
        var body = layout.GetPacketBody(packet);
        var pid = ((body[1] & 0x1F) << 8) | body[2];
        if (body[0] != TsUtil.TsSyncByte || !byPid.TryGetValue(pid, out var track) || pid != track.AnchorPid ||
            (body[1] & 0x40) == 0 || !TryGetPayloadOffset(body, out _) || IsDuplicate(track, pid, body))
            return true;
        return track.ProcessedIndex >= track.PesIndex + 1 + Ahead(track) + LookaheadPes;
    }

    private void WritePacket(ReadOnlySpan<byte> packet)
    {
        var body = layout.GetPacketBody(packet);
        if (body[0] != TsUtil.TsSyncByte)
        {
            writer!.WriteRaw(packet);
            return;
        }
        var pid = ((body[1] & 0x1F) << 8) | body[2];
        if (excluded[pid])
        {
            setup.TracksRemoved = true;
            // 未选的轨道：只保留它承载的 PCR。
            if (pcrPids.Contains(pid) && HasPcr(body))
                writer!.WriteAdaptationOnly(packet, layout);
        }
        else if (byPid.TryGetValue(pid, out var track))
            WriteSourcePacket(track, pid, packet);
        else if (pmt!.Handles(pid, body))
            pmt.Push(pid, packet, writer!);
        else
            writer!.WriteRaw(packet);
    }

    // 来源 PES 有时只比 PTS 早十几毫秒到达。新包提前一个 PES 放入：保留原轨时插在 PES 起点之前；
    // 替换时新包分散在原包位置上，后面的包到得较晚，再提前一个 PES，保证每个新包都在其 PTS 之前到达。
    private static int Ahead(Track track) => track.KeepOriginal ? 1 : 2;

    private static bool IsDuplicate(Track track, int pid, ReadOnlySpan<byte> body) =>
        track.LastPackets.TryGetValue(pid, out var last) && (body[3] & 0x10) != 0 && body.SequenceEqual(last);

    /// <summary>
    /// 来源音轨的包：锚定 PID 的 PES 起点处放入到期的新包。保留原轨时原样写出；替换时新包依次占用各来源包的位置。
    /// </summary>
    private void WriteSourcePacket(Track track, int pid, ReadOnlySpan<byte> packet)
    {
        var body = layout.GetPacketBody(packet);
        var duplicate = IsDuplicate(track, pid, body);
        if (!track.LastPackets.TryGetValue(pid, out var last))
            track.LastPackets[pid] = last = new byte[PacketBodySize];
        body.CopyTo(last);
        if (pid == track.AnchorPid && !duplicate && (body[1] & 0x40) != 0 && TryGetPayloadOffset(body, out _))
        {
            track.PesIndex++;
            // 上一个 PES 位置没用完的新包先补在这里，再取本 PES 时段的编码帧。
            FlushPending(track, writer!, packet);
            EnqueueUnits(track, track.PesIndex + Ahead(track));
            if (track.KeepOriginal)
                FlushPending(track, writer!, packet);
        }
        if (track.KeepOriginal)
        {
            writer!.WriteRaw(packet);
            return;
        }
        // 替换：PCR 原样保留在只含适配字段的包中；其余位置由新包占用，没有新包时删去。
        if (track.PcrPids.Contains(pid) && HasPcr(body))
        {
            writer!.WriteAdaptationOnly(packet, layout);
            return;
        }
        if (duplicate)
            return;
        if (track.Pending.Count > 0)
            writer!.WriteBody(track.Pending.Dequeue(), packet);
    }

    private static void FlushPending(Track track, PacketWriter writer, ReadOnlySpan<byte> reference)
    {
        while (track.Pending.Count > 0)
            writer.WriteBody(track.Pending.Dequeue(), reference);
    }

    private static void EnqueueUnits(Track track, int slot)
    {
        while (track.Units.Count > 0 && track.Units.Peek().Slot <= slot)
        {
            var (unit, _) = track.Units.Dequeue();
            if (!track.Streams.TryGetValue(unit.OutputIndex, out var stream))
                continue;
            foreach (var body in Packetize(stream, unit))
                track.Pending.Enqueue(body);
        }
    }

    private static Track CreateTrack(AudioRebuildTrack spec, IReadOnlyList<PmtInfo> containing, HashSet<int> usedPids,
        bool atsc, AudioRebuildSetup setup, bool multipleTracks)
    {
        var pcr = spec.SourcePids.Where(pid => containing.Any(program => program.PcrPid == pid)).ToHashSet();
        var chains = new List<AudioOutputChain>();
        var streams = new Dictionary<int, OutputStream>();
        var outputPath = setup.SideFiles.OutputPath;
        var reuseOriginalPid = !spec.KeepOriginal && !pcr.Contains(spec.AnchorPid);
        var baseName = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!,
            Path.GetFileNameWithoutExtension(outputPath)) + (multipleTracks ? $".pid{spec.AnchorPid:X4}" : "");
        var flacNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (output, source, flacSuffix) in spec.Outputs)
            {
                Func<string>? createFlac = null;
                var separate = output.Codec == AudioOutputCodec.Flac && setup.FlacTracks is null;
                if (separate)
                {
                    var name = $"{baseName}{flacSuffix}.flac";
                    for (var n = 2; !flacNames.Add(name); n++)
                        name = $"{baseName}{flacSuffix}-{n}.flac";
                    createFlac = () => setup.SideFiles.CreateTemporary(name, setup.SourcePath);
                }
                var index = chains.Count;
                chains.Add(new AudioOutputChain(output, index, source, createFlac));
                if (separate)
                    continue;
                int pid;
                if (reuseOriginalPid)
                {
                    pid = spec.AnchorPid;
                    reuseOriginalPid = false;
                }
                else
                    pid = AllocatePid(usedPids, spec.AnchorPid);
                streams[index] = CreateStream(output, pid, atsc);
                if (output.Codec == AudioOutputCodec.Flac)
                {
                    var (channels, mask, configuration, _) = chains[index].EncoderParameters();
                    setup.FlacTracks!.Add(pid, channels, mask, configuration);
                }
            }
            var track = new Track
            {
                SourcePids = spec.SourcePids, KeepOriginal = spec.KeepOriginal, NewEntriesFirst = spec.NewEntriesFirst,
                PcrPids = pcr, Chains = chains, Streams = streams, MarkChanged = spec.MarkChanged
            };
            foreach (var pid in spec.SourcePids)
                track.Assemblers[pid] = new PesAssembler();
            return track;
        }
        catch
        {
            foreach (var chain in chains)
                chain.Dispose();
            throw;
        }
    }

    private static OutputStream CreateStream(AudioOutput output, int pid, bool atsc)
    {
        var descriptors = new List<byte>();
        int streamType;
        byte streamId = 0xBD;
        switch (output.Codec)
        {
            case AudioOutputCodec.Ac3:
                streamType = atsc ? 0x81 : 0x06;
                descriptors.AddRange(atsc ? [0x05, 4, (byte)'A', (byte)'C', (byte)'-', (byte)'3'] : [0x6A, 1, 0x00]);
                break;
            case AudioOutputCodec.Eac3:
                streamType = atsc ? 0x87 : 0x06;
                descriptors.AddRange(atsc ? [0x05, 4, (byte)'E', (byte)'A', (byte)'C', (byte)'3'] : [0x7A, 1, 0x00]);
                break;
            case AudioOutputCodec.Aac:
                streamType = 0x0F;
                streamId = 0xC0;
                break;
            case AudioOutputCodec.Flac:
                streamType = TransportFlacTracks.StreamType;
                break;
            default:
                streamType = 0x06;
                descriptors.AddRange([0x05, 4, (byte)'B', (byte)'S', (byte)'S', (byte)'D']);
                break;
        }
        if (output.Language.Length == 3)
        {
            descriptors.AddRange([0x0A, 4]);
            descriptors.AddRange(Encoding.ASCII.GetBytes(output.Language));
            descriptors.Add(0x00);
        }
        return new OutputStream(pid, streamType, descriptors.ToArray(), streamId);
    }

    private static int AllocatePid(HashSet<int> used, int near)
    {
        for (var pid = near + 1; pid <= TsPidAllocator.LastPid; pid++)
            if (used.Add(pid))
                return pid;
        if (TsPidAllocator.TryTakeNext(used, out var next))
            return next;
        throw new InvalidOperationException("No free PID is available for the rebuilt audio.");
    }

    // ---- 预扫描：读取开头的 PAT/PMT 与已使用的 PID ----

    /// <param name="allPids">读满预扫描范围以收集已使用的 PID（为新音轨分配 PID 时需要）；否则读到全部节目表即停止。</param>
    private static Dictionary<int, PmtInfo> Prescan(string path, TsPacketLayout layout, CancellationToken token, bool allPids,
        out HashSet<int> usedPids, out HashSet<int> pmtPidSet)
    {
        usedPids = [0x0000, 0x0001, 0x0002, 0x1FFF];
        for (var pid = 0x10; pid < 0x20; pid++)
            usedPids.Add(pid);
        var pmtPids = new Dictionary<int, int>();
        pmtPidSet = [];
        var sections = new Dictionary<int, List<byte>>();
        var programs = new Dictionary<int, PmtInfo>();
        using var stream = MediaFileUtil.OpenRead(path, 1 << 20, FileOptions.SequentialScan);
        stream.Position = layout.PacketOffset;
        var packet = new byte[layout.PacketSize];
        long read = 0;
        while (read < PrescanBytes && stream.ReadAtLeast(packet, packet.Length, throwOnEndOfStream: false) == packet.Length)
        {
            read += packet.Length;
            if ((read & 0xFFFFF) == 0)
                token.ThrowIfCancellationRequested();
            var body = layout.GetPacketBody(packet);
            if (body[0] != TsUtil.TsSyncByte)
                continue;
            var pid = ((body[1] & 0x1F) << 8) | body[2];
            usedPids.Add(pid);
            if (pid != 0 && !pmtPids.ContainsKey(pid))
                continue;
            if (!TryGetPayloadOffset(body, out var payloadOffset))
                continue;
            var payloadStart = (body[1] & 0x40) != 0;
            if (payloadStart)
            {
                var pointer = body[payloadOffset];
                var start = payloadOffset + 1 + pointer;
                if (start >= PacketBodySize)
                    continue;
                sections[pid] = [.. body[start..]];
            }
            else if (sections.TryGetValue(pid, out var partial))
                partial.AddRange(body[payloadOffset..]);
            else
                continue;
            var section = sections[pid];
            if (section.Count < 3)
                continue;
            var length = 3 + (((section[1] & 0x0F) << 8) | section[2]);
            if (section.Count < length)
                continue;
            var bytes = section.GetRange(0, length).ToArray();
            sections.Remove(pid);
            if (!TsPsiSectionBuilder.HasValidCrc(bytes))
                continue;
            if (pid == 0 && bytes[0] == 0x00)
            {
                for (var offset = 8; offset + 4 <= length - 4; offset += 4)
                {
                    var number = (bytes[offset] << 8) | bytes[offset + 1];
                    var pmt = ((bytes[offset + 2] & 0x1F) << 8) | bytes[offset + 3];
                    if (number != 0)
                    {
                        pmtPids[pmt] = number;
                        usedPids.Add(pmt);
                    }
                }
            }
            else if (bytes[0] == 0x02 && ParsePmt(bytes) is { } info)
            {
                programs[info.ProgramNumber] = info;
                usedPids.Add(info.PcrPid);
                foreach (var entry in info.Streams)
                    usedPids.Add(entry.Pid);
                if (!allPids && pmtPids.Values.All(programs.ContainsKey))
                    break;
            }
        }
        pmtPidSet.UnionWith(pmtPids.Keys);
        return programs;
    }

    private static PmtInfo? ParsePmt(ReadOnlySpan<byte> section)
    {
        if (section.Length < 16 || section[0] != 0x02)
            return null;
        var programNumber = (section[3] << 8) | section[4];
        var pcrPid = ((section[8] & 0x1F) << 8) | section[9];
        var infoLength = ((section[10] & 0x0F) << 8) | section[11];
        var offset = 12 + infoLength;
        var end = section.Length - 4;
        var streams = new List<EsEntry>();
        while (offset + 5 <= end)
        {
            var type = section[offset];
            var pid = ((section[offset + 1] & 0x1F) << 8) | section[offset + 2];
            var esLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            if (offset + 5 + esLength > end)
                return null;
            streams.Add(new EsEntry(type, pid, section.Slice(offset + 5, esLength).ToArray()));
            offset += 5 + esLength;
        }
        return offset == end ? new PmtInfo(programNumber, pcrPid, streams) : null;
    }

    /// <summary>
    /// 按设置改写 PMT 的流列表：新音轨写在锚定来源的位置（之前或之后），替换时去掉各来源的条目。
    /// <paramref name="languages"/> 中的来源条目改写语言。不含来源音轨、未选轨道与这些条目的节目返回 null（原样保留）。
    /// </summary>
    private static byte[]? RewritePmt(ReadOnlySpan<byte> section, PmtInfo info, IReadOnlyDictionary<int, Track> byPid,
        IReadOnlySet<int> excluded, IReadOnlyDictionary<int, string> languages)
    {
        if (!info.Streams.Any(stream => excluded.Contains(stream.Pid) || byPid.ContainsKey(stream.Pid) ||
                                        languages.ContainsKey(stream.Pid)))
            return null;
        var infoLength = ((section[10] & 0x0F) << 8) | section[11];
        var result = new List<byte>(section[..(12 + infoLength)].ToArray());
        foreach (var entry in info.Streams)
        {
            if (excluded.Contains(entry.Pid))
                continue;
            if (!byPid.TryGetValue(entry.Pid, out var track))
            {
                AppendSource(entry);
                continue;
            }
            var anchor = entry.Pid == track.AnchorPid;
            if (anchor && track.NewEntriesFirst)
                AppendNewEntries(result, track);
            if (track.KeepOriginal)
                AppendSource(entry);
            if (anchor && !track.NewEntriesFirst)
                AppendNewEntries(result, track);
        }
        var sectionLength = result.Count + 4 - 3;
        if (sectionLength > 1021)
            return null;
        result[1] = (byte)((result[1] & 0xF0) | (sectionLength >> 8));
        result[2] = (byte)sectionLength;
        result.AddRange(new byte[4]);
        var bytes = result.ToArray();
        TsPsiSectionBuilder.WriteCrc(bytes);
        return bytes;

        void AppendSource(EsEntry entry) => AppendEntry(result, entry.StreamType, entry.Pid,
            languages.TryGetValue(entry.Pid, out var language) ? TsTrackLanguageDescriptor.Set(entry.Info, language) : entry.Info);
    }

    private static void AppendNewEntries(List<byte> section, Track track)
    {
        foreach (var stream in track.Streams.OrderBy(pair => pair.Key).Select(pair => pair.Value))
            AppendEntry(section, stream.StreamType, stream.Pid, stream.Descriptors);
    }

    private static void AppendEntry(List<byte> section, int type, int pid, byte[] info)
    {
        section.Add((byte)type);
        section.Add((byte)(0xE0 | (pid >> 8)));
        section.Add((byte)pid);
        section.Add((byte)(0xF0 | (info.Length >> 8)));
        section.Add((byte)info.Length);
        section.AddRange(info);
    }

    /// <summary>组装一个 PID 的 PES，PTS 展开 33 位回绕；连续计数相同且内容相同的重复包跳过（写出端用同一规则计数）。</summary>
    private sealed class PesAssembler
    {
        private readonly List<byte> data = [];
        private readonly byte[] last = new byte[PacketBodySize];
        private bool hasLast;
        private long previousPts = TSCutter.FFmpeg.NativeMethods.AV_NOPTS_VALUE;

        public int Index { get; private set; } = -1;

        public bool IsDuplicate(ReadOnlySpan<byte> body)
        {
            var duplicate = hasLast && (body[3] & 0x10) != 0 && body.SequenceEqual(last);
            body.CopyTo(last);
            hasLast = true;
            return duplicate;
        }

        public void Start()
        {
            Index++;
            data.Clear();
        }

        public void Append(ReadOnlySpan<byte> body)
        {
            if (Index < 0 || !TryGetPayloadOffset(body, out var offset))
                return;
            data.AddRange(body[offset..]);
        }

        public bool TryGetPayload(out ReadOnlySpan<byte> payload, out long pts)
        {
            payload = default;
            pts = TSCutter.FFmpeg.NativeMethods.AV_NOPTS_VALUE;
            var bytes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(data);
            if (bytes.Length < 9 || bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1)
                return false;
            var headerLength = bytes[8];
            var start = 9 + headerLength;
            if (start > bytes.Length)
                return false;
            var length = (bytes[4] << 8) | bytes[5];
            var end = length == 0 ? bytes.Length : Math.Min(bytes.Length, 6 + length);
            if ((bytes[7] & 0x80) != 0 && headerLength >= 5)
            {
                var raw = TsTimestampFieldCodec.ReadPesTimestamp(bytes.Slice(9, 5));
                pts = previousPts == TSCutter.FFmpeg.NativeMethods.AV_NOPTS_VALUE ? raw : Unwrap(raw, previousPts);
                previousPts = pts;
            }
            if (end <= start)
                return false;
            payload = bytes[start..end];
            return true;
        }
    }

    /// <summary>按上一个时间戳展开 33 位 PTS 回绕。</summary>
    internal static long Unwrap(long raw, long previous)
    {
        const long wrap = 1L << 33;
        var candidate = previous - (previous % wrap + wrap) % wrap + raw;
        if (candidate - previous > wrap / 2)
            candidate -= wrap;
        else if (previous - candidate > wrap / 2)
            candidate += wrap;
        return candidate;
    }

    /// <summary>一个编码帧打包为一个 PES（只带 PTS），切成 TS 包，最后一包用适配字段填充。</summary>
    private static IEnumerable<byte[]> Packetize(OutputStream stream, EncodedAudioUnit unit)
    {
        var pesLength = 3 + 5 + unit.Data.Length;
        var pes = new byte[6 + pesLength];
        pes[0] = 0; pes[1] = 0; pes[2] = 1; pes[3] = stream.StreamId;
        if (pesLength <= 0xFFFF)
        {
            pes[4] = (byte)(pesLength >> 8);
            pes[5] = (byte)pesLength;
        }
        pes[6] = 0x84; // 数据对齐
        pes[7] = 0x80; // 只有 PTS
        pes[8] = 5;
        var pts = unit.Pts90k & ((1L << 33) - 1);
        pes[9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
        pes[10] = (byte)(pts >> 22);
        pes[11] = (byte)(0x01 | ((pts >> 14) & 0xFE));
        pes[12] = (byte)(pts >> 7);
        pes[13] = (byte)(0x01 | ((pts << 1) & 0xFE));
        unit.Data.CopyTo(pes, 14);
        var packets = new List<byte[]>();
        var offset = 0;
        while (offset < pes.Length)
        {
            var body = new byte[PacketBodySize];
            var remaining = pes.Length - offset;
            body[0] = TsUtil.TsSyncByte;
            body[1] = (byte)((offset == 0 ? 0x40 : 0) | (stream.Pid >> 8));
            body[2] = (byte)stream.Pid;
            var cc = stream.Continuity;
            stream.Continuity = (cc + 1) & 0x0F;
            if (remaining >= 184)
            {
                body[3] = (byte)(0x10 | cc);
                pes.AsSpan(offset, 184).CopyTo(body.AsSpan(4));
                offset += 184;
            }
            else
            {
                body[3] = (byte)(0x30 | cc);
                var adaptation = 184 - remaining - 1;
                body[4] = (byte)adaptation;
                if (adaptation > 0)
                {
                    body[5] = 0x00;
                    body.AsSpan(6, adaptation - 1).Fill(0xFF);
                }
                pes.AsSpan(offset, remaining).CopyTo(body.AsSpan(5 + adaptation));
                offset += remaining;
            }
            packets.Add(body);
        }
        return packets;
    }

    private static bool HasPcr(ReadOnlySpan<byte> body) =>
        (body[3] & 0x20) != 0 && body[4] > 0 && (body[5] & 0x10) != 0;

    /// <summary>负载在包体中的起点；没有负载或适配字段越界时返回 false。</summary>
    internal static bool TryGetPayloadOffset(ReadOnlySpan<byte> body, out int offset)
    {
        offset = 4;
        var control = (body[3] >> 4) & 0x03;
        if ((control & 0x01) == 0)
            return false;
        if ((control & 0x02) != 0)
            offset += 1 + body[4];
        return offset < PacketBodySize;
    }

    /// <summary>
    /// 写出包：先攒成大块再写入输出（及检测会话）。188 字节 TS 直接写出包体；192 字节 M2TS 的新包沿用参考包
    /// （所占位置或前一个包）的到达时间戳。
    /// </summary>
    private sealed class PacketWriter(Action<byte[], int> output, TsPacketLayout layout)
    {
        private readonly byte[] prefix = new byte[TsPacketLayout.M2tsHeaderSize];
        private readonly byte[] buffer = new byte[1 << 20];
        private int used;

        public void WriteRaw(ReadOnlySpan<byte> bytes)
        {
            if (layout.IsM2ts && bytes.Length == layout.PacketSize)
                bytes[..TsPacketLayout.M2tsHeaderSize].CopyTo(prefix);
            Put(bytes);
        }

        /// <summary>整块写出连续的原包；M2TS 记下最后一包的到达时间戳，供随后新增的包沿用。</summary>
        public void WriteRun(ReadOnlySpan<byte> packets)
        {
            if (layout.IsM2ts)
                packets[^layout.PacketSize..][..TsPacketLayout.M2tsHeaderSize].CopyTo(prefix);
            while (packets.Length > 0)
            {
                var count = Math.Min(packets.Length, buffer.Length);
                Put(packets[..count]);
                packets = packets[count..];
            }
        }

        public void WriteBody(ReadOnlySpan<byte> body, ReadOnlySpan<byte> reference)
        {
            if (layout.IsM2ts)
            {
                if (reference.Length == layout.PacketSize)
                    reference[..TsPacketLayout.M2tsHeaderSize].CopyTo(prefix);
                Put(prefix);
            }
            Put(body);
        }

        public void Flush()
        {
            if (used == 0)
                return;
            output(buffer, used);
            used = 0;
        }

        private void Put(ReadOnlySpan<byte> bytes)
        {
            if (used + bytes.Length > buffer.Length)
                Flush();
            bytes.CopyTo(buffer.AsSpan(used));
            used += bytes.Length;
        }

        /// <summary>保留包头与适配字段（PCR），去掉负载并以填充字节补满；CC 不变（无负载的包不计数）。</summary>
        public void WriteAdaptationOnly(ReadOnlySpan<byte> packet, TsPacketLayout packetLayout)
        {
            var body = packetLayout.GetPacketBody(packet);
            var result = new byte[PacketBodySize];
            body[..4].CopyTo(result);
            result[1] &= 0xBF;
            result[3] = (byte)((result[3] & 0xCF) | 0x20);
            var adaptationLength = Math.Min((int)body[4], 183);
            body.Slice(5, adaptationLength).CopyTo(result.AsSpan(5));
            result[4] = 183;
            result.AsSpan(5 + adaptationLength).Fill(0xFF);
            WriteBody(result, packet);
        }
    }

    /// <summary>
    /// 改写含来源音轨、未选轨道或要改写语言的轨道的 PMT：在 PMT PID 上缓存一个完整段的包，完整且 CRC 正确时按原包位置写入新段，
    /// 否则原样写出。PMT PID 由 PAT 确定，写出时随 PAT 更新；完整的 PMT 同时更新各节目的 PCR PID。
    /// </summary>
    private sealed class PmtRewriter(IReadOnlyDictionary<int, Track> byPid, IReadOnlySet<int> excluded,
        IReadOnlyDictionary<int, string> languages, HashSet<int> pcrPids, TsPacketLayout layout, IEnumerable<int> knownPmtPids, Action onRemoved)
    {
        private readonly Dictionary<int, State> states = [];
        // 按 PID 索引，逐包判断。
        private readonly bool[] pmtPids = PidTable(knownPmtPids);
        private readonly List<byte> patSection = [];

        private sealed class State
        {
            public List<byte[]> Packets { get; } = [];
            public List<byte> Section { get; } = [];
            public int Expected = -1;
            public int CcOffset;
            public int LastCc = -1;
        }

        public bool Handles(int pid, ReadOnlySpan<byte> body)
        {
            if (pid == 0)
            {
                TrackPat(body);
                return false;
            }
            return pmtPids[pid];
        }

        public bool IsPmtPid(int pid) => pmtPids[pid];

        private static bool[] PidTable(IEnumerable<int> pids)
        {
            var table = new bool[0x2000];
            foreach (var pid in pids)
                table[pid & 0x1FFF] = true;
            return table;
        }

        private void TrackPat(ReadOnlySpan<byte> body)
        {
            if (!TryGetPayloadOffset(body, out var offset))
                return;
            if ((body[1] & 0x40) != 0)
            {
                var start = offset + 1 + body[offset];
                if (start >= PacketBodySize)
                    return;
                patSection.Clear();
                patSection.AddRange(body[start..].ToArray());
            }
            else if (patSection.Count > 0)
                patSection.AddRange(body[offset..].ToArray());
            if (patSection.Count < 3)
                return;
            var length = 3 + (((patSection[1] & 0x0F) << 8) | patSection[2]);
            if (patSection.Count < length)
                return;
            var section = patSection.GetRange(0, length).ToArray();
            patSection.Clear();
            if (section[0] != 0x00 || !TsPsiSectionBuilder.HasValidCrc(section))
                return;
            for (var i = 8; i + 4 <= length - 4; i += 4)
            {
                var number = (section[i] << 8) | section[i + 1];
                if (number != 0)
                    pmtPids[((section[i + 2] & 0x1F) << 8) | section[i + 3]] = true;
            }
        }

        public void Push(int pid, ReadOnlySpan<byte> packet, PacketWriter writer)
        {
            if (!states.TryGetValue(pid, out var state))
                states[pid] = state = new State();
            var body = layout.GetPacketBody(packet);
            var hasPayload = TryGetPayloadOffset(body, out var offset);
            if (hasPayload && (body[1] & 0x40) != 0)
            {
                Flush(state, writer);
                var pointer = body[offset];
                var start = offset + 1 + pointer;
                // 段不从负载开头开始（前面接着上一段的尾部）时不改写。
                if (pointer != 0 || start >= PacketBodySize || body[start] != 0x02)
                {
                    WriteShifted(state, packet, writer);
                    return;
                }
                state.Packets.Add(packet.ToArray());
                state.Section.AddRange(body[start..].ToArray());
                state.Expected = 3 + (((body[start + 1] & 0x0F) << 8) | body[start + 2]);
                TryComplete(state, writer);
                return;
            }
            if (state.Packets.Count > 0 && hasPayload)
            {
                state.Packets.Add(packet.ToArray());
                state.Section.AddRange(body[offset..].ToArray());
                TryComplete(state, writer);
                return;
            }
            WriteShifted(state, packet, writer);
        }

        private void TryComplete(State state, PacketWriter writer)
        {
            if (state.Expected < 0 || state.Section.Count < state.Expected)
                return;
            var section = state.Section.GetRange(0, state.Expected).ToArray();
            var tail = state.Section.Skip(state.Expected);
            byte[]? rewritten = null;
            if (tail.All(value => value == 0xFF) && TsPsiSectionBuilder.HasValidCrc(section) && ParsePmt(section) is { } info)
            {
                pcrPids.Add(info.PcrPid);
                rewritten = RewritePmt(section, info, byPid, excluded, languages);
                if (rewritten is not null && info.Streams.Any(stream => excluded.Contains(stream.Pid)))
                    onRemoved();
            }
            if (rewritten is null)
            {
                Flush(state, writer);
                return;
            }
            var packets = state.Packets.ToArray();
            Reset(state);
            var written = 0;
            var position = 0;
            byte[]? lastPacket = null;
            for (var i = 0; i < packets.Length && position < rewritten.Length; i++)
            {
                var packet = packets[i];
                var body = layout.GetPacketBody(packet.AsSpan());
                TryGetPayloadOffset(body, out var offset);
                if (i == 0)
                    body[offset++] = 0;
                var count = Math.Min(PacketBodySize - offset, rewritten.Length - position);
                rewritten.AsSpan(position, count).CopyTo(body[offset..]);
                body[(offset + count)..].Fill(0xFF);
                position += count;
                ShiftCc(state, body);
                writer.WriteRaw(packet);
                lastPacket = packet;
                written++;
            }
            // 原有的包用完后补包；新段较短时多出的原包删去。CC 偏移使该 PID 之后的包接续。
            while (position < rewritten.Length)
            {
                var body = new byte[PacketBodySize];
                var template = layout.GetPacketBody(lastPacket!.AsSpan());
                body[0] = TsUtil.TsSyncByte;
                body[1] = (byte)(template[1] & 0x1F);
                body[2] = template[2];
                var cc = (state.LastCc + 1) & 0x0F;
                body[3] = (byte)(0x10 | cc);
                state.LastCc = cc;
                state.CcOffset++;
                var count = Math.Min(184, rewritten.Length - position);
                rewritten.AsSpan(position, count).CopyTo(body.AsSpan(4));
                body.AsSpan(4 + count).Fill(0xFF);
                position += count;
                writer.WriteBody(body, lastPacket);
            }
            state.CcOffset -= packets.Length - written;
        }

        private static void Reset(State state)
        {
            state.Packets.Clear();
            state.Section.Clear();
            state.Expected = -1;
        }

        private void Flush(State state, PacketWriter writer)
        {
            foreach (var packet in state.Packets)
                WriteShifted(state, packet, writer);
            Reset(state);
        }

        public void FlushAll(PacketWriter writer)
        {
            // 文件尾不完整的段原样写出。
            foreach (var state in states.Values)
                Flush(state, writer);
        }

        private void WriteShifted(State state, ReadOnlySpan<byte> packet, PacketWriter writer)
        {
            if (state.CcOffset == 0)
            {
                var original = layout.GetPacketBody(packet);
                if ((original[3] & 0x10) != 0)
                    state.LastCc = original[3] & 0x0F;
                writer.WriteRaw(packet);
                return;
            }
            var copy = packet.ToArray();
            ShiftCc(state, layout.GetPacketBody(copy.AsSpan()));
            writer.WriteRaw(copy);
        }

        private static void ShiftCc(State state, Span<byte> body)
        {
            if ((body[3] & 0x10) == 0)
                return;
            var cc = ((body[3] & 0x0F) + state.CcOffset) & 0x0F;
            body[3] = (byte)((body[3] & 0xF0) | cc);
            state.LastCc = cc;
        }
    }
}
