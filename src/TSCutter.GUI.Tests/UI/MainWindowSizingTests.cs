using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Splat;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Views;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class MainWindowSizingTests
{
    [Theory]
    [InlineData(1920, 1040, 1, 16, 39, 1040, 772)]
    [InlineData(1366, 728, 1, 16, 39, 1040, 689)]
    [InlineData(1920, 1040, 2, 16, 39, 944, 481)]
    [InlineData(800, 600, 2, 16, 39, 384, 261)]
    [InlineData(1366, 728, 1.25, 0, 0, 1040, 582)]
    public void InitialClientSizeFitsWorkAreaIncludingScalingAndNativeFrame(
        int width, int height, double scaling, double frameWidth, double frameHeight, double expectedWidth, double expectedHeight)
    {
        var fitted = MainWindow.FitInitialClientSize(new Size(1040, 772), new PixelSize(width, height), scaling, new Size(frameWidth, frameHeight));
        Assert.Equal(new Size(expectedWidth, expectedHeight), fitted);
        Assert.True((fitted.Width + frameWidth) * scaling <= width);
        Assert.True((fitted.Height + frameHeight) * scaling <= height);
    }

    [Fact]
    public async Task FirstShowAlsoFitsMinimumSizeAndDoesNotLimitLaterResizing()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            new App().Initialize();
            Locator.CurrentMutable.RegisterConstant<IConfigurationService>(
                new ConfigurationService(App.LocalizationService, persistent: false));
            var window = new MainWindow { Width = 4000, Height = 3000, MinWidth = 3000, MinHeight = 2000 };
            try
            {
                var screen = window.Screens.ScreenFromPoint(window.Position) ?? window.Screens.Primary!;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.Width * screen.Scaling <= screen.WorkingArea.Width);
                Assert.True(window.Height * screen.Scaling <= screen.WorkingArea.Height);
                Assert.True(window.MinWidth <= window.Width);
                Assert.True(window.MinHeight <= window.Height);
                Assert.True(window.Position.X >= screen.WorkingArea.X);
                Assert.True(window.Position.Y >= screen.WorkingArea.Y);

                window.Hide();
                window.Width = 4000;
                window.Height = 3000;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(4000, window.Width);
                Assert.Equal(3000, window.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
}
