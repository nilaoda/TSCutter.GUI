using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Controls;

/// <summary>
/// 轨道语言选择框：列出常用语言，选择最后一项“自定义…”后在原位填写三字母代码。
/// 回车或移开焦点时采用，Esc 或代码不完整时保持原来的语言。
/// </summary>
public partial class LanguagePicker : UserControl
{
    /// <summary>三个小写字母的语言代码，空串表示第一项。来源中不规范的代码照原样列出。</summary>
    public static readonly StyledProperty<string?> LanguageProperty =
        AvaloniaProperty.Register<LanguagePicker, string?>(nameof(Language), "", defaultBindingMode: BindingMode.TwoWay);

    /// <summary>第一项的文字；为 null 时是“不指定”。</summary>
    public static readonly StyledProperty<string?> EmptyTextProperty =
        AvaloniaProperty.Register<LanguagePicker, string?>(nameof(EmptyText));

    /// <summary>常用语言之外另外列出的代码，例如来源各轨道的语言。</summary>
    public static readonly StyledProperty<IEnumerable<string>?> KnownLanguagesProperty =
        AvaloniaProperty.Register<LanguagePicker, IEnumerable<string>?>(nameof(KnownLanguages));

    private TrackLanguageOption? custom;
    private ILocalizationService? localization;
    private bool updating;

    public LanguagePicker()
    {
        InitializeComponent();
        Choices.SelectionChanged += OnSelectionChanged;
        Editor.LostFocus += OnEditorLostFocus;
        Editor.AddHandler(TextInputEvent, OnEditorTextInput, RoutingStrategies.Tunnel);
        Editor.AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        Refresh();
    }

    public string? Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    public string? EmptyText
    {
        get => GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public IEnumerable<string>? KnownLanguages
    {
        get => GetValue(KnownLanguagesProperty);
        set => SetValue(KnownLanguagesProperty, value);
    }

    private bool IsEditing => Editor.IsVisible;
    private string Current => (Language ?? "").Trim().ToLowerInvariant();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        localization = App.LocalizationService;
        if (localization is not null)
            localization.LanguageChanged += Refresh;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (localization is not null)
            localization.LanguageChanged -= Refresh;
        localization = null;
        EndEdit();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        // 表格复用单元格时，未完成的输入不能写进另一条轨道。
        EndEdit();
        base.OnDataContextChanged(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LanguageProperty || change.Property == EmptyTextProperty || change.Property == KnownLanguagesProperty)
        {
            if (change.Property == LanguageProperty)
                EndEdit();
            Refresh();
        }
        else if (change.Property == AutomationProperties.NameProperty)
        {
            AutomationProperties.SetName(Choices, change.GetNewValue<string?>());
            AutomationProperties.SetName(Editor, change.GetNewValue<string?>());
        }
    }

    private void Refresh()
    {
        if (Choices is null)
            return;
        var current = Current;
        var options = TrackLanguageText.Options((KnownLanguages ?? []).Where(AudioTrackLanguages.IsCode).Append(current),
            EmptyText ?? LocalizationManager.Instance.String_TsRemux_Language_None);
        custom = new TrackLanguageOption("", LocalizationManager.Instance.String_LanguagePicker_Custom);
        updating = true;
        Choices.ItemsSource = options.Append(custom).ToArray();
        Choices.SelectedItem = options.First(option => option.Code == current);
        updating = false;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updating || Choices.SelectedItem is not TrackLanguageOption option)
            return;
        if (!ReferenceEquals(option, custom))
        {
            SetCurrentValue(LanguageProperty, option.Code);
            return;
        }
        // 下拉列表收起时会取回焦点，之后再显示输入框。
        Refresh();
        Dispatcher.UIThread.Post(BeginEdit, DispatcherPriority.Background);
    }

    private void BeginEdit()
    {
        if (!IsEffectivelyEnabled || !IsEffectivelyVisible)
            return;
        Editor.Text = AudioTrackLanguages.IsCode(Current) ? Current : "";
        Choices.Opacity = 0;
        Choices.IsHitTestVisible = false;
        Choices.Focusable = false;
        Editor.IsVisible = true;
        Editor.Focus();
        Editor.SelectAll();
    }

    private void EndEdit()
    {
        if (Editor is null || !IsEditing)
            return;
        Editor.IsVisible = false;
        Choices.Opacity = 1;
        Choices.IsHitTestVisible = true;
        Choices.Focusable = true;
    }

    private void OnEditorTextInput(object? sender, TextInputEventArgs e) =>
        e.Handled = e.Text?.All(char.IsAsciiLetter) != true;

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;
        // 不触发窗口的默认按钮与取消按钮。
        e.Handled = true;
        if (e.Key == Key.Enter && !TryCommit())
        {
            Editor.SelectAll();
            return;
        }
        EndEdit();
        Choices.Focus();
    }

    private void OnEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        // 打开输入框的右键菜单时也会失去焦点。
        if (!IsEditing || Editor.ContextFlyout is { IsOpen: true } || Editor.ContextMenu is { IsOpen: true })
            return;
        TryCommit();
        EndEdit();
    }

    private bool TryCommit()
    {
        var code = (Editor.Text ?? "").Trim().ToLowerInvariant();
        if (!AudioTrackLanguages.IsCode(code))
            return false;
        SetCurrentValue(LanguageProperty, code);
        return true;
    }
}
