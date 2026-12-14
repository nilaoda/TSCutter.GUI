using System.Globalization;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

public sealed class WebUiClipboardOutboxTests
{
    [Fact]
    public async Task ImagesAnnounceFirstThenArriveInChunksThatRebuildTheBytes()
    {
        var outbox = new WebUiClipboardOutbox();
        var encoding = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        outbox.Post(new WebUiClipboardContent(null, "image/png", encoding.Task));

        await outbox.WaitAsync(CancellationToken.None);
        Assert.Equal(WebUiClipboardOutbox.ImageStartPrefix + "1:image/png", outbox.TakeMessage());
        // 编码完成前只等待，不发送任何片段。
        var waiting = outbox.WaitAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        Assert.Null(outbox.TakeMessage());

        var bytes = new byte[WebUiClipboardOutbox.ChunkSize * 2 + 5];
        Random.Shared.NextBytes(bytes);
        encoding.SetResult(bytes);
        await waiting;
        var rebuilt = new byte[bytes.Length];
        var parts = 0;
        while (outbox.TakeMessage() is { } message)
        {
            var fields = message[WebUiClipboardOutbox.ImagePartPrefix.Length..].Split(':', 4);
            Assert.Equal("1", fields[0]);
            Assert.Equal(bytes.Length, int.Parse(fields[2], CultureInfo.InvariantCulture));
            var chunk = Convert.FromBase64String(fields[3]);
            Assert.True(chunk.Length <= WebUiClipboardOutbox.ChunkSize);
            chunk.CopyTo(rebuilt, int.Parse(fields[1], CultureInfo.InvariantCulture));
            ++parts;
        }
        Assert.Equal(3, parts);
        Assert.Equal(bytes, rebuilt);
        Assert.False(outbox.WaitAsync(CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task CancelledOrSupersededImagesStopAndFailedEncodingIsReported()
    {
        var outbox = new WebUiClipboardOutbox();
        var bytes = new byte[WebUiClipboardOutbox.ChunkSize * 3];
        outbox.Post(new WebUiClipboardContent(null, "image/png", Task.FromResult(bytes)));
        await outbox.WaitAsync(CancellationToken.None);
        Assert.StartsWith(WebUiClipboardOutbox.ImageStartPrefix + "1:", outbox.TakeMessage());
        Assert.StartsWith(WebUiClipboardOutbox.ImagePartPrefix + "1:0:", outbox.TakeMessage());
        // 还没开始的编号不能提前取消后面的图片。
        outbox.Cancel(5);
        Assert.StartsWith(WebUiClipboardOutbox.ImagePartPrefix + "1:49152:", outbox.TakeMessage());
        outbox.Cancel(1);
        Assert.Null(outbox.TakeMessage());
        Assert.False(outbox.WaitAsync(CancellationToken.None).IsCompleted);

        // 新的复制替换未发完的图片。
        outbox.Post(new WebUiClipboardContent(null, "image/png", Task.FromResult(bytes)));
        await outbox.WaitAsync(CancellationToken.None);
        Assert.StartsWith(WebUiClipboardOutbox.ImageStartPrefix + "2:", outbox.TakeMessage());
        Assert.StartsWith(WebUiClipboardOutbox.ImagePartPrefix + "2:0:", outbox.TakeMessage());
        outbox.Post(new WebUiClipboardContent("片段名称"));
        Assert.Equal(WebUiClipboardOutbox.TextPrefix + "片段名称", outbox.TakeMessage());
        Assert.Null(outbox.TakeMessage());

        outbox.Post(new WebUiClipboardContent(null, "image/png", Task.FromException<byte[]>(new InvalidOperationException())));
        await outbox.WaitAsync(CancellationToken.None);
        Assert.StartsWith(WebUiClipboardOutbox.ImageStartPrefix + "3:", outbox.TakeMessage());
        Assert.Equal(WebUiClipboardOutbox.ImageFailedPrefix + "3", outbox.TakeMessage());
        Assert.Null(outbox.TakeMessage());
    }
}
