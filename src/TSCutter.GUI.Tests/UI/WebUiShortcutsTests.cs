using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Classic.Avalonia.Theme;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Web;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class WebUiShortcutsTests
{
    [Theory]
    [InlineData("Ctrl+O", "Meta+O")]
    [InlineData("Meta+Shift+Z", "Ctrl+Shift+Z")]
    [InlineData("Ctrl+Meta+F", null)]
    [InlineData("Shift+Left", null)]
    public void CounterpartSwapsOnlyASingleCommandModifier(string gesture, string? expected)
    {
        var counterpart = WebUiShortcuts.Counterpart(KeyGesture.Parse(gesture));
        Assert.Equal(expected is null ? null : KeyGesture.Parse(expected), counterpart);
    }

    [Fact]
    public async Task WindowShortcutsAndTextEditingAcceptBothControlAndCommand()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch(() =>
        {
            var opened = 0;
            var textBox = new TextBox { Text = "片段名称" };
            var window = new ClassicWindow { Content = textBox };
            window.KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse("Ctrl+O"), Command = new RelayCommand(() => ++opened) });
            window.KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse("Meta+O"), Command = new RelayCommand(() => opened += 10) });
            window.KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse("Ctrl+Meta+F"), Command = new RelayCommand(() => { }) });
            var hotkeys = Avalonia.Application.Current!.PlatformSettings!.HotkeyConfiguration;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                WebUiShortcuts.AddCounterparts(window);
                WebUiShortcuts.AddCounterparts(window);
                // 已有对应绑定的不重复添加，两种修饰键都有的组合不变。
                Assert.Equal(3, window.KeyBindings.Count);

                window.KeyBindings.Clear();
                window.KeyBindings.Add(new KeyBinding { Gesture = KeyGesture.Parse("Ctrl+O"), Command = new RelayCommand(() => ++opened) });
                WebUiShortcuts.AddCounterparts(window);
                Assert.Equal(2, window.KeyBindings.Count);
                window.KeyPressQwerty(PhysicalKey.O, RawInputModifiers.Meta);
                window.KeyPressQwerty(PhysicalKey.O, RawInputModifiers.Control);
                Assert.Equal(2, opened);

                // 换绑命令后对应的绑定跟着变。
                var replaced = 0;
                window.KeyBindings[0].Command = new RelayCommand(() => ++replaced);
                window.KeyPressQwerty(PhysicalKey.O, RawInputModifiers.Meta);
                Assert.Equal(1, replaced);

                WebUiShortcuts.AddCounterparts(hotkeys.SelectAll);
                var count = hotkeys.SelectAll.Count;
                WebUiShortcuts.AddCounterparts(hotkeys.SelectAll);
                Assert.Equal(count, hotkeys.SelectAll.Count);
                textBox.Focus();
                textBox.CaretIndex = 0;
                window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Meta);
                Assert.Equal("片段名称", textBox.SelectedText);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
