using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media.Imaging;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Utils.Media;

namespace TSCutter.GUI.Services.Editing;

/// <summary>片段编辑的撤销与重做记录，以及恢复时使用的缩略图。</summary>
internal sealed class EditorHistory
{
    private const int MaximumEntries = 100;
    private const int MaximumThumbnails = 4;
    private readonly Stack<EditorStateSnapshot> undo = new();
    private readonly Stack<EditorStateSnapshot> redo = new();
    private Dictionary<ThumbnailKey, Bitmap> thumbnails = new();
    private LinkedList<ThumbnailKey> thumbnailOrder = new();

    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;

    /// <summary>编辑前记录当前状态；重做记录随之失效，超出上限时丢弃最早的记录。</summary>
    public void Record(EditorStateSnapshot state)
    {
        undo.Push(state);
        ReleaseDetachedClips(redo);
        redo.Clear();
        if (undo.Count <= MaximumEntries)
            return;
        var retained = undo.Take(MaximumEntries).ToArray();
        ReleaseDetachedClips(undo.Skip(MaximumEntries));
        undo.Clear();
        for (var index = retained.Length - 1; index >= 0; index--)
            undo.Push(retained[index]);
    }

    /// <summary>取出要撤销到的状态，并把 <paramref name="capture"/> 得到的当前状态记入重做；没有记录时返回 null。</summary>
    public (EditorStateSnapshot Target, EditorStateSnapshot Current)? Undo(Func<EditorStateSnapshot, EditorStateSnapshot> capture) =>
        Move(undo, redo, capture);

    /// <summary>取出要重做到的状态，并把 <paramref name="capture"/> 得到的当前状态记入撤销；没有记录时返回 null。</summary>
    public (EditorStateSnapshot Target, EditorStateSnapshot Current)? Redo(Func<EditorStateSnapshot, EditorStateSnapshot> capture) =>
        Move(redo, undo, capture);

    private static (EditorStateSnapshot, EditorStateSnapshot)? Move(Stack<EditorStateSnapshot> from, Stack<EditorStateSnapshot> to,
        Func<EditorStateSnapshot, EditorStateSnapshot> capture)
    {
        if (!from.TryPop(out var target))
            return null;
        var current = capture(target);
        to.Push(current);
        return (target, current);
    }

    public void Clear()
    {
        ReleaseDetachedClips(undo);
        ReleaseDetachedClips(redo);
        undo.Clear();
        redo.Clear();
        foreach (var thumbnail in thumbnails.Values)
            thumbnail.Dispose();
        thumbnails.Clear();
        thumbnailOrder.Clear();
    }

    /// <summary>取走全部记录并清空，稍后用 <see cref="Resume"/> 原样放回。</summary>
    public Suspended Suspend()
    {
        var suspended = new Suspended(undo.ToArray(), redo.ToArray(), thumbnails, thumbnailOrder);
        undo.Clear();
        redo.Clear();
        thumbnails = new();
        thumbnailOrder = new();
        return suspended;
    }

    /// <summary>放回 <see cref="Suspend"/> 取走的记录，期间新增的记录被丢弃。</summary>
    public void Resume(Suspended suspended)
    {
        Clear();
        foreach (var state in suspended.Undo.Reverse())
            undo.Push(state);
        foreach (var state in suspended.Redo.Reverse())
            redo.Push(state);
        thumbnails = suspended.Thumbnails;
        thumbnailOrder = suspended.ThumbnailOrder;
    }

    /// <summary>保存当前片段的缩略图，撤销时不必重新解码。</summary>
    public void CacheThumbnails(EditorStateSnapshot snapshot, IEnumerable<PickedClip> clips)
    {
        if (snapshot.SelectedClipId is not { } selectedId)
            return;

        var state = snapshot.Clips.FirstOrDefault(clip => clip.ClipId == selectedId);
        var clip = clips.FirstOrDefault(item => item.ClipID == selectedId);
        if (state is null || clip is null)
            return;

        if (state.HasStartThumbnail && clip.StartThumbnail is not null)
            CacheThumbnail(CreateKey(state, isStart: true), clip.StartThumbnail);
        if (state.HasEndThumbnail && clip.EndThumbnail is not null)
            CacheThumbnail(CreateKey(state, isStart: false), clip.EndThumbnail);
    }

    private void CacheThumbnail(ThumbnailKey key, Bitmap source)
    {
        if (thumbnails.ContainsKey(key))
        {
            TouchThumbnail(key);
            return;
        }

        Bitmap copy;
        try
        {
            copy = ImageUtil.CreateThumbnail(source, source.PixelSize.Width, source.PixelSize.Height);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to cache history thumbnail: {exception.Message}");
            return;
        }

        thumbnails.Add(key, copy);
        thumbnailOrder.AddFirst(key);
        while (thumbnailOrder.Count > MaximumThumbnails)
        {
            var evictedKey = thumbnailOrder.Last!.Value;
            thumbnailOrder.RemoveLast();
            if (thumbnails.Remove(evictedKey, out var evictedThumbnail))
                evictedThumbnail.Dispose();
        }
    }

    private void TouchThumbnail(ThumbnailKey key)
    {
        thumbnailOrder.Remove(key);
        thumbnailOrder.AddFirst(key);
    }

    private static ThumbnailKey CreateKey(ClipStateSnapshot state, bool isStart) =>
        isStart
            ? new ThumbnailKey(state.ClipId, true, state.StartTime, state.StartPts, state.StartPosition)
            : new ThumbnailKey(state.ClipId, false, state.EndTime, state.EndPts, state.EndPosition);

    public Bitmap? GetThumbnail(ClipStateSnapshot state, bool isStart)
    {
        var key = CreateKey(state, isStart);
        if (!thumbnails.TryGetValue(key, out var cached))
            return null;

        TouchThumbnail(key);
        try
        {
            return ImageUtil.CreateThumbnail(cached, cached.PixelSize.Width, cached.PixelSize.Height);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Unable to restore history thumbnail: {exception.Message}");
            return null;
        }
    }

    /// <summary>撤销记录被丢弃时，释放其中保留的、已不在列表中的片段。</summary>
    private static void ReleaseDetachedClips(IEnumerable<EditorStateSnapshot> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.DetachedClips is not { } clips)
                continue;
            foreach (var clip in clips)
                clip.Dispose();
            entry.DetachedClips = null;
        }
    }

    internal sealed record Suspended(EditorStateSnapshot[] Undo, EditorStateSnapshot[] Redo,
        Dictionary<ThumbnailKey, Bitmap> Thumbnails, LinkedList<ThumbnailKey> ThumbnailOrder);

    internal readonly record struct ThumbnailKey(
        long ClipId,
        bool IsStart,
        double Time,
        long Pts,
        long Position);
}
