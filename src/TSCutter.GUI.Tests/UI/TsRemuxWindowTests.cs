using Avalonia.Controls;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Classic.Avalonia.Theme;
using Splat;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Themes;
using TSCutter.GUI.Utils.TransportStream.Packets;
using TSCutter.GUI.ViewModels.TransportStream.Processing;
using TSCutter.GUI.Views.TransportStream.Processing;
using Xunit;

namespace TSCutter.GUI.Tests.UI;

[Collection("Avalonia UI")]
public sealed class TsRemuxWindowTests
{
    [Fact]
    public async Task TrackSelectionKeepsTheGridHeightAndEnablesTransferEditingOnlyForKeptHevc()
    {
        var folder = Directory.CreateTempSubdirectory("ts-remux-ui-");
        try
        {
            await VerifyTrackSelectionAsync(Path.Combine(folder.FullName, "tracks.ts"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static async Task VerifyTrackSelectionAsync(string path)
    {
        var pat = TsPsiSectionBuilder.BuildPat(1, 0, [new(1, 0x100)]);
        var pmt = TsPsiSectionBuilder.BuildPmt(1, 0, 0x101, [],
        [
            new(0x101, new TsStreamDefinition { StreamType = TsStreamTypes.Hevc }),
            new(0x102, new TsStreamDefinition { StreamType = TsStreamTypes.PrivateData, Descriptors = [0x7A, 1, 0] })
        ]);
        var tables = Enumerable.Range(0, 4).SelectMany(_ => new[] { (0, pat), (0x100, pmt) }).ToArray();
        await File.WriteAllBytesAsync(path,
            TsProgramTablePacketizer.Create(tables, TsPacketLayout.FromPacketOffset(188, 0), 0, new int[8192]));

        using var session = HeadlessUnitTestSession.StartNew(typeof(ThemeTestAppBuilder));
        await session.Dispatch<bool>(async () =>
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = resolver.WithResolver();
            var locale = new LocalizationService();
            Locator.CurrentMutable.RegisterConstant<ILocalizationService>(locale);
            locale.SwitchLanguage("en-US");
            Avalonia.Application.Current!.Styles.Insert(1, new StyleInclude(new Uri("avares://TSCutterGUI/"))
            {
                Source = new Uri("avares://Classic.Avalonia.Theme.DataGrid/Classic.axaml")
            });
            var window = new TsRemuxWindow();
            window.Width = window.MinWidth;
            try
            {
                window.Show();
                Flush(window);
                var viewModel = new TsRemuxWindowViewModel(null!) { FilePath = path };
                window.DataContext = viewModel;
                await viewModel.ProbeCommand.ExecuteAsync(null);
                var service = Assert.Single(viewModel.Services);
                var video = service.Tracks.Single(track => track.CanEditTransferCharacteristic);
                var audio = service.Tracks.Single(track => !track.CanEditTransferCharacteristic);
                Assert.Equal("Audio", audio.RoleText);
                var grid = window.GetVisualDescendants().OfType<DataGrid>()
                    .Single(control => ReferenceEquals(control.ItemsSource, service.Tracks));
                var transfer = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(control => ReferenceEquals(control.ItemsSource, viewModel.TransferOptions));
                var serviceType = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(control => ReferenceEquals(control.ItemsSource, viewModel.ServiceTypeOptions));

                foreach (var theme in new[] { ClassicTheme.Standard, CustomTheme.MacOS })
                {
                    window.RequestedThemeVariant = theme;
                    Flush(window);
                    viewModel.SelectedService = service;
                    viewModel.SelectedTrack = video;
                    Flush(window);
                    Assert.True(transfer.IsEffectivelyVisible);
                    Assert.True(transfer.IsEffectivelyEnabled);
                    Assert.Same(serviceType.Parent, transfer.Parent);
                    Assert.Equal(serviceType.Bounds.Top, transfer.Bounds.Top, precision: 0);
                    Assert.True(serviceType.Bounds.Right < transfer.Bounds.Left);
                    var rightEdge = transfer.Bounds.Right;
                    var gridHeight = grid.Bounds.Height;
                    Assert.True(gridHeight > 0);

                    video.IsSelected = false;
                    Flush(window);
                    Assert.True(transfer.IsEffectivelyVisible);
                    Assert.False(transfer.IsEffectivelyEnabled);
                    video.IsSelected = true;

                    viewModel.SelectedTrack = audio;
                    Flush(window);
                    Assert.False(transfer.IsEffectivelyVisible);
                    Assert.Equal(rightEdge, serviceType.Bounds.Right, precision: 0);
                    Assert.Equal(gridHeight, grid.Bounds.Height);
                }

                await viewModel.DetectCodecsCommand.ExecuteAsync(null);
                Assert.Equal(TsCodecDetectionStatus.NoPayload, audio.CodecDetection!.Status);
                Assert.False(viewModel.CanApplyDetectedCodecs);
                audio.CodecDetection = new(TsCodecDetectionStatus.Detected, TsRemuxStreamCodec.Ac3);
                Assert.True(viewModel.CanApplyDetectedCodecs);
                audio.IsSelected = false;
                Assert.False(viewModel.CanApplyDetectedCodecs);
                audio.IsSelected = true;
                viewModel.ApplyDetectedCodecsCommand.Execute(null);
                Assert.False(viewModel.CanApplyDetectedCodecs);
                Flush(window);
                var codecSelector = grid.GetVisualDescendants().OfType<ComboBox>()
                    .Single(control => ReferenceEquals(control.DataContext, audio) &&
                        ReferenceEquals(control.ItemsSource, viewModel.CodecOptions));
                Assert.Same(audio.SelectedOutputCodec, codecSelector.SelectedItem);
                locale.SwitchLanguage("zh-CN");
                Flush(window);
                Assert.Equal(TsRemuxStreamCodec.Ac3, audio.SelectedOutputCodec!.Value);
                Assert.Equal("保持原样", viewModel.CodecOptions[0].DisplayName);
                Assert.Contains("AC-3 · 声明不符", audio.DetectedCodecText);
                // MPEG 音频以层名开头，括号里写出 MPEG-1 或 MPEG-2，并随界面语言切换。
                audio.CodecDetection = new(TsCodecDetectionStatus.Detected, TsRemuxStreamCodec.Mpeg1Audio,
                    TsMpegAudioLayer.LayerII);
                locale.SwitchLanguage("en-US");
                Flush(window);
                Assert.StartsWith("MP2 (MPEG-1 Audio Layer II) · ", audio.DetectedCodecText);
                locale.SwitchLanguage("zh-CN");
                Flush(window);
                Assert.Equal("MP2（MPEG-1 音频层 II） · 声明不符", audio.DetectedCodecText);
                Assert.Contains(viewModel.CodecOptions, option => option.DisplayName == "MPEG-1 音频");
                Assert.Contains("1 处编码声明修改", viewModel.ChangeSummaryText);
                viewModel.SelectedTrack = video;
                video.SelectedTransferCharacteristic = viewModel.TransferOptions.Single(option =>
                    option.Value == TsRemuxTransferCharacteristic.Pq);
                video.SelectedOutputCodec = viewModel.CodecOptions.Single(option => option.Value == TsRemuxStreamCodec.H264);
                Flush(window);
                Assert.False(transfer.IsEffectivelyVisible);
                object?[] arguments = [null, null];
                var build = typeof(TsRemuxWindowViewModel).GetMethod("TryBuildConfiguration", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.True((bool)build.Invoke(viewModel, arguments)!, arguments[1] as string);
                var configuration = Assert.IsType<TsRemuxConfiguration>(arguments[0]);
                var catalog = await new TsStreamAnalyzer().AnalyzeAsync(path);
                var plan = new TsRemuxEngine().BuildPlan(catalog, configuration);
                var outputAudio = plan.Programs[0].Streams.Single(stream => stream.SourcePid == audio.SourcePid);
                Assert.Equal(TsStreamTypes.PrivateData, outputAudio.Definition.StreamType);
                Assert.Equal([0x6A, 1, 0], outputAudio.Definition.Descriptors);
                Assert.Null(configuration.Services[0].Tracks.Single(track => track.SourcePid == video.SourcePid).OutputTransferCharacteristic);
                audio.IsSelected = false;
                Assert.False(codecSelector.IsEffectivelyEnabled);
                Assert.Contains("1 处编码声明修改", viewModel.ChangeSummaryText);
            }
            finally
            {
                window.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    private static void Flush(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
