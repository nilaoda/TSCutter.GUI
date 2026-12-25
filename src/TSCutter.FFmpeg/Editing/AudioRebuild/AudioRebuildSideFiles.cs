using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TSCutter.FFmpeg.Editing.AudioRebuild;

/// <summary>一次导出的独立 FLAC 文件，按最终媒体路径命名并在导出完成后发布。</summary>
internal sealed class AudioRebuildSideFiles(string outputPath, bool hostTracksOwnership = false,
    Func<string>? temporaryDirectory = null)
{
    private readonly Queue<(string Temporary, string Final, OutputFileOwnership? Ownership, IDisposable? Record)> _pending = [];
    private readonly List<OutputFileOwnership?> _publishedOwnership = [];
    private readonly List<string> _published = [];

    public string OutputPath { get; } = outputPath;

    /// <summary>不写出独立文件：重新生成同一剪辑来查找轨道参数时使用，其余输出不变。</summary>
    public bool Discards { get; init; }

    public string CreateTemporary(string final, string sourcePath)
    {
        var access = MediaFileAccessHost.Current;
        access.BeginMediaOutput(final, [sourcePath]);
        var directory = temporaryDirectory?.Invoke() ?? Path.GetDirectoryName(final)!;
        var temporary = Path.Combine(directory, $".tscutter-{Guid.NewGuid():N}.flac.tmp");
        using var reserved = access.OpenOutput(temporary, FileMode.CreateNew);
        var ownership = hostTracksOwnership ? null : OutputFileOwnership.Capture(temporary, reserved.SafeFileHandle);
        _pending.Enqueue((temporary, final, ownership, TemporaryOutputLog.Record(temporary)));
        return temporary;
    }

    public IReadOnlyList<string> Publish(CancellationToken token = default)
    {
        while (_pending.TryPeek(out var file))
        {
            token.ThrowIfCancellationRequested();
            MediaFileAccessHost.Current.PublishOutput(file.Temporary, file.Final, overwrite: false);
            _pending.Dequeue();
            file.Record?.Dispose();
            _published.Add(file.Final);
            _publishedOwnership.Add(file.Ownership);
        }
        if (!hostTracksOwnership)
        {
            foreach (var ownership in _publishedOwnership)
                ownership?.Dispose();
            _publishedOwnership.Clear();
        }
        return _published;
    }

    public void Discard()
    {
        while (_pending.TryDequeue(out var file))
        {
            Discard(file.Temporary, file.Ownership);
            file.Record?.Dispose();
        }
        for (var index = 0; index < _publishedOwnership.Count; index++)
            Discard(_published[index], _publishedOwnership[index]);
        _publishedOwnership.Clear();
        _published.Clear();
    }

    private static void Discard(string path, OutputFileOwnership? ownership)
    {
        if (ownership is null)
        {
            AudioRebuildExport.TryDeleteOutput(path);
            return;
        }
        using (ownership)
        {
            if (!ownership.TryDelete(path))
                Console.Error.WriteLine($"Output retained because its identity changed or safe removal is unavailable: {path}");
        }
    }
}
