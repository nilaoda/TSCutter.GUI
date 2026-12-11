using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace TSCutter.GUI.Web;

// 复制到网页端的内容：文字，或带媒体类型的图片。图片在编码完成后才有字节。
internal sealed record WebUiClipboardContent(string? Text, string? ImageType = null, Task<byte[]>? Image = null);

// 远程进程的剪贴板只在内存中。包一层后，应用写入的内容转给浏览器，浏览器粘贴的文字写入这里。
internal sealed class WebUiClipboard(IClipboard inner) : IClipboard
{
    private static readonly DataFormat<byte[]> Jpeg = DataFormat.CreateBytesPlatformFormat("public.jpeg");

    internal static WebUiClipboard? Current { get; private set; }

    internal event Action<WebUiClipboardContent>? Copied;

    // 无界面平台注册剪贴板后调用，之后窗口取到的都是这一层。
    internal static void Install()
    {
        var clipboard = new WebUiClipboard(AvaloniaLocator.Current.GetRequiredService<IClipboard>());
        AvaloniaLocator.CurrentMutable.Bind<IClipboard>().ToConstant(clipboard);
        Current = clipboard;
    }

    // 浏览器粘贴的文字只写入远程剪贴板，不再回传给浏览器。
    internal Task SetFromBrowserAsync(string text) => inner.SetTextAsync(text);

    public async Task SetTextAsync(string? text)
    {
        await inner.SetTextAsync(text);
        if (!string.IsNullOrEmpty(text))
            Copied?.Invoke(new WebUiClipboardContent(text));
    }

    public async Task SetDataAsync(IAsyncDataTransfer? dataTransfer)
    {
        await inner.SetDataAsync(dataTransfer);
        if (dataTransfer is not null)
            await NotifyAsync();
    }

    [Obsolete]
    public async Task SetDataObjectAsync(IDataObject data)
    {
        await inner.SetDataObjectAsync(data);
        await NotifyAsync();
    }

    public Task ClearAsync() => inner.ClearAsync();
    public Task FlushAsync() => inner.FlushAsync();
    public Task<IAsyncDataTransfer?> TryGetDataAsync() => inner.TryGetDataAsync();
    public Task<IAsyncDataTransfer?> TryGetInProcessDataAsync() => inner.TryGetInProcessDataAsync();
    [Obsolete]
    public Task<string?> GetTextAsync() => inner.GetTextAsync();
    [Obsolete]
    public Task<string[]> GetFormatsAsync() => inner.GetFormatsAsync();
    [Obsolete]
    public Task<object?> GetDataAsync(string format) => inner.GetDataAsync(format);
    [Obsolete]
    public Task<IDataObject?> TryGetInProcessDataObjectAsync() => inner.TryGetInProcessDataObjectAsync();

    // 同时带文字和图片时按文字处理；截图另存的 JPEG 原样转给浏览器，其余位图编码为 PNG。
    private async Task NotifyAsync()
    {
        if (Copied is null)
            return;
        if (await inner.TryGetTextAsync() is { Length: > 0 } text)
        {
            Copied?.Invoke(new WebUiClipboardContent(text));
            return;
        }
        if (await inner.TryGetValueAsync(Jpeg) is { Length: > 0 } jpeg)
        {
            Copied?.Invoke(new WebUiClipboardContent(null, "image/jpeg", Task.FromResult(jpeg)));
            return;
        }
        if (await inner.TryGetBitmapAsync() is { } bitmap)
        {
            // 先通知浏览器再编码，大图编码期间页面就能显示进度。调用方在返回后可能释放位图，所以要等编码完成。
            var png = Task.Run(() =>
            {
                using var stream = new MemoryStream();
                bitmap.Save(stream);
                return stream.ToArray();
            });
            Copied?.Invoke(new WebUiClipboardContent(null, "image/png", png));
            await png;
        }
    }
}
