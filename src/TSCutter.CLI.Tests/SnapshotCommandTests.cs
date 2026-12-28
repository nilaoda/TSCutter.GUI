using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using FFmpeg.AutoGen.Abstractions;
using TSCutter.Core.Media;
using TSCutter.FFmpeg;
using TSCutter.FFmpeg.Editing;
using TSCutter.FFmpeg.Media;
using Xunit;

namespace TSCutter.CLI.Tests;

/// <summary>
/// snapshot：参数错误在读取媒体之前报告且不写文件；截到的画面按素材顶部编码的帧号核对，
/// 默认取在该时刻或之后显示的第一帧，--keyframe 取不晚于该时刻的关键帧；批量输出按画面时间命名。
/// 带帧号的素材由 tools/prepare-test-media.py --group frameaccurate 生成。
/// </summary>
[Collection(nameof(ConsoleCollection))]
public sealed class SnapshotCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tscutter-snapshot-{Guid.NewGuid():N}");

    public SnapshotCommandTests() => Directory.CreateDirectory(_directory);

    private string Source => Path.Combine(_directory, "source.ts");

    private static string Sample(string name) =>
        Path.Combine(Path.GetDirectoryName(FFmpegMediaFactAttribute.Sample)!, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不覆盖测试断言。
        }
    }

    [Theory]
    [InlineData("Missing required option --output.")]
    [InlineData("Invalid time \"abc\"", "-o", "{out}", "--at", "abc")]
    [InlineData("Invalid time \"-1\"", "-o", "{out}", "--at=-1")]
    [InlineData("Invalid time \"1:60\"", "-o", "{out}", "--at", "1:60")]
    [InlineData("Invalid time \"1:60:00\"", "-o", "{out}", "--at", "1:60:00")]
    [InlineData("Invalid count \"0\"", "-o", "{dir}", "--count", "0")]
    [InlineData("Invalid count \"10001\"", "-o", "{dir}", "--count", "10001")]
    [InlineData("Invalid interval \"0\"", "-o", "{dir}", "--every", "0")]
    [InlineData("Invalid quality \"101\"", "-o", "{out}", "--quality", "101")]
    [InlineData("Invalid value \"0\" for --width", "-o", "{out}", "--width", "0")]
    [InlineData("Invalid value 'bmp' for --image-format", "-o", "{out}", "--image-format", "bmp")]
    [InlineData("Use only one of --at, --count and --every.", "-o", "{dir}", "--at", "1", "--count", "3")]
    [InlineData("Use only one of --at, --count and --every.", "-o", "{dir}", "--count", "3", "--every", "2")]
    [InlineData("Use --width or --height, not both", "-o", "{out}", "--width", "320", "--height", "180")]
    [InlineData("--quality only applies to JPG images.", "-o", "{out}", "--image-format", "png", "--quality", "80")]
    public async Task InvalidArgumentsAreRejectedBeforeReadingTheInput(string message, params string[] args)
    {
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        var result = await RunAsync(ExitCodes.InvalidArguments,
            ["snapshot", Source, .. args.Select(arg => arg.Replace("{out}", Output("out.png")).Replace("{dir}", Output("shots")))]);
        Assert.Contains(message, result.Error);
        AssertOnlyFiles("source.ts");
    }

    [Theory]
    [InlineData("The output must be a .png or .jpg file", "-o", "{out}.bmp")]
    [InlineData("The output must be a .png or .jpg file", "-o", "{out}")]
    [InlineData("Several images are written to a folder", "-o", "{out}.png", "--count", "3")]
    [InlineData("Several images are written to a folder", "-o", "{out}.jpg", "--at", "1", "--at", "2")]
    [InlineData("The output extension .jpg does not match --image-format png.", "-o", "{out}.jpg", "--image-format", "png")]
    [InlineData("--quality only applies to JPG images.", "-o", "{out}.png", "--quality", "80")]
    [InlineData("--quality only applies to JPG images.", "-o", "{dir}", "--count", "2", "--quality", "80")]
    public async Task OutputsThatCannotHoldTheImagesAreRejectedWithoutWriting(string message, params string[] args)
    {
        RepairCommandTests.WriteStream(Source, 10, _ => true);
        var result = await RunAsync(ExitCodes.InvalidArguments,
            ["snapshot", Source, .. args.Select(arg => arg.Replace("{out}", Output("out")).Replace("{dir}", Output("shots")))]);
        Assert.Contains(message, result.Error);
        AssertOnlyFiles("source.ts");
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("95.5", 95.5)]
    [InlineData("12:30", 750)]
    [InlineData("12:30.25", 750.25)]
    [InlineData("01:02:03.500", 3723.5)]
    [InlineData("100:00:00", 360000)]
    public void SnapshotTimesAcceptSecondsAndClockTime(string value, double expected)
    {
        Assert.True(CLICommands.TryParseSnapshotTime(value, out var seconds));
        Assert.Equal(expected, seconds, 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData(":")]
    [InlineData("1:")]
    [InlineData("1:2:3:4")]
    [InlineData("1:-2")]
    [InlineData("1,5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void InvalidSnapshotTimesAreRejected(string value) =>
        Assert.False(CLICommands.TryParseSnapshotTime(value, out _));

    [Fact]
    public void FileTimeMatchesTheDesktopFileName() =>
        Assert.Equal("01.02.03.504", Commands.FileTime(3723.504));

    [Theory]
    [InlineData(720, 576, 64, 45, 1024, 576)]
    [InlineData(1440, 1080, 4, 3, 1920, 1080)]
    [InlineData(1920, 1080, 1, 1, 1920, 1080)]
    [InlineData(720, 576, 0, 1, 720, 576)]
    public void NonSquarePixelsAreScaledToTheDisplayWidth(int width, int height, int num, int den, int expectedWidth,
        int expectedHeight)
    {
        var (displayWidth, displayHeight) = DisplayGeometry.CalculateDisplayPixelSize(width, height, num, den);
        var corrected = DisplayGeometry.CorrectedWidth(width, height, displayWidth, displayHeight,
            DisplayGeometry.RequiresSampleAspectRatioCorrection(num, den));
        Assert.Equal((expectedWidth, expectedHeight), (corrected, height));
    }

    [Theory]
    [InlineData(1024, 576, 640, null, 640, 360)]
    [InlineData(1024, 576, null, 288, 512, 288)]
    [InlineData(1024, 576, null, null, 1024, 576)]
    [InlineData(1, 1000, 1, null, 1, 1000)]
    [InlineData(1000, 1, 10, null, 10, 1)]
    public void RequestedSizeKeepsTheAspectRatio(int width, int height, int? requestedWidth, int? requestedHeight,
        int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight),
            FrameSnapshotReader.OutputSize(width, height, requestedWidth, requestedHeight));

    [Fact]
    public void UniformPointsTakeTheMiddleOfEachPart()
    {
        Assert.Equal(new[] { 1.5, 4.5, 7.5, 10.5 }, SamplingPoints.Uniform(12, 4));
        Assert.Equal(new double[] { 0, 5, 10 }, SamplingPoints.Interval(12, 5));
        Assert.Equal(new double[] { 0, 5 }, SamplingPoints.Interval(10, 5));
        Assert.Empty(SamplingPoints.Uniform(0, 4));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 3)]
    [InlineData(64, 33)]
    [InlineData(301, 17)]
    public void PngWriterRoundTripsBgraPixels(int width, int height)
    {
        var stride = width * 4 + 12;
        var bgra = new byte[stride * height];
        var random = new Random(width * 1000 + height);
        random.NextBytes(bgra);
        using var stream = new MemoryStream();
        PngWriter.WriteBgra(stream, bgra, width, height, stride);
        var image = TestPng.Decode(stream.ToArray());
        Assert.Equal((width, height), (image.Width, image.Height));
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var source = y * stride + x * 4;
            Assert.Equal((bgra[source + 2], bgra[source + 1], bgra[source]), image.Pixel(x, y));
        }
    }

    [FFmpegMediaFact]
    public async Task WithoutATimeTheFirstFrameIsCaptured()
    {
        var output = Output("first.png");
        var result = await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", output);
        var image = Assert.Single(Images(result));
        Assert.Equal(0, image.GetProperty("time").GetDouble());
        Assert.True(image.GetProperty("keyframe").GetBoolean());
        Assert.Equal(output, image.GetProperty("output").GetString());
        Assert.Equal(0, FrameNumber(TestPng.Decode(File.ReadAllBytes(output))));
    }

    [FFmpegMediaFact]
    public async Task TimesCaptureTheFirstFrameShownAtOrAfterThem()
    {
        // 29.97 帧/秒：第 30 帧在 1.001 秒显示，1 秒处取它；第 45 帧在 1.5015 秒。
        var result = await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", Output("shots"),
            "--at", "1", "--at", "00:00:01.5015", "--at", "1.49");
        var images = Images(result);
        Assert.Equal(2, images.Length);
        Assert.Equal(new[] { 30, 45 }, images.Select(image => FrameNumber(TestPng.Decode(File.ReadAllBytes(
            image.GetProperty("output").GetString()!)))));
        Assert.Equal(new[] { "h264_00.00.01.001.png", "h264_00.00.01.501.png" },
            images.Select(image => Path.GetFileName(image.GetProperty("output").GetString())));
    }

    [FFmpegMediaFact]
    public async Task KeyframeModeCapturesTheKeyframeAtOrBeforeTheTime()
    {
        var output = Output("key.png");
        var result = await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", output,
            "--at", "1.9", "--keyframe");
        var image = Assert.Single(Images(result));
        Assert.True(image.GetProperty("keyframe").GetBoolean());
        Assert.Equal(30, FrameNumber(TestPng.Decode(File.ReadAllBytes(output))));
    }

    [FFmpegMediaFact]
    public async Task LeadingPicturesOfAnOpenGopAreDecodedFromTheEarlierKeyframe()
    {
        // 25 帧/秒、开放 GOP：第 23 帧是第 25 帧（关键帧）的前导画面，解码顺序在关键帧之后。
        var output = Output("leading.png");
        await RunAsync(ExitCodes.Success, "snapshot", Sample("open-gop.ts"), "-o", output, "--at", "0.92");
        Assert.Equal(23, FrameNumber(TestPng.Decode(File.ReadAllBytes(output))));
    }

    [FFmpegMediaFact]
    public async Task CountSpreadsImagesOverTheVideoAndScalesThem()
    {
        var folder = Output("sheet");
        var result = await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", folder,
            "--count", "4", "--width", "160");
        var images = Images(result);
        Assert.Equal(4, images.Length);
        Assert.All(images, image => Assert.Equal((160, 90),
            (image.GetProperty("width").GetInt32(), image.GetProperty("height").GetInt32())));
        Assert.Equal(images.Select(image => Path.GetFileName(image.GetProperty("output").GetString())).Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.All(images, image => Assert.Equal((160, 90),
            TestPng.Size(File.ReadAllBytes(image.GetProperty("output").GetString()!))));
    }

    [FFmpegMediaFact]
    public async Task JpgUsesTheStandardTablesScaledByQuality()
    {
        var output = Output("frame.jpg");
        var result = await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", output,
            "--at", "2", "--quality", "75");
        Assert.Equal("jpg", JsonDocument.Parse(result.Output).RootElement.GetProperty("format").GetString());
        var tables = TestJpeg.QuantizationTables(File.ReadAllBytes(output));
        // 写出的表除直流系数外与标准表按质量缩放的结果一致。
        Assert.Equal(Enumerable.Range(1, 63).Select(i => JpegFrameEncoder.ScaledQuantizer(
            JpegFrameEncoder.BaseLuminanceTable[i], 75)), Enumerable.Range(1, 63).Select(i => tables[0][i]));
        Assert.Equal(Enumerable.Range(1, 63).Select(i => JpegFrameEncoder.ScaledQuantizer(
            JpegFrameEncoder.BaseChrominanceTable[i], 75)), Enumerable.Range(1, 63).Select(i => tables[1][i]));
    }

    [FFmpegMediaFact]
    public async Task HdrFramesAreCapturedAsEightBitImages()
    {
        var output = Output("hdr.png");
        await RunAsync(ExitCodes.Success, "snapshot", Sample("hevc-hdr10.mp4"), "-o", output, "--at", "1");
        var image = TestPng.Decode(File.ReadAllBytes(output));
        Assert.True(image.Width > 0 && image.Height > 0);
    }

    [FFmpegMediaFact]
    public async Task TimesAfterTheEndAreRejectedWithoutWriting()
    {
        var result = await RunAsync(ExitCodes.InvalidInput, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", Output("shots"),
            "--at", "1", "--at", "100");
        Assert.Contains("The time 00:01:40.000 is after the end of the video", result.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [FFmpegMediaFact]
    public async Task ExistingImagesAreKeptUnlessOverwriteIsGiven()
    {
        var output = Output("frame.png");
        File.WriteAllText(output, "keep");
        var result = await RunAsync(ExitCodes.FileError, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", output);
        Assert.Contains("--overwrite", result.Error);
        Assert.Equal("keep", File.ReadAllText(output));
        await RunAsync(ExitCodes.Success, "snapshot", FFmpegMediaFactAttribute.Sample, "-o", output, "--overwrite");
        Assert.Equal(0, FrameNumber(TestPng.Decode(File.ReadAllBytes(output))));
        Assert.Equal(new[] { "frame.png" }, Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName));
    }

    /// <summary>运行库没有视频的解码器时说明缺少哪一种，而不是以未处理的异常退出。</summary>
    [Fact]
    public void MissingDecodersAreNamed()
    {
        var failure = Commands.DescribeClipFailure(CLIText.For(CLILanguage.English),
            new DecoderUnavailableException(AVCodecID.AV_CODEC_ID_PNG));
        Assert.Equal(("No usable decoder is available for PNG.", ExitCodes.InvalidInput), failure);
    }

    [Fact]
    public void RestartedTimestampsAreExplained()
    {
        var failure = Commands.DescribeClipFailure(CLIText.For(CLILanguage.English), new SourceTimestampException(20.5));
        Assert.NotNull(failure);
        Assert.Contains("start over after 00:00:20.500", failure.Value.Message);
        Assert.Equal(ExitCodes.InvalidInput, failure.Value.ExitCode);
        var change = Commands.DescribeClipFailure(CLIText.For(CLILanguage.English), new SourceConfigurationException(20.5));
        Assert.NotNull(change);
        Assert.Contains("change at 00:00:20.500", change.Value.Message);
        Assert.Equal(ExitCodes.InvalidInput, change.Value.ExitCode);
    }

    /// <summary>顶部 16 行的 16 个块按亮暗编码帧号，低位在左。</summary>
    private static int FrameNumber(TestPng image)
    {
        var number = 0;
        for (var bit = 0; bit < 16; bit++)
        {
            var (r, g, b) = image.Pixel(bit * 16 * image.Width / 320 + 8 * image.Width / 320, 8 * image.Height / 180);
            if (0.299 * r + 0.587 * g + 0.114 * b > 128)
                number |= 1 << bit;
        }
        return number;
    }

    private static JsonElement[] Images(CLIRun result) =>
        JsonDocument.Parse(result.Output).RootElement.GetProperty("images").EnumerateArray().ToArray();

    private string Output(string name) => Path.Combine(_directory, name);

    private void AssertOnlyFiles(params string[] names) =>
        Assert.Equal(names.Order(StringComparer.Ordinal),
            Directory.EnumerateFileSystemEntries(_directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static async Task<CLIRun> RunAsync(int expected, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var (previousOutput, previousError) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        int code;
        try
        {
            code = await CommandLine.RunAsync([.. args, "--lang", "en-US", "--format", "json"], CancellationToken.None);
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
        var run = new CLIRun(output.ToString(), error.ToString());
        Assert.True(code == expected, $"exit {code}{Environment.NewLine}{run.Output}{run.Error}");
        return run;
    }

    private sealed class CLIRun(string output, string error)
    {
        public string Output { get; } = output;
        public string Error { get; } = error;
    }

    /// <summary>只读取本测试写出的 8 位 RGB、不隔行的 PNG。</summary>
    private sealed class TestPng(int width, int height, byte[] rgb)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;

        public (byte R, byte G, byte B) Pixel(int x, int y)
        {
            var offset = (y * Width + x) * 3;
            return (rgb[offset], rgb[offset + 1], rgb[offset + 2]);
        }

        public static (int Width, int Height) Size(byte[] data) =>
            (BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));

        public static TestPng Decode(byte[] data)
        {
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, data[..8]);
            int width = 0, height = 0;
            using var idat = new MemoryStream();
            for (var offset = 8; offset < data.Length;)
            {
                var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
                var type = System.Text.Encoding.ASCII.GetString(data, offset + 4, 4);
                var body = data.AsSpan(offset + 8, length);
                if (type == "IHDR")
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(body);
                    height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    Assert.Equal(new byte[] { 8, 2, 0, 0, 0 }, body[8..13].ToArray());
                }
                else if (type == "IDAT")
                    idat.Write(body);
                Assert.Equal(Crc(data.AsSpan(offset + 4, length + 4)), BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 8 + length)));
                offset += 12 + length;
                if (type == "IEND")
                    break;
            }
            idat.Position = 0;
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
            using var raw = new MemoryStream();
            zlib.CopyTo(raw);
            var rows = raw.ToArray();
            var rowBytes = width * 3;
            Assert.Equal((rowBytes + 1) * height, rows.Length);
            var rgb = new byte[rowBytes * height];
            for (var y = 0; y < height; y++)
            {
                var filter = rows[y * (rowBytes + 1)];
                for (var i = 0; i < rowBytes; i++)
                {
                    int a = i >= 3 ? rgb[y * rowBytes + i - 3] : 0;
                    int b = y > 0 ? rgb[(y - 1) * rowBytes + i] : 0;
                    int c = i >= 3 && y > 0 ? rgb[(y - 1) * rowBytes + i - 3] : 0;
                    var predictor = filter switch
                    {
                        0 => 0,
                        1 => a,
                        2 => b,
                        3 => (a + b) / 2,
                        4 => Paeth(a, b, c),
                        _ => throw new InvalidDataException($"filter {filter}")
                    };
                    rgb[y * rowBytes + i] = (byte)(rows[y * (rowBytes + 1) + 1 + i] + predictor);
                }
            }
            return new TestPng(width, height, rgb);
        }

        private static int Paeth(int a, int b, int c)
        {
            var p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static uint Crc(ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var value in data)
            {
                crc ^= value;
                for (var k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
            return crc ^ 0xFFFFFFFFu;
        }
    }

    /// <summary>读取 JPEG 的 8 位量化表，按表号返回行优先顺序的 64 个值。</summary>
    private static class TestJpeg
    {
        private static readonly int[] ZigZag =
        [
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21,
            28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61,
            54, 47, 55, 62, 63
        ];

        public static Dictionary<int, int[]> QuantizationTables(byte[] data)
        {
            Assert.Equal(new byte[] { 0xFF, 0xD8 }, data[..2]);
            var tables = new Dictionary<int, int[]>();
            for (var offset = 2; offset + 4 <= data.Length;)
            {
                Assert.Equal(0xFF, data[offset]);
                var marker = data[offset + 1];
                var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2));
                if (marker == 0xDB)
                {
                    for (var position = offset + 4; position < offset + 2 + length; position += 65)
                    {
                        Assert.Equal(0, data[position] >> 4);
                        var table = new int[64];
                        for (var i = 0; i < 64; i++)
                            table[ZigZag[i]] = data[position + 1 + i];
                        tables[data[position] & 0x0F] = table;
                    }
                }
                if (marker == 0xDA)
                    break;
                offset += 2 + length;
            }
            return tables;
        }
    }
}
