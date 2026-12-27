using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Splat;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.Views.Application;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class SettingsThemeModeTests
{
    [Theory]
    [InlineData(ThemeVariantMode.Automatic)]
    [InlineData(ThemeVariantMode.Light)]
    [InlineData(ThemeVariantMode.Dark)]
    public async Task ThemeModeStaysSelectedWhenTheWindowFrameIsReplaced(ThemeVariantMode mode)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("en-US");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var app = Avalonia.Application.Current!;
            app.RequestedThemeVariant = CustomTheme.MacOS;
            var window = Open();
            var other = Open();
            try
            {
                var radios = Radios(window);
                Assert.Equal(3, radios.Length);
                var changes = 0;
                foreach (var radio in radios)
                {
                    radio.IsCheckedChanged += (_, _) =>
                    {
                        changes++;
                        // 按钮脱离窗口期间让另一个设置窗口也更换外壳，两组按钮此时会落入同一个共享分组。
                        if (radio.IsChecked == true && radio.GetVisualRoot() is null)
                            other.UpdateLayout();
                    };
                }

                foreach (var theme in new[] { CustomTheme.Windows11, CustomTheme.MacOS, CustomTheme.Windows10 })
                {
                    app.RequestedThemeVariant = theme;
                    UseNativeTitleBar(window);
                    UseNativeTitleBar(other);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    Assert.Same(window, radios[0].GetVisualRoot());
                    AssertSelected(radios, mode);
                    AssertSelected(Radios(other), mode);
                }
                Assert.Equal(0, changes);

                // 三个选项仍然互斥，并把选择写回设置。
                var next = (ThemeVariantMode)(((int)mode + 1) % 3);
                radios[(int)next].IsChecked = true;
                AssertSelected(radios, next);
                Assert.Equal(next, ((SettingsWindowViewModel)window.DataContext!).SelectedThemeVariantMode);
                AssertSelected(Radios(other), mode);

                // 更换数据上下文后显示新的设置。
                window.DataContext = CreateSettings();
                Dispatcher.UIThread.RunJobs();
                AssertSelected(Radios(window), mode);
            }
            finally
            {
                window.Close();
                other.Close();
            }

            SettingsWindowViewModel CreateSettings()
            {
                var config = new MemoryConfiguration();
                config.CurrentConfig.ThemeVariantMode = mode;
                return new SettingsWindowViewModel(config, locale) { SelectedTabIndex = 1 };
            }

            SettingsWindow Open()
            {
                var settings = new SettingsWindow { DataContext = CreateSettings() };
                settings.Show();
                UseNativeTitleBar(settings);
                Dispatcher.UIThread.RunJobs();
                settings.UpdateLayout();
                return settings;
            }
        }, CancellationToken.None);
    }

    // 只有 macOS 会为 macOS 外观启用原生标题栏外壳，这里直接设置样式类以覆盖同一套模板。
    private static void UseNativeTitleBar(SettingsWindow window) =>
        window.Classes.Set("macos-native-titlebar", CustomTheme.IsMacOS(window.ActualThemeVariant));

    private static RadioButton[] Radios(SettingsWindow window) =>
        window.GetVisualDescendants().OfType<RadioButton>().ToArray();

    private static void AssertSelected(RadioButton[] radios, ThemeVariantMode mode) =>
        Assert.Equal(Enumerable.Range(0, 3).Select(index => index == (int)mode), radios.Select(radio => radio.IsChecked == true));

    private sealed class MemoryConfiguration : IConfigurationService
    {
        public AppConfig CurrentConfig { get; } = new();
        public void Load() { }
        public void Save() { }
        public void ApplyTheme(string theme) { }
        public void ApplyLanguage(string language) { }
    }
}
