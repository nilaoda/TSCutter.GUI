using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TSCutter.GUI.ViewModels.Editing.Export;

/// <summary>
/// 音频延迟：当前文件的音频相对视频推后（正数）或提前（负数）的毫秒数。
/// 只有勾选启用后才生效：导出时改写音轨时间戳（TS 原包复制时只改 PES 头中的时间戳），预览播放与导航条波形按同样的延迟平移；
/// 未勾选时导出仍是原样复制，输入框中的数值保留。
/// </summary>
public sealed partial class AudioDelayViewModel : ObservableObject
{
    // 已经通知过的延迟，生效值不变时不重复通知。
    private int appliedMs;

    [ObservableProperty]
    public partial int Milliseconds { get; set; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    /// <summary>实际生效的延迟：未启用时为 0。</summary>
    public int EffectiveMs => IsEnabled ? Milliseconds : 0;

    public int Minimum => -AudioDelay.MaxMilliseconds;
    public int Maximum => AudioDelay.MaxMilliseconds;

    /// <summary>正在从工程恢复：工程记录的导出结果就是按这个延迟生成的，不重置片段的导出状态。</summary>
    internal bool IsRestoring { get; private set; }

    /// <summary>数值或开关有变化，不论是否影响生效的延迟。</summary>
    internal event Action? Changed;

    internal event Action? EffectiveChanged;

    partial void OnMillisecondsChanged(int value)
    {
        var clamped = AudioDelay.Clamp(value);
        if (clamped != value)
        {
            Milliseconds = clamped;
            return;
        }
        Apply();
    }

    partial void OnIsEnabledChanged(bool value) => Apply();

    private void Apply()
    {
        OnPropertyChanged(nameof(EffectiveMs));
        Changed?.Invoke();
        if (EffectiveMs == appliedMs)
            return;
        appliedMs = EffectiveMs;
        EffectiveChanged?.Invoke();
    }

    /// <summary>数值清零，保留开关。</summary>
    [RelayCommand]
    private void Clear() => Milliseconds = 0;

    /// <summary>关闭或更换视频时恢复默认：不启用、数值为 0。</summary>
    internal void Reset()
    {
        IsEnabled = false;
        Milliseconds = 0;
    }

    internal void Restore(int milliseconds, bool enabled)
    {
        IsRestoring = true;
        try
        {
            Milliseconds = milliseconds;
            IsEnabled = enabled;
        }
        finally { IsRestoring = false; }
    }
}
