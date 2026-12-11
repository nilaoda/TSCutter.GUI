using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace TSCutter.GUI.Web;

// 网页端可能来自 Windows 浏览器，也可能来自交换了 Control 与 ⌘ 的 Mac；
// 远程界面的组合快捷键同时接受 Ctrl 和 ⌘，两种按法都能触发。
internal static class WebUiShortcuts
{
    // 无界面平台注册快捷键配置后调用；之后打开的窗口也补上另一种修饰键。
    internal static void Install()
    {
        if (AvaloniaLocator.Current.GetService<PlatformHotkeyConfiguration>() is { } hotkeys)
        {
            foreach (var gestures in new[]
            {
                hotkeys.Copy, hotkeys.Cut, hotkeys.Paste, hotkeys.Undo, hotkeys.Redo, hotkeys.SelectAll,
                hotkeys.MoveCursorToTheStartOfLine, hotkeys.MoveCursorToTheEndOfLine,
                hotkeys.MoveCursorToTheStartOfDocument, hotkeys.MoveCursorToTheEndOfDocument,
                hotkeys.MoveCursorToTheStartOfLineWithSelection, hotkeys.MoveCursorToTheEndOfLineWithSelection,
                hotkeys.MoveCursorToTheStartOfDocumentWithSelection, hotkeys.MoveCursorToTheEndOfDocumentWithSelection,
                hotkeys.OpenContextMenu, hotkeys.Back, hotkeys.PageUp, hotkeys.PageDown, hotkeys.PageLeft, hotkeys.PageRight
            })
                AddCounterparts(gestures);
        }
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => AddCounterparts(window), RoutingStrategies.Direct);
    }

    // 只含 Ctrl 或只含 ⌘ 的组合键换成另一种；两者都有或都没有时不变。
    internal static KeyGesture? Counterpart(KeyGesture gesture)
    {
        const KeyModifiers both = KeyModifiers.Control | KeyModifiers.Meta;
        var command = gesture.KeyModifiers & both;
        return command is KeyModifiers.Control or KeyModifiers.Meta
            ? new KeyGesture(gesture.Key, gesture.KeyModifiers ^ both)
            : null;
    }

    internal static void AddCounterparts(List<KeyGesture> gestures)
    {
        foreach (var gesture in gestures.ToArray())
        {
            if (Counterpart(gesture) is { } counterpart && !gestures.Contains(counterpart))
                gestures.Add(counterpart);
        }
    }

    // 新绑定跟随原绑定的命令和参数，原绑定换了命令也保持一致。
    internal static void AddCounterparts(InputElement element)
    {
        foreach (var binding in element.KeyBindings.ToArray())
        {
            if (binding.Gesture is not { } gesture || Counterpart(gesture) is not { } counterpart ||
                element.KeyBindings.Any(existing => counterpart.Equals(existing.Gesture)))
                continue;
            var copy = new KeyBinding { Gesture = counterpart };
            copy.Bind(KeyBinding.CommandProperty, binding.GetObservable(KeyBinding.CommandProperty));
            copy.Bind(KeyBinding.CommandParameterProperty, binding.GetObservable(KeyBinding.CommandParameterProperty));
            element.KeyBindings.Add(copy);
        }
    }
}
