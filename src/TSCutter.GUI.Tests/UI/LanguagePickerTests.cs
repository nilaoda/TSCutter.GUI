using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Splat;
using TSCutter.GUI.Controls;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Application;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

/// <summary>共用的语言选择框：列出常用语言与来源中的代码，选“自定义…”后在原位填写三字母代码。</summary>
[Collection("Avalonia UI")]
public sealed class LanguagePickerTests
{
    [Fact]
    public Task ListsCommonAndKnownLanguages() => RunAsync((window, picker, choices, _) =>
    {
        var strings = LocalizationManager.Instance;
        var options = Options();
        Assert.Equal((strings.String_TsRemux_Language_None, "粤语 (yue)"), (options[0].Label, options.Single(option => option.Code == "yue").Label));
        Assert.Equal(strings.String_LanguagePicker_Custom, options[^1].Label);
        // 按键查找和读屏软件使用显示的名称。
        Assert.All(options, option => Assert.Equal(option.Label, option.ToString()));

        // 来源中的代码列在常用语言之后，已有的与不规范的不重复列出。
        picker.KnownLanguages = ["chi", "qaa", "CHI", ""];
        Assert.Equal(["qaa"], Options().Where(option => option.Label == option.Code).Select(option => option.Code));
        picker.Language = "yue";
        Assert.Equal("yue", Selected());
        // 不规范的现有值照原样显示，不会被改掉。
        picker.Language = "chi,eng";
        Assert.Equal(("chi,eng", "chi,eng"), (Selected(), picker.Language));
        picker.Language = "yue";
        picker.EmptyText = "keep";
        Assert.Equal(("keep", "yue"), (Options()[0].Label, Selected()));
        choices.SelectedItem = Options()[0];
        Assert.Equal("", picker.Language);

        App.LocalizationService.SwitchLanguage("en-US");
        Assert.Contains(Options(), option => option.Label == "Cantonese (yue)");

        TrackLanguageOption[] Options() => choices.ItemsSource!.Cast<TrackLanguageOption>().ToArray();
        string Selected() => ((TrackLanguageOption)choices.SelectedItem!).Code;
    });

    [Fact]
    public Task CustomCodesAreTypedInPlace() => RunAsync((window, picker, choices, editor) =>
    {
        picker.Language = "yue";
        // 不完整时回车仍停在输入框；数字等字符不能输入，大写转为小写。
        Edit();
        Assert.Equal("yue", editor.Text);
        window.KeyTextInput("F1");
        Assert.Equal("yue", editor.Text);
        window.KeyTextInput("F");
        window.KeyTextInput("1");
        window.KeyTextInput("i");
        Press(Key.Enter);
        Assert.True(editor.IsVisible);
        Assert.Equal("yue", picker.Language);
        foreach (var letter in "FIL")
            window.KeyTextInput(letter.ToString());
        Press(Key.Enter);
        Assert.False(editor.IsVisible);
        Assert.Equal(("fil", "fil"), (picker.Language, ((TrackLanguageOption)choices.SelectedItem!).Code));
        Assert.True(choices.IsFocused);

        // Esc 与不完整时移开焦点都保持原来的语言，完整时移开焦点即采用。
        Edit();
        window.KeyTextInput("swe");
        Press(Key.Escape);
        Assert.Equal((false, "fil"), (editor.IsVisible, picker.Language));
        Edit();
        window.KeyTextInput("sw");
        Leave();
        Assert.Equal((false, "fil"), (editor.IsVisible, picker.Language));
        Edit();
        window.KeyTextInput("swe");
        Leave();
        Assert.Equal((false, "swe"), (editor.IsVisible, picker.Language));

        // 换成另一条轨道时放弃未完成的输入。
        Edit();
        window.KeyTextInput("dan");
        picker.DataContext = new object();
        Assert.Equal((false, "swe"), (editor.IsVisible, picker.Language));

        void Edit()
        {
            choices.SelectedItem = choices.ItemsSource!.Cast<TrackLanguageOption>().Last();
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor is { IsVisible: true, IsFocused: true });
        }
        void Press(Key key)
        {
            window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
        }
        void Leave()
        {
            ((StackPanel)window.Content!).Children.OfType<Button>().Single().Focus();
            Dispatcher.UIThread.RunJobs();
        }
    });

    /// <summary>从展开的列表中点“自定义…”：列表收起后输入框取得焦点，不撑高控件。</summary>
    [Fact]
    public Task ClickingCustomInTheOpenListStartsTyping() => RunAsync((window, picker, choices, editor) =>
    {
        choices.IsDropDownOpen = true;
        Dispatcher.UIThread.RunJobs();
        choices.ScrollIntoView(choices.ItemCount - 1);
        Dispatcher.UIThread.RunJobs();
        var item = choices.ContainerFromIndex(choices.ItemCount - 1)!;
        var root = TopLevel.GetTopLevel(item)!;
        root.UpdateLayout();
        var point = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), root)!.Value;
        root.MouseDown(point, MouseButton.Left);
        root.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.False(choices.IsDropDownOpen);
        Assert.True(editor is { IsVisible: true, IsFocused: true });
        Assert.Equal((choices.Bounds.Height, choices.Bounds.Height), (picker.Bounds.Height, editor.Bounds.Height));
        // 行高很小时输入框里也不出现滚动条。
        picker.Height = 14;
        window.UpdateLayout();
        Assert.Equal(14, editor.Bounds.Height);
        Assert.DoesNotContain(editor.GetVisualDescendants().OfType<ScrollBar>(), bar => bar.IsEffectivelyVisible);
        window.KeyTextInput("fil");
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((false, "fil"), (editor.IsVisible, picker.Language));
    });

    private static async Task RunAsync(Action<Window, LanguagePicker, ComboBox, TextBox> action)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            locale.SwitchLanguage("zh-CN");
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            var picker = new LanguagePicker { Width = 136 };
            var window = new Window { Content = new StackPanel { Children = { picker, new Button { Content = "next" } } } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                action(window, picker, picker.GetVisualDescendants().OfType<ComboBox>().Single(),
                    ((Panel)picker.Content!).Children.OfType<TextBox>().Single());
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
