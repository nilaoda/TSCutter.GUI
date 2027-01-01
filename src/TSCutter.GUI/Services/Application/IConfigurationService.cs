using TSCutter.GUI.Models.Application;


namespace TSCutter.GUI.Services.Application;

public interface IConfigurationService
{
    AppConfig CurrentConfig { get; }
    void Load();
    void Save();
    void ApplyTheme(string theme);
    void ApplyLanguage(string language);
    /// <summary>启动后是否应显示选主题窗口。</summary>
    bool ShouldShowThemeIntro => false;
}