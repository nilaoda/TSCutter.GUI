using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using TSCutter.GUI.Themes;

namespace TSCutter.GUI.Controls;

/// <summary>用指定主题自己的配色画出的窗口缩略图，不受程序当前主题影响。</summary>
public partial class ThemePreview : UserControl
{
    public static readonly StyledProperty<ThemeVariant?> VariantProperty =
        AvaloniaProperty.Register<ThemePreview, ThemeVariant?>(nameof(Variant));

    public ThemePreview()
    {
        InitializeComponent();
    }

    public ThemeVariant? Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != VariantProperty || Variant is not { } variant)
            return;
        Scope.RequestedThemeVariant = variant;
        Frame.Classes.Set("macos", CustomTheme.IsMacOS(variant));
        Frame.Classes.Set("classic", !CustomTheme.IsMacOS(variant) && !CustomTheme.IsDesktopTheme(variant));
        Frame.Classes.Set("windows8", CustomTheme.IsWindows8(variant));
    }
}
