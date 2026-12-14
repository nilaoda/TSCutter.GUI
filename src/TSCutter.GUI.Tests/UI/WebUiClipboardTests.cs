using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class WebUiClipboardTests
{
    [Fact]
    public async Task TextCopiedInTheEditorReachesTheBrowserAndBrowserPastesDoNotEchoBack()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            WebUiClipboard.Install();
            var textBox = new TextBox { Text = "片段 00:01:02" };
            var window = new ClassicWindow { Content = textBox };
            var copied = new List<WebUiClipboardContent>();
            var clipboard = WebUiClipboard.Current!;
            clipboard.Copied += copied.Add;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(clipboard, window.Clipboard);

                textBox.SelectAll();
                textBox.Copy();
                await WaitUntilAsync(() => copied.Count == 1);
                Assert.Equal("片段 00:01:02", copied[0].Text);
                Assert.Null(copied[0].Image);

                await clipboard.SetFromBrowserAsync("从浏览器粘贴");
                Assert.Equal("从浏览器粘贴", await window.Clipboard!.TryGetTextAsync());
                textBox.Text = string.Empty;
                textBox.Paste();
                await WaitUntilAsync(() => textBox.Text == "从浏览器粘贴");
                Assert.Single(copied);
            }
            finally
            {
                clipboard.Copied -= copied.Add;
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CopiedImagesKeepJpegBytesAndEncodeOtherBitmapsAsPng()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            var clipboard = new WebUiClipboard(new ClassicWindow().Clipboard!);
            var copied = new List<WebUiClipboardContent>();
            clipboard.Copied += copied.Add;
            using var bitmap = new WriteableBitmap(new PixelSize(4, 3), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

            var png = new DataTransfer();
            var bitmapItem = new DataTransferItem();
            bitmapItem.SetBitmap(bitmap);
            png.Add(bitmapItem);
            await clipboard.SetDataAsync(png);
            Assert.Single(copied);
            Assert.Null(copied[0].Text);
            Assert.Equal("image/png", copied[0].ImageType);
            // 复制返回前编码已完成，调用方随后释放位图也不影响发送。
            Assert.True(copied[0].Image!.IsCompletedSuccessfully);
            Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], copied[0].Image!.Result[..4]);

            byte[] jpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
            var jpeg = new DataTransfer();
            var jpegBitmap = new DataTransferItem();
            jpegBitmap.SetBitmap(bitmap);
            jpeg.Add(jpegBitmap);
            var jpegItem = new DataTransferItem();
            jpegItem.Set(DataFormat.CreateBytesPlatformFormat("public.jpeg"), jpegBytes);
            jpeg.Add(jpegItem);
            await clipboard.SetDataAsync(jpeg);
            Assert.Equal(2, copied.Count);
            Assert.Equal("image/jpeg", copied[1].ImageType);
            Assert.Equal(jpegBytes, await copied[1].Image!);

            await clipboard.ClearAsync();
            Assert.Equal(2, copied.Count);
            return true;
        }, CancellationToken.None);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); ++attempt)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.True(condition());
    }
}
