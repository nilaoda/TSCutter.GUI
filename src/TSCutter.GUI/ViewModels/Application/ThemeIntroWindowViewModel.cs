using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;

namespace TSCutter.GUI.ViewModels.Application;

/// <summary>启动时显示一次的选主题窗口；点击后立即应用并保存。</summary>
public partial class ThemeIntroWindowViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    private readonly IConfigurationService configService;

    [ObservableProperty]
    private ThemeIntroItem? _selectedTheme;
    [ObservableProperty]
    private ThemeVariantMode _selectedThemeVariantMode;

    public ThemeIntroWindowViewModel(IConfigurationService configService)
    {
        this.configService = configService;
        var config = configService.CurrentConfig;
        // 每个系列只列默认配色，其他配色在主题菜单中选择；排列顺序与设置窗口一致。
        Themes = ThemePickerItem.Create(ThemeModel.AllThemes).Where(item => item.Theme is not null)
            .GroupBy(item => item.Theme!.Family).Select(family => new ThemeIntroItem(family.First().Theme!)).ToArray();
        _selectedThemeVariantMode = config.ThemeVariantMode;
        _selectedTheme = Themes.FirstOrDefault(item => item.LightTheme.Family == config.ThemeModel.Family);
        UpdatePreviews();
    }

    public event EventHandler? RequestClose;
    public bool? DialogResult { get; private set; }
    public IReadOnlyList<ThemeIntroItem> Themes { get; }
    /// <summary>每张卡片宽 192；平时每行三张，macOS 多一个系列，改为四张。</summary>
    public double ListWidth => (Themes.Count > 6 ? 4 : 3) * 192;

    partial void OnSelectedThemeChanged(ThemeIntroItem? value)
    {
        if (value is null)
            return;
        configService.CurrentConfig.ThemeName = value.LightTheme.Name;
        configService.CurrentConfig.DarkThemeName = value.DarkTheme.Name;
        Apply();
    }

    partial void OnSelectedThemeVariantModeChanged(ThemeVariantMode value)
    {
        configService.CurrentConfig.ThemeVariantMode = value;
        UpdatePreviews();
        Apply();
    }

    private void Apply()
    {
        configService.ApplyTheme(configService.CurrentConfig.ActiveThemeName);
        configService.Save();
    }

    internal void UpdatePreviews()
    {
        var isDark = configService.CurrentConfig.ActiveThemeName == configService.CurrentConfig.DarkThemeName;
        foreach (var theme in Themes)
            theme.PreviewVariant = (isDark ? theme.DarkTheme : theme.LightTheme).Variant;
    }

    [RelayCommand]
    private void Done()
    {
        DialogResult = true;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>选主题窗口中的一个主题系列。</summary>
public sealed partial class ThemeIntroItem(ThemeModel lightTheme) : ObservableObject
{
    public string Name => lightTheme.Family;
    public ThemeModel LightTheme => lightTheme;
    public ThemeModel DarkTheme { get; } = ThemeModel.GetPairedDarkTheme(lightTheme)!;

    /// <summary>缩略预览使用的配色，随明暗模式变化。</summary>
    [ObservableProperty]
    private ThemeVariant _previewVariant = lightTheme.Variant;
}
