using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Splat;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.ViewModels;
using TSCutter.GUI.ViewModels.Application;
using TSCutter.GUI.Views.Application;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class ThemeIntroTests
{
    /// <summary>新安装和仍用默认主题的旧配置显示一次；换过主题或明暗模式的不显示，网页端始终不显示。</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("{}", true)]
    [InlineData("{\"ThemeName\":\"Standard\",\"DarkThemeName\":\"Standard (Dark)\"}", true)]
    [InlineData("{\"ThemeIntroShown\":true}", false)]
    [InlineData("{\"ThemeName\":\"Windows 11\"}", false)]
    [InlineData("{\"DarkThemeName\":\"Windows 11 (Dark)\"}", false)]
    [InlineData("{\"ThemeVariantMode\":2}", false)]
    public Task IntroIsShownOnlyToUsersOnTheDefaultTheme(string? json, bool expected) => RunAsync((folder, locale) =>
    {
        var path = Path.Combine(folder, "config.json");
        if (json is not null)
            File.WriteAllText(path, json);
        var remote = new ConfigurationService(locale, path, persistent: false);
        remote.Load();
        Assert.False(remote.ShouldShowThemeIntro);
        var service = new ConfigurationService(locale, path);
        service.Load();
        Assert.Equal(expected, service.ShouldShowThemeIntro);
        return Task.CompletedTask;
    });

    [Fact]
    public Task IntroAppearsOnceAndKeepsTheChoice() => RunAsync(async (folder, locale) =>
    {
        var path = Path.Combine(folder, "config.json");
        var service = new ConfigurationService(locale, path);
        service.Load();
        var dialogs = (IntroDialogs)(object)DispatchProxy.Create<IDialogManager, IntroDialogs>();
        var main = new MainWindowViewModel(new DialogService((IDialogManager)(object)dialogs,
            viewModelFactory: _ => new ThemeIntroWindowViewModel(service)), service);
        // 显示期间已经记下，中途退出也不再出现。
        dialogs.OnShown = intro =>
        {
            Assert.False(Reload().ShouldShowThemeIntro);
            intro.SelectedTheme = intro.Themes.Single(theme => theme.Name == "Windows 10");
        };
        await main.ShowThemeIntroAsync();
        await main.ShowThemeIntroAsync();
        Assert.Equal(1, dialogs.ShowCount);
        var saved = Reload();
        Assert.False(saved.ShouldShowThemeIntro);
        Assert.Equal("Windows 10", saved.CurrentConfig.ThemeName);
        Assert.Equal("Windows 10 (Dark)", saved.CurrentConfig.DarkThemeName);

        ConfigurationService Reload()
        {
            var reloaded = new ConfigurationService(locale, path);
            reloaded.Load();
            return reloaded;
        }
    });

    /// <summary>每个主题都能选中并立即应用；预览随明暗模式变化，且不受当前主题影响。</summary>
    [Fact]
    public Task EveryThemeCanBeSelected() => RunAsync((folder, locale) =>
    {
        var service = new ConfigurationService(locale, Path.Combine(folder, "config.json"));
        service.Load();
        var intro = new ThemeIntroWindowViewModel(service);
        Assert.Equal(ThemeModel.AllThemes.Select(theme => theme.Family).Distinct().Order(), intro.Themes.Select(theme => theme.Name).Order());
        Assert.Equal("Windows Classic", intro.SelectedTheme!.Name);
        var closed = 0;
        intro.RequestClose += (_, _) => closed++;
        var window = new ThemeIntroWindow { DataContext = intro };
        window.Show();
        Flush();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single();
        foreach (var mode in new[] { ThemeVariantMode.Light, ThemeVariantMode.Dark })
        {
            intro.SelectedThemeVariantMode = mode;
            var isDark = mode == ThemeVariantMode.Dark;
            foreach (var theme in intro.Themes)
            {
                list.SelectedItem = theme;
                Flush();
                Assert.Same(theme, intro.SelectedTheme);
                Assert.Equal((isDark ? theme.DarkTheme : theme.LightTheme).Variant, Avalonia.Application.Current!.RequestedThemeVariant);
                Assert.Equal(mode, service.CurrentConfig.ThemeVariantMode);
                Assert.Single(window.GetVisualDescendants().OfType<RadioButton>(), button => button.IsChecked == true);
                foreach (var item in list.GetVisualDescendants().OfType<ListBoxItem>())
                {
                    var card = item.GetVisualDescendants().OfType<Border>().First(border => border.Name == "Card");
                    Assert.Equal(item.DataContext == theme, card.BorderBrush is ISolidColorBrush { Color.A: > 0 });
                    var entry = (ThemeIntroItem)item.DataContext!;
                    Assert.Equal(entry.Name, AutomationProperties.GetName(item));
                    Assert.Equal((isDark ? entry.DarkTheme : entry.LightTheme).Variant,
                        item.GetVisualDescendants().OfType<ThemePreview>().Single().GetVisualDescendants().OfType<ThemeVariantScope>().Single().ActualThemeVariant);
                }
            }
        }

        // 窗口开着时系统切换深浅色，预览跟着变化。
        var wasDark = AppConfig.IsSystemDarkMode;
        try
        {
            intro.SelectedThemeVariantMode = ThemeVariantMode.Automatic;
            AppConfig.IsSystemDarkMode = !wasDark;
            service.ApplyTheme(service.CurrentConfig.ActiveThemeName);
            Flush();
            Assert.All(intro.Themes, theme => Assert.Equal((wasDark ? theme.LightTheme : theme.DarkTheme).Variant, theme.PreviewVariant));
        }
        finally { AppConfig.IsSystemDarkMode = wasDark; }
        intro.SelectedThemeVariantMode = ThemeVariantMode.Dark;

        // 卡片排成整齐的几行，每行放满。
        Assert.Equal(intro.Themes.Count > 6 ? 4 : 3, list.GetVisualDescendants().OfType<ListBoxItem>().Count(item => item.Bounds.Y == 0));

        // 各预览的窗口底色来自自己的主题，切换程序主题后不变。
        Assert.Equal(PreviewColors(), SwitchAndRead());

        // 键盘可以换主题；回车和 Esc 都关闭窗口。
        list.SelectedIndex = 0;
        Flush();
        ((ListBoxItem)list.ContainerFromIndex(0)!).Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Flush();
        Assert.Equal(1, list.SelectedIndex);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.Equal(2, closed);
        window.Close();
        return Task.CompletedTask;

        void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        string[] PreviewColors() => window.GetVisualDescendants().OfType<ThemePreview>()
            .Select(preview => preview.GetVisualDescendants().OfType<Border>().First(border => border.Name == "Body").Background?.ToString() ?? "").ToArray();

        string[] SwitchAndRead()
        {
            list.SelectedIndex = 0;
            Flush();
            return PreviewColors();
        }
    });

    private static async Task RunAsync(Func<string, LocalizationService, Task> test)
    {
        var folder = Directory.CreateTempSubdirectory("tscutter-theme-intro-").FullName;
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
            await session.Dispatch<bool>(async () =>
            {
                using var resolver = new ModernDependencyResolver();
                using var scope = resolver.WithResolver();
                var locale = new LocalizationService();
                locale.SwitchLanguage("en-US");
                Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
                Avalonia.Application.Current!.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://TSCutterGUI/"))
                    { Source = new Uri("avares://TSCutterGUI/Themes/StatusColors.axaml") });
                await test(folder, locale);
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public class IntroDialogs : DispatchProxy
    {
        public int ShowCount { get; private set; }
        public Action<ThemeIntroWindowViewModel>? OnShown { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_Logger")
                return null;
            if (method.Name != "ShowDialogAsync" || args![1] is not ThemeIntroWindowViewModel intro)
                throw new NotSupportedException(method.ToString());
            ShowCount++;
            OnShown?.Invoke(intro);
            return Task.FromResult<bool?>(true);
        }
    }
}
