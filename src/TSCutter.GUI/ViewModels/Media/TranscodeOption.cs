using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TSCutter.GUI.ViewModels.Media;

/// <summary>设置中的一个下拉选项：值与显示文字。</summary>
public sealed record TranscodeChoice<T>(T Value, string Text)
{
    public override string ToString() => Text;
}

/// <summary>设置中的一个下拉框供界面绑定的内容。</summary>
public abstract partial class TranscodeOption : ObservableObject
{
    public abstract IReadOnlyList<object> Items { get; }
    public abstract object? SelectedItem { get; set; }
    /// <summary>没有选中项时显示的文字。</summary>
    [ObservableProperty] private string _placeholder = "";
}

/// <summary>
/// 设置中的一个下拉框，可以同时对应多个任务：各任务的值不同时没有选中项，显示提示文字，不改动它就保持各自的值。
/// </summary>
/// <param name="apply">用户选择了一个值。</param>
public sealed partial class TranscodeOption<T>(Action<T> apply) : TranscodeOption
{
    private bool refreshing;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Items))] private IReadOnlyList<TranscodeChoice<T>> _choices = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedItem))] private TranscodeChoice<T>? _selected;

    public override IReadOnlyList<object> Items => Choices;
    public override object? SelectedItem { get => Selected; set => Selected = value as TranscodeChoice<T>; }

    partial void OnSelectedChanged(TranscodeChoice<T>? value)
    {
        // 下拉框更换选项时会先清空选择，不是用户的操作。
        if (!refreshing && value is not null)
            apply(value.Value);
    }

    /// <summary>更新选项，并按各任务的值选中对应的一项；<paramref name="values"/> 不一致时不选中。</summary>
    internal void Refresh(IReadOnlyList<TranscodeChoice<T>> choices, IReadOnlyList<T> values, string placeholder)
    {
        refreshing = true;
        try
        {
            if (!Choices.SequenceEqual(choices))
                Choices = choices;
            var comparer = EqualityComparer<T>.Default;
            Selected = values.Count > 0 && values.All(value => comparer.Equals(value, values[0]))
                ? Choices.FirstOrDefault(choice => comparer.Equals(choice.Value, values[0])) : null;
            Placeholder = placeholder;
        }
        finally { refreshing = false; }
    }
}
