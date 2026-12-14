using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TSCutter.GUI.Web;

// 一次连接里发往浏览器的剪贴板内容。文字整条发送；图片先通知开始，编码完成后分段发送，
// 段与段之间画面和声音照常传输，浏览器可以随时取消。新的复制会替换尚未发完的图片。
internal sealed class WebUiClipboardOutbox
{
    // 3 的倍数，每段单独编码为 Base64 后仍可在浏览器端按偏移拼接。
    internal const int ChunkSize = 48 * 1024;
    internal const string TextPrefix = "clipboard:";
    internal const string ImageStartPrefix = "clipboard-image-start:";
    internal const string ImagePartPrefix = "clipboard-image-part:";
    internal const string ImageFailedPrefix = "clipboard-image-failed:";

    private readonly Channel<WebUiClipboardContent> copies = Channel.CreateBounded<WebUiClipboardContent>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private Transfer? current;
    private int nextId;
    private int cancelledId;

    internal void Post(WebUiClipboardContent content) => copies.Writer.TryWrite(content);

    // 浏览器取消某次图片传输；编号不大于它的传输都不再发送。尚未开始的编号不受影响。
    internal void Cancel(int id)
    {
        if (id > Volatile.Read(ref nextId))
            return;
        var seen = Volatile.Read(ref cancelledId);
        while (id > seen)
        {
            var previous = Interlocked.CompareExchange(ref cancelledId, id, seen);
            if (previous == seen)
                return;
            seen = previous;
        }
    }

    // 有新的复制，或当前图片可以继续处理时完成。只由发送循环调用。
    internal Task WaitAsync(CancellationToken token)
    {
        if (current is null)
            return copies.Reader.WaitToReadAsync(token).AsTask();
        if (current.Bytes.IsCompleted)
            return Task.CompletedTask;
        return Task.WhenAny(current.Bytes, copies.Reader.WaitToReadAsync(token).AsTask());
    }

    // 取出下一条要发送的消息；暂时没有时返回空。只由发送循环调用。
    internal string? TakeMessage()
    {
        if (copies.Reader.TryRead(out var copied))
        {
            current = null;
            if (copied.Text is { } text)
                return TextPrefix + text;
            if (copied.Image is null || copied.ImageType is null)
                return null;
            current = new Transfer(Interlocked.Increment(ref nextId), copied.Image);
            return FormattableString.Invariant($"{ImageStartPrefix}{current.Id}:{copied.ImageType}");
        }
        if (current is not { } transfer)
            return null;
        if (transfer.Id <= Volatile.Read(ref cancelledId))
        {
            current = null;
            return null;
        }
        if (!transfer.Bytes.IsCompleted)
            return null;
        if (!transfer.Bytes.IsCompletedSuccessfully || transfer.Bytes.Result.Length == 0)
        {
            current = null;
            return FormattableString.Invariant($"{ImageFailedPrefix}{transfer.Id}");
        }
        var bytes = transfer.Bytes.Result;
        var offset = transfer.Offset;
        var length = Math.Min(ChunkSize, bytes.Length - offset);
        transfer.Offset += length;
        if (transfer.Offset == bytes.Length)
            current = null;
        return FormattableString.Invariant($"{ImagePartPrefix}{transfer.Id}:{offset}:{bytes.Length}:") +
            Convert.ToBase64String(bytes, offset, length);
    }

    private sealed class Transfer(int id, Task<byte[]> bytes)
    {
        public int Id { get; } = id;
        public Task<byte[]> Bytes { get; } = bytes;
        public int Offset { get; set; }
    }
}
