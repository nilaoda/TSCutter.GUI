using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;

namespace TSCutter.GUI.ViewModels.Application;

/// <summary>“视图 → 主题”菜单：列出配套主题，点击后同时设置明暗配色，并按当前配置更新勾选。</summary>
public sealed class ThemeMenuViewModel
{
    private readonly IConfigurationService configService;
    private readonly Func<Task> openAppearanceSettings;

    /// <param name="openAppearanceSettings">打开设置窗口的“外观”页，供用户自由组合明暗主题。</param>
    public ThemeMenuViewModel(IConfigurationService configService, Func<Task> openAppearanceSettings)
    {
        this.configService = configService;
        this.openAppearanceSettings = openAppearanceSettings;
        Build();
    }

    public List<MenuItem> Items { get; } = [];

    private void Build()
    {
        // 配套方案以浅色配色为标识；多种配色的系列通过子菜单完整展示。
        foreach (var family in ThemeModel.AllThemes.GroupBy(theme => theme.Family))
        {
            var themes = family.ToArray();
            if (themes.Length == 1)
            {
                Items.Add(CreateItem(themes[0], family.Key));
                continue;
            }

            var group = new MenuItem { Header = family.Key, ToggleType = MenuItemToggleType.CheckBox };
            foreach (var theme in themes)
                group.Items.Add(CreateItem(theme, theme.Name));
            Items.Add(group);
        }

        var custom = new MenuItem { ToggleType = MenuItemToggleType.Radio };
        custom.Bind(MenuItem.HeaderProperty, new DynamicResourceExtension("String.Menu.CustomTheme"));
        custom.Click += async (_, _) =>
        {
            // 单选菜单在 Click 前可能已修改勾选；取消设置时也应保留当前方案的勾选。
            UpdateChecks();
            await openAppearanceSettings();
        };
        Items.Add(custom);
        UpdateChecks();
    }

    private MenuItem CreateItem(ThemeModel lightTheme, string header)
    {
        var menuItem = new MenuItem
        {
            Header = header,
            Tag = lightTheme,
            ToggleType = MenuItemToggleType.Radio
        };
        menuItem.Click += (_, _) => ApplyPreset(lightTheme, ThemeModel.GetPairedDarkTheme(lightTheme)!);
        return menuItem;
    }

    private void ApplyPreset(ThemeModel lightTheme, ThemeModel darkTheme)
    {
        // 同时保存该配色方案的明暗主题，保留用户当前的明暗模式。
        var config = configService.CurrentConfig;
        config.ThemeName = lightTheme.Name;
        config.DarkThemeName = darkTheme.Name;
        var theme = config.ThemeVariantMode switch
        {
            ThemeVariantMode.Automatic when AppConfig.IsSystemDarkMode => darkTheme,
            ThemeVariantMode.Dark => darkTheme,
            _ => lightTheme
        };
        configService.ApplyTheme(theme.Name);
        configService.Save();
        UpdateChecks();
    }

    public void UpdateChecks()
    {
        var config = configService.CurrentConfig;
        var matched = false;
        foreach (var menuItem in Items)
        {
            if (menuItem.Items.Count > 0)
            {
                var children = menuItem.Items.OfType<MenuItem>().ToArray();
                foreach (var child in children)
                    child.IsChecked = MatchesPreset(child);
                menuItem.IsChecked = children.Any(child => child.IsChecked);
                matched |= menuItem.IsChecked;
            }
            else if (menuItem.Tag is ThemeModel)
            {
                menuItem.IsChecked = MatchesPreset(menuItem);
                matched |= menuItem.IsChecked;
            }
        }
        Items[^1].IsChecked = !matched;

        bool MatchesPreset(MenuItem item) => item.Tag is ThemeModel light &&
            config.ThemeName == light.Name && config.DarkThemeName == ThemeModel.GetPairedDarkTheme(light)?.Name;
    }
}
