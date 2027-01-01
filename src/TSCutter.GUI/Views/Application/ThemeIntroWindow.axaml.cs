using Classic.Avalonia.Theme;
using TSCutter.GUI.ViewModels.Application;

namespace TSCutter.GUI.Views.Application;

public partial class ThemeIntroWindow : ClassicWindow
{
    public ThemeIntroWindow()
    {
        InitializeComponent();
        // 自动模式下系统切换深浅色时，预览一起更新。
        ActualThemeVariantChanged += (_, _) => (DataContext as ThemeIntroWindowViewModel)?.UpdatePreviews();
    }
}
