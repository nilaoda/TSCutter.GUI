using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FFmpeg.AutoGen.Abstractions;
using HanumanInstitute.MvvmDialogs;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.ViewModels.Editing;

/// <summary>为拼接队列中的一个文件选择音轨和字幕轨，每条输出轨道选一条，或不输出这条轨道。</summary>
public sealed partial class JoinerTracksViewModel : ViewModelBase, IModalDialogViewModel, ICloseable
{
    private static LocalizationManager Strings => LocalizationManager.Instance;
    private JoinerTrackOptions? _options;

    public event EventHandler? RequestClose;
    public bool? DialogResult { get; private set; }
    public string FirstSource { get; private set; } = "";
    public string Source { get; private set; } = "";
    public IReadOnlyList<JoinerTrackRow> Rows { get; private set; } = [];
    public bool HasRows => Rows.Count > 0;

    /// <summary>每条输出轨道都已选择。</summary>
    public bool IsComplete => Rows.All(row => row.Selected is not null);

    /// <summary>选择完成后，没有被任何输出轨道选中的轨道，不写入成品。</summary>
    public string UnusedText
    {
        get
        {
            if (_options is not { } options || !IsComplete)
                return "";
            var used = Rows.Select(row => row.Selected?.Id).ToHashSet();
            var unused = options.Sources.Where(track => !used.Contains(track.Id)).Select(track => Describe(track, options.Transport)).ToArray();
            return unused.Length == 0 ? "" : string.Format(Strings.String_Joiner_Tracks_Unused, string.Join(Environment.NewLine, unused));
        }
    }

    public bool OmitsOutput => Rows.Any(row => row.Selected is { Id: null });

    internal IReadOnlyList<JoinerTrackPair> Pairs => Rows.Where(row => row.Selected?.Id is not null)
        .Select(row => new JoinerTrackPair(row.OutputId, row.Selected!.Id!.Value)).ToArray();
    internal IReadOnlyList<int> OmittedOutputs => Rows.Where(row => row.Selected is { Id: null }).Select(row => row.OutputId).ToArray();

    internal void Load(JoinerTrackOptions options, string firstSource, string source)
    {
        _options = options;
        FirstSource = firstSource;
        Source = source;
        var omit = new JoinerTrackChoice(null, Strings.String_Joiner_Tracks_Omit);
        // 序号与出错提示一致：视频是输出轨道 1。
        Rows = options.Outputs.Select((output, i) =>
        {
            var choices = options.Sources.Where(track => track.Track.Type == output.Track.Type)
                .Select(track => new JoinerTrackChoice(track.Id, Describe(track, options.Transport))).Append(omit).ToArray();
            return new JoinerTrackRow(output.Id,
                string.Format(Strings.String_Joiner_Tracks_Output, i + 2, Describe(output, options.Transport)), choices, OnSelectionChanged)
            {
                Selected = options.Suggested[i] is { } id ? choices.First(choice => choice.Id == id) : null
            };
        }).ToArray();
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    // 一条轨道只能对应一条输出轨道，改选后清空原来选中它的那一行。
    private void OnSelectionChanged(JoinerTrackRow changed)
    {
        if (changed.Selected?.Id is { } id)
        {
            foreach (var row in Rows)
            {
                if (row != changed && row.Selected?.Id == id)
                    row.Selected = null;
            }
        }
        OnPropertyChanged(nameof(IsComplete));
        OnPropertyChanged(nameof(UnusedText));
        OnPropertyChanged(nameof(OmitsOutput));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    private static string Describe(JoinerTrack track, bool transport)
    {
        var info = track.Track.Type == AVMediaType.AVMEDIA_TYPE_AUDIO && track.Channels > 0
            ? track.Track with { Codec = string.Format(Strings.String_Joiner_AudioChannels, track.Track.Codec, track.Channels) }
            : track.Track;
        return info.Describe(transport ? $"PID 0x{track.Id:X4}" : $"#{track.Id}");
    }

    private bool CanConfirm => _options is not null && IsComplete;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        DialogResult = true;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}

/// <summary>可选的一条轨道；<paramref name="Id"/> 为 null 表示不输出这条轨道。</summary>
public sealed record JoinerTrackChoice(int? Id, string Text);

/// <summary>一条输出轨道及其选择；<see cref="Selected"/> 为 null 表示还没有选择。</summary>
public sealed partial class JoinerTrackRow(int outputId, string outputText, IReadOnlyList<JoinerTrackChoice> choices,
    Action<JoinerTrackRow> selectionChanged) : ObservableObject
{
    internal int OutputId { get; } = outputId;
    public string OutputText { get; } = outputText;
    public IReadOnlyList<JoinerTrackChoice> Choices { get; } = choices;

    [ObservableProperty] private JoinerTrackChoice? _selected;

    partial void OnSelectedChanged(JoinerTrackChoice? value) => selectionChanged(this);
}
