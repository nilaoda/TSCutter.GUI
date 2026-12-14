using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Classic.Avalonia.Theme;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.Views.Editing;

public partial class JoinerWindow
{
    private async void OnPreviewSeam(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm || await vm.PrepareSeamPreviewAsync() is not { } preview)
            return;

        await vm.ModalGate.WaitAsync();
        try
        {
            if (ReferenceEquals(_viewModel, vm) && !vm.IsClosed && !_closeApproved)
                await ShowSeamPreviewAsync(vm, preview.Seams, preview.InitialIndex);
        }
        finally { vm.ModalGate.Release(); }
    }

    private async Task ShowSeamPreviewAsync(JoinerWindowViewModel vm, JoinerWindowViewModel.Seam[] seams, int initialIndex)
    {
        var strings = LocalizationManager.Instance;
        var selector = new ComboBox
        {
            ItemsSource = seams, SelectedIndex = initialIndex, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(selector, strings.String_Joiner_PreviewSeam);
        var keyFramesOnly = seams[0].Draft.Precision == JoinerPrecision.KeyFrame;
        var hint = keyFramesOnly ? strings.String_Joiner_SeamKeyFrameHint : strings.String_Joiner_SeamHint;
        var showMarks = new CheckBox
        {
            Content = new TextBlock { Text = strings.String_Joiner_SeamShowMarks, TextWrapping = TextWrapping.Wrap },
            IsVisible = keyFramesOnly
        };
        using var left = new SeamCard(strings.String_Joiner_BeforeSeam, keyFramesOnly);
        using var right = new SeamCard(strings.String_Joiner_AfterSeam, keyFramesOnly);
        var cards = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            Children = { left, right }, ColumnSpacing = 12, RowSpacing = 8
        };
        Grid.SetColumn(right, 1);
        cards.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 460;
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            Grid.SetColumnSpan(right, narrow ? 2 : 1);
            Grid.SetColumn(right, narrow ? 0 : 1);
            Grid.SetRow(right, narrow ? 1 : 0);
        };
        var body = new ScrollViewer
        {
            Content = new StackPanel { Spacing = 6, Children = { showMarks, cards } }
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        var restore = new Button { Content = strings.String_Joiner_SeamRestore, IsEnabled = false };
        var apply = new Button { Content = strings.String_Joiner_SeamApply, IsEnabled = false };
        var dismiss = new Button { Content = strings.String_Cancel, IsCancel = true };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { restore, apply, dismiss } };
        foreach (var button in actions.Children)
            button.Margin = new Thickness(6, 2, 0, 2);
        var content = new Grid { Margin = new Thickness(12), RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            RowSpacing = 8, Children = { selector, body, status, actions } };
        Grid.SetRow(body, 1);
        Grid.SetRow(status, 2);
        Grid.SetRow(actions, 3);
        var dialog = new ClassicWindow
        {
            Title = strings.String_Joiner_PreviewSeam, Content = content,
            Width = 840, Height = 530, MinWidth = 300, MinHeight = 260,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

        CancellationTokenSource? selection = null;
        JoinerWindowViewModel.SeamPreview? preview = null;
        Task loading = Task.CompletedTask;
        void SetStatus(string message)
        {
            status.Text = message;
            ToolTip.SetTip(status, message);
        }

        async Task RunAsync(Func<JoinerWindowViewModel.Seam, CancellationToken, Task> action, bool applying = false)
        {
            if (selection is null || selector.SelectedItem is not JoinerWindowViewModel.Seam seam)
                return;
            // 切换接缝时取消旧请求；串行等待上一次读取结束后再释放其解码器。
            var token = selection.Token;
            selector.IsEnabled = !applying;
            cards.IsEnabled = showMarks.IsEnabled = restore.IsEnabled = apply.IsEnabled = false;
            SetStatus(applying ? strings.String_Joiner_Inspecting : strings.String_Joiner_LoadingSeam);
            try
            {
                await loading;
                token.ThrowIfCancellationRequested();
                await action(seam, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception exception) { SetStatus(JoinerText.FormatError(exception)); }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    selector.IsEnabled = showMarks.IsEnabled = true;
                    cards.IsEnabled = left.HasImage && right.HasImage;
                    restore.IsEnabled = seam.IsChanged;
                    apply.IsEnabled = seam.Draft.HasChanges;
                }
            }
        }

        void LoadSelection(bool reset = false)
        {
            if (selector.SelectedItem is null)
                return;
            var previous = selection;
            previous?.Cancel();
            selection = new CancellationTokenSource();
            if (!reset)
            {
                left.Clear();
                right.Clear();
            }
            loading = RunAsync(async (seam, token) =>
            {
                preview?.Dispose();
                preview = new JoinerWindowViewModel.SeamPreview(seam, token);
                var frames = await preview.CaptureAsync(showMarks.IsChecked == true, reset);
                token.ThrowIfCancellationRequested();
                left.Show(frames.Before);
                right.Show(frames.After);
                SetStatus(hint);
            });
            previous?.Dispose();
        }

        void Step(bool before, bool forward, bool keyFrame)
        {
            if (!loading.IsCompleted || !cards.IsEnabled || preview is null)
                return;
            loading = RunAsync(async (seam, token) =>
            {
                var frame = await preview.StepAsync(before, forward, keyFrame, showMarks.IsChecked == true);
                token.ThrowIfCancellationRequested();
                if (frame is not null)
                    (before ? left : right).Show(frame);
                SetStatus(frame is null ? strings.String_Joiner_SeamLimit : hint);
            });
        }

        left.StepRequested += (forward, key) => Step(true, forward, key);
        right.StepRequested += (forward, key) => Step(false, forward, key);
        selector.SelectionChanged += (_, _) => LoadSelection();
        showMarks.IsCheckedChanged += (_, _) => LoadSelection();
        restore.Click += (_, _) => LoadSelection(reset: true);
        apply.Click += (_, _) => loading = RunAsync(async (seam, token) =>
        {
            await vm.ApplySeamChangesAsync(seam.Draft, token);
            dialog.Close();
        }, applying: true);
        dialog.Opened += (_, _) => LoadSelection();
        dialog.Closed += (_, _) => selection?.Cancel();
        dismiss.Click += (_, _) => dialog.Close();
        WindowCommands.FitInWebViewport(dialog);
        try { await dialog.ShowDialog(this); }
        finally
        {
            selection?.Cancel();
            await loading;
            preview?.Dispose();
            selection?.Dispose();
        }
    }

    private sealed class SeamCard : StackPanel, IDisposable
    {
        private readonly Image _image = new() { Height = 200, Stretch = Stretch.Uniform };
        private readonly TextBlock _source = new() { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _mark = new();
        private readonly TextBlock _actual = new();
        public bool HasImage => _image.Source is not null;

        public event Action<bool, bool>? StepRequested;

        public SeamCard(string heading, bool keyFramesOnly)
        {
            var strings = LocalizationManager.Instance;
            Spacing = 4;
            Children.Add(new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold });
            Children.Add(_source);
            AutomationProperties.SetName(_image, heading);
            var picture = new Border { Background = Brushes.Black, Child = _image };
            Children.Add(picture);
            Children.Add(_mark);
            Children.Add(_actual);
            var controls = new Grid { ColumnDefinitions = new ColumnDefinitions(keyFramesOnly ? "*,*" : "*,*,*,*"), ColumnSpacing = 4 };
            Children.Add(controls);
            AddButton("« K", strings.String_Shortcuts_PreviousKeyFrame, false, true);
            if (!keyFramesOnly)
            {
                AddButton("−1", strings.String_Joiner_SeamPreviousFrame, false, false);
                AddButton("+1", strings.String_Joiner_SeamNextFrame, true, false);
            }
            AddButton("K »", strings.String_Shortcuts_NextKeyFrame, true, true);

            void AddButton(string caption, string hint, bool forward, bool keyFrame)
            {
                var button = new Button { Content = caption, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0 };
                AutomationProperties.SetName(button, $"{heading}: {hint}");
                ToolTip.SetTip(button, hint);
                button.Click += (_, _) => StepRequested?.Invoke(forward, keyFrame);
                Grid.SetColumn(button, controls.Children.Count);
                controls.Children.Add(button);
            }

            ulong? previousGesture = null;
            picture.PointerWheelChanged += (_, e) =>
            {
                var keyFrame = keyFramesOnly || e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                var amount = e.Delta.Y != 0 ? e.Delta.Y : keyFrame ? e.Delta.X : 0;
                if (amount == 0)
                    return;
                e.Handled = true;
                var input = WheelInput.Read(picture, e.Timestamp);
                if (input.Momentum)
                    return;
                if (input.Precise)
                {
                    var now = input.Timestamp ?? (ulong)Environment.TickCount64;
                    var previous = previousGesture;
                    previousGesture = now;
                    if ((input.Phase & 1) == 0 && previous is { } last && now >= last && now - last < 180)
                        return;
                }
                StepRequested?.Invoke(amount < 0, keyFrame);
            };
        }

        public void Show(JoinerWindowViewModel.SeamImage frame)
        {
            var strings = LocalizationManager.Instance;
            using var data = new MemoryStream(frame.Data, writable: false);
            var bitmap = new Bitmap(data);
            Clear();
            _image.Source = bitmap;
            _source.Text = frame.Source;
            ToolTip.SetTip(_source, frame.Source);
            var mark = frame.Marker is { } marker ? CommonUtil.FormatSeconds(marker.Time) : strings.String_ClipPoints_EndOfFile;
            _mark.Text = string.Format(strings.String_Joiner_SeamMark, mark);
            _actual.Text = string.Format(strings.String_Joiner_SeamActual, CommonUtil.FormatSeconds(frame.Seconds));
        }

        public void Clear()
        {
            var bitmap = _image.Source as Bitmap;
            _image.Source = null;
            bitmap?.Dispose();
            _source.Text = _mark.Text = _actual.Text = "";
        }

        public void Dispose() => Clear();
    }
}
