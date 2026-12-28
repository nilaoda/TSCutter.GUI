using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TSCutter.GUI.Models.Editing;
using TSCutter.GUI.Models.Preview;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Media;
using TSCutter.GUI.ViewModels.Preview;

namespace TSCutter.GUI.Controls;

/// <summary>随容器宽度显示关键帧，保持图片比例，并标出指针所在的 GOP。</summary>
public sealed class KeyFrameStripControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<KeyFrameStripItem>?> ItemsProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IReadOnlyList<KeyFrameStripItem>?>(nameof(Items));
    public static readonly StyledProperty<IBrush?> TextBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(TextBrush));
    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(AccentBrush));
    public static readonly StyledProperty<IBrush?> BorderBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(BorderBrush));
    public static readonly StyledProperty<IReadOnlyList<KeyFrameRetentionRange>?> RangesProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IReadOnlyList<KeyFrameRetentionRange>?>(nameof(Ranges));
    public static readonly StyledProperty<IBrush?> ClipBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(ClipBrush));
    /// <summary>删除模式下要删除的画面所用的颜色。</summary>
    public static readonly StyledProperty<IBrush?> RemovedBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(RemovedBrush));
    /// <summary>滚轮每格移动的格数。</summary>
    public static readonly StyledProperty<int> WheelStepProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, int>(nameof(WheelStep), 1);
    /// <summary>按住 Shift 滚动时每格移动的格数。</summary>
    public static readonly StyledProperty<int> ShiftWheelStepProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, int>(nameof(ShiftWheelStep), 10);
    /// <summary>反转滚轮方向：默认向下滚前进。</summary>
    public static readonly StyledProperty<bool> ReverseWheelProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, bool>(nameof(ReverseWheel));
    /// <summary>缩略图大小：决定条的高度、每格尺寸与可见数量。</summary>
    public static readonly StyledProperty<KeyFrameStripThumbnailSize> ThumbnailSizeProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, KeyFrameStripThumbnailSize>(nameof(ThumbnailSize),
            KeyFrameStripThumbnailSize.Medium);

    /// <summary>行数：大于 1 时按阅读顺序分行排列，当前画面所在的一行居中。</summary>
    public static readonly StyledProperty<int> RowsProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, int>(nameof(Rows), 1);

    /// <summary>缩略图下方的音频波形；为 null 或 <see cref="ShowWaveform"/> 为 false 时不显示波形条。</summary>
    public static readonly StyledProperty<StripWaveformViewModel?> WaveformProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, StripWaveformViewModel?>(nameof(Waveform));
    public static readonly StyledProperty<bool> ShowWaveformProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, bool>(nameof(ShowWaveform));
    /// <summary>波形数据的版本，读到新数据时变化以触发重绘。</summary>
    public static readonly StyledProperty<int> WaveformVersionProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, int>(nameof(WaveformVersion));
    public static readonly StyledProperty<IBrush?> WaveformBrushProperty =
        AvaloniaProperty.Register<KeyFrameStripControl, IBrush?>(nameof(WaveformBrush));

    public IReadOnlyList<KeyFrameStripItem>? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public StripWaveformViewModel? Waveform { get => GetValue(WaveformProperty); set => SetValue(WaveformProperty, value); }
    public bool ShowWaveform { get => GetValue(ShowWaveformProperty); set => SetValue(ShowWaveformProperty, value); }
    public int WaveformVersion { get => GetValue(WaveformVersionProperty); set => SetValue(WaveformVersionProperty, value); }
    public IBrush? WaveformBrush { get => GetValue(WaveformBrushProperty); set => SetValue(WaveformBrushProperty, value); }
    public IBrush? TextBrush { get => GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public IBrush? AccentBrush { get => GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public IBrush? BorderBrush { get => GetValue(BorderBrushProperty); set => SetValue(BorderBrushProperty, value); }
    public IReadOnlyList<KeyFrameRetentionRange>? Ranges { get => GetValue(RangesProperty); set => SetValue(RangesProperty, value); }
    public IBrush? ClipBrush { get => GetValue(ClipBrushProperty); set => SetValue(ClipBrushProperty, value); }
    public IBrush? RemovedBrush { get => GetValue(RemovedBrushProperty); set => SetValue(RemovedBrushProperty, value); }
    public int WheelStep { get => GetValue(WheelStepProperty); set => SetValue(WheelStepProperty, value); }
    public int ShiftWheelStep { get => GetValue(ShiftWheelStepProperty); set => SetValue(ShiftWheelStepProperty, value); }
    public bool ReverseWheel { get => GetValue(ReverseWheelProperty); set => SetValue(ReverseWheelProperty, value); }
    public KeyFrameStripThumbnailSize ThumbnailSize { get => GetValue(ThumbnailSizeProperty); set => SetValue(ThumbnailSizeProperty, value); }
    public int Rows { get => GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    internal KeyFrameStripLayout Layout { get; private set; } = KeyFrameStripLayout.Medium;
    public event EventHandler<KeyFrameStripItem>? SeekRequested;
    /// <summary>滚轮滚动的格数：正数前进，负数后退；已按每格步长与方向设置换算。</summary>
    public event EventHandler<int>? WheelStepRequested;
    /// <summary>普通滚轮导航的最小事件间隔。</summary>
    internal const ulong WheelIntervalMs = 16;
    private const ulong PreciseWheelIdleMs = 250;
    private ulong? lastWheelStep;
    private ulong? lastPreciseWheelEvent;
    private double preciseWheelLastAmount;
    private double preciseWheelPeak;
    private double preciseWheelTrough;
    private int preciseWheelReboundEvents;
    private (IPointer Pointer, long Pts)? pendingExpandedClick;
    private static readonly IBrush TypeBadgeBrush = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)).ToImmutable();

    // 波形条：缩略图区域不变，加在下方；上留 2px 间距、条高 18px，与节目带一致。
    private const double WaveformGap = 2;
    private const double WaveformLaneHeight = 18;
    internal const double WaveformHeight = WaveformGap + WaveformLaneHeight;
    // 固定显示 -60～0 dBFS，切换模式或移动窗口时，同样的音量保持相同高度。
    private const double WaveformRangeDb = 60;
    // 每两像素画一根峰值柱，不横向平滑，保留短促声音与静音的边界。
    private const int WaveformPointSpacing = 2;

    static KeyFrameStripControl() => AffectsRender<KeyFrameStripControl>(ItemsProperty, RowsProperty,
        TextBrushProperty, AccentBrushProperty, BorderBrushProperty, RangesProperty, ClipBrushProperty, RemovedBrushProperty,
        WaveformVersionProperty, WaveformBrushProperty);

    public KeyFrameStripControl()
    {
        Height = Layout.Height;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    // 分行显示时不画波形，各行之间直接相接。
    private bool HasWaveform => ShowWaveform && Waveform is not null && RowCount == 1;

    private int RowCount => Math.Max(1, Rows);

    /// <summary>一行能放下的画面数。</summary>
    internal int VisibleCapacity => Math.Clamp((int)((Bounds.Width - 8) / Layout.Pitch),
        1, KeyFrameStripViewModel.MaximumRowCount);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThumbnailSizeProperty)
            // 可见数量立即按新尺寸计算（宽度不变）；各档高度不同，改变高度即触发重新布局与绘制。
            Layout = KeyFrameStripLayout.For(ThumbnailSize);
        else if (change.Property != ShowWaveformProperty && change.Property != WaveformProperty && change.Property != RowsProperty)
            return;
        Height = Layout.Height * RowCount + (HasWaveform ? WaveformHeight : 0);
    }

    internal IReadOnlyList<(KeyFrameStripItem Item, Rect Bounds)> GetTiles()
    {
        if (Items is not { Count: > 0 } frames || Bounds.Width < 24)
            return [];
        var perRow = Math.Min(frames.Count, VisibleCapacity);
        var count = Math.Min(frames.Count, perRow * RowCount);
        var current = frames.Select((item, index) => (item, index)).FirstOrDefault(pair => pair.item.IsCurrent).index;
        // 与导航条视图模型一致，当前画面左侧放 (count - 1) / 2 张；分行时它落在中间一行的同一位置。
        var start = Math.Clamp(current - (count - 1) / 2, 0, frames.Count - count);
        var width = Math.Min(Layout.MaxTileWidth, (Bounds.Width - 8) / perRow);
        var left = (Bounds.Width - perRow * width) / 2;
        var height = Layout.TileHeight;
        return Enumerable.Range(start, count).Select((index, offset) =>
            (frames[index], new Rect(left + offset % perRow * width + 2, offset / perRow * Layout.Height + 3,
                width - 4, height))).ToArray();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        // 透明背景让缩略图和波形的空白部分也能接收点击。
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var tiles = GetTiles();
        foreach (var (item, bounds) in tiles)
        {
            var imageArea = new Rect(bounds.X + 3, bounds.Y + 3, bounds.Width - 6, bounds.Height - 24);
            var badgeArea = imageArea;
            if (item.Bitmap is { } bitmap)
            {
                var size = bitmap.Size;
                var scale = Math.Min(imageArea.Width / size.Width, imageArea.Height / size.Height);
                var destination = new Rect(imageArea.Center.X - size.Width * scale / 2,
                    imageArea.Center.Y - size.Height * scale / 2, size.Width * scale, size.Height * scale);
                context.DrawImage(bitmap, new Rect(size), destination);
                badgeArea = destination;
            }
            if (!item.IsPlaceholder && item.KeyFrameType is { Length: > 0 } frameType)
            {
                var label = new FormattedText(frameType, CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Inter"), 9, Brushes.White);
                var badge = new Rect(badgeArea.Right - label.Width - 8, badgeArea.Top,
                    label.Width + 8, label.Height + 2);
                if (badge.Left >= badgeArea.Left && badge.Bottom <= badgeArea.Bottom)
                {
                    context.DrawRectangle(TypeBadgeBrush, null, badge, 2, 2);
                    context.DrawText(label, new Point(badge.X + 4, badge.Y + 1));
                }
            }
            var retentionBrush = GetRetentionBrush(item, out var retained);
            if (retained && retentionBrush is not null)
            {
                using var opacity = context.PushOpacity(0.16);
                context.FillRectangle(retentionBrush,
                    new Rect(bounds.X - 2, imageArea.Bottom + 2, bounds.Width + 4,
                        bounds.Y - 3 + Layout.Height - imageArea.Bottom - 2));
            }
            using (context.PushOpacity(item.IsCurrent ? 1 : 0.28))
                context.DrawRectangle(null, new Pen(item.IsCurrent ? AccentBrush ?? Brushes.DodgerBlue
                    : BorderBrush ?? Brushes.Gray, item.IsCurrent ? 2 : 1), bounds);
            var text = new FormattedText(item.IsPlaceholder ? "…" : TimecodeDisplay.Format(item.Timestamp.TotalSeconds),
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Inter"), 11,
                TextBrush ?? Brushes.Gray);
            context.DrawText(text, new Point(bounds.Center.X - text.Width / 2, bounds.Bottom - 19));
        }
        foreach (var (bounds, isStart, brush) in GetBoundaryMarkers(tiles))
        {
            var pen = new Pen(brush, 2);
            var x = isStart ? bounds.Left : bounds.Right;
            context.DrawLine(pen, new Point(x, bounds.Top), new Point(x, bounds.Bottom));
            context.DrawLine(pen, bounds.TopLeft, bounds.TopRight);
            context.DrawLine(pen, bounds.BottomLeft, bounds.BottomRight);
        }
        if (HasWaveform)
            RenderWaveform(context, tiles);
    }

    /// <summary>每张缩略图下方的时间段，与波形读取的范围一致。占位格没有时间段。</summary>
    internal List<(Rect Lane, double Start, double End)> GetWaveformSpans(
        IReadOnlyList<(KeyFrameStripItem Item, Rect Bounds)> tiles)
    {
        if (tiles.Count == 0 || Items is not { } frames)
            return [];
        var first = 0;
        while (first < frames.Count && !ReferenceEquals(frames[first], tiles[0].Item))
            first++;
        var top = Layout.Height + WaveformGap;
        var spans = new List<(Rect Lane, double Start, double End)>(tiles.Count * 2);
        for (var offset = 0; offset < tiles.Count; offset++)
        {
            var index = first + offset;
            var bounds = tiles[offset].Bounds;
            if (index >= frames.Count || StripWaveformViewModel.GetSpan(frames, index) is not { } span)
                continue;
            // 左右半格分别映射到画面时间，GOP 不等长时也与缩略图中心对齐。
            var time = frames[index].Timestamp.TotalSeconds;
            var halfWidth = (bounds.Width + 4) / 2;
            if (span.Start < time)
                spans.Add((new Rect(bounds.X - 2, top, halfWidth, WaveformLaneHeight), span.Start, time));
            if (span.End > time)
                spans.Add((new Rect(bounds.Center.X, top, halfWidth, WaveformLaneHeight), time, span.End));
        }
        return spans;
    }

    private void RenderWaveform(DrawingContext context, IReadOnlyList<(KeyFrameStripItem Item, Rect Bounds)> tiles)
    {
        var waveform = Waveform!;
        var spans = GetWaveformSpans(tiles);
        if (spans.Count == 0)
            return;
        var brush = WaveformBrush ?? TextBrush ?? Brushes.Gray;
        var top = spans[0].Lane.Top;
        var bottom = spans[0].Lane.Bottom - 0.5;
        var height = WaveformLaneHeight - 1;
        foreach (var (item, bounds) in tiles)
        {
            if (item.IsPlaceholder || item.Timestamp != TimeSpan.Zero)
                continue;
            // 第零帧中心以前不属于可见时间轴，用淡斜纹与静音、尚未加载的区域区分。
            var outside = new Rect(bounds.X - 2, top, (bounds.Width + 4) / 2, WaveformLaneHeight);
            using (context.PushOpacity(0.05))
                context.FillRectangle(brush, outside);
            using (context.PushClip(outside))
            using (context.PushOpacity(0.18))
            {
                var hatchPen = new Pen(brush, 1);
                for (var x = outside.Left - WaveformLaneHeight; x < outside.Right; x += 6)
                    context.DrawLine(hatchPen, new Point(x, outside.Bottom),
                        new Point(x + WaveformLaneHeight, outside.Top));
            }
            context.DrawLine(new Pen(brush, 1), new Point(bounds.Center.X, top),
                new Point(bounds.Center.X, spans[0].Lane.Bottom));
            break;
        }
        var peaks = new StreamGeometry();
        using (var path = peaks.Open())
        {
            foreach (var (lane, start, end) in spans)
            {
                var count = Math.Max(1, (int)Math.Ceiling(lane.Width / WaveformPointSpacing));
                var width = lane.Width / count;
                var step = (end - start) / count;
                double? baselineStart = null;
                for (var index = 0; index < count; index++)
                {
                    var left = lane.Left + index * width;
                    var time = start + index * step;
                    if (!waveform.TryGetPeak(time, time + step, out var peak))
                    {
                        // 底线只画已加载的时间；静音仍有底线，未加载处留空。
                        if (baselineStart is { } from)
                        {
                            path.BeginFigure(new Point(from, bottom), false);
                            path.LineTo(new Point(left, bottom));
                            path.EndFigure(false);
                            baselineStart = null;
                        }
                        continue;
                    }
                    baselineStart ??= left;
                    var level = peak <= 0 ? 0 : Math.Clamp(1 + 20 * Math.Log10(peak) / WaveformRangeDb, 0, 1);
                    if (level <= 0)
                        continue;
                    var x = left + width / 2;
                    path.BeginFigure(new Point(x, bottom), false);
                    path.LineTo(new Point(x, bottom - level * height));
                    path.EndFigure(false);
                }
                if (baselineStart is { } remaining)
                {
                    path.BeginFigure(new Point(remaining, bottom), false);
                    path.LineTo(new Point(lane.Right, bottom));
                    path.EndFigure(false);
                }
            }
        }
        context.DrawGeometry(null, new Pen(brush, 1), peaks);
        foreach (var (item, bounds) in tiles)
        {
            if (!item.IsCurrent)
                continue;
            var x = bounds.Center.X;
            context.DrawLine(new Pen(AccentBrush ?? Brushes.DodgerBlue, 1),
                new Point(x, top), new Point(x, spans[0].Lane.Bottom));
            break;
        }
    }

    internal IReadOnlyList<(Rect Bounds, bool IsStart, IBrush Brush)> GetBoundaryMarkers(
        IReadOnlyList<(KeyFrameStripItem Item, Rect Bounds)> tiles)
    {
        var markers = new List<(Rect Bounds, bool IsStart, IBrush Brush)>();
        foreach (var range in (Ranges ?? []).OrderBy(range => range.IsActive))
        {
            if (range.End < range.Start)
                continue;
            var brush = RangeBrush(range);
            foreach (var (item, bounds) in tiles)
            {
                if (MatchesBoundary(item, range.StartPts, range.Start))
                    markers.Add((new Rect(bounds.Left + 4, bounds.Bottom - 18, 4, 15), true, brush));
                if (!MatchesBoundary(item, range.EndPts, range.End))
                    continue;
                // 删除范围的终点是恢复播放的画面，本身保留：收口画在它左侧与前一帧之间 4px 的缝隙里。
                var x = range.Removed ? bounds.Left - 4 : bounds.Right - 8;
                markers.Add((new Rect(x, bounds.Bottom - 18, 4, 15), false, brush));
            }
        }
        return markers;
    }

    private static bool MatchesBoundary(KeyFrameStripItem item, long? pts, double time) =>
        !item.IsPlaceholder && (pts is { } exact ? item.Pts == exact : item.Timestamp.TotalSeconds == time);

    internal IBrush? GetRetentionBrush(KeyFrameStripItem item) => GetRetentionBrush(item, out _);

    private IBrush? GetRetentionBrush(KeyFrameStripItem item, out bool retained)
    {
        retained = false;
        if (item.IsPlaceholder)
            return null;
        KeyFrameRetentionRange? matching = null;
        foreach (var range in Ranges ?? [])
        {
            if (range.Contains(item.Pts, item.Timestamp.TotalSeconds) &&
                (matching is null || range.IsActive || !matching.Value.IsActive))
                matching = range;
        }
        if (matching is not { } clip)
            return BorderBrush ?? Brushes.Gray;
        retained = true;
        return RangeBrush(clip);
    }

    // 删除范围统一用删除颜色，不随片段标注颜色变化，避免与保留片段混淆。
    private IBrush RangeBrush(KeyFrameRetentionRange range) => range.Removed ? RemovedBrush ?? Brushes.Red
        : string.IsNullOrEmpty(range.Color) ? ClipBrush ?? Brushes.Green : ClipLabelBrushes.Brush(range.Color);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEffectivelyEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var position = e.GetPosition(this);
        foreach (var (item, bounds) in GetTiles())
        {
            // 波形占满每格宽度，点击时定位到上方对应的缩略图。
            var waveformBounds = new Rect(bounds.X - 2, Layout.Height + WaveformGap,
                bounds.Width + 4, WaveformLaneHeight);
            if (item.IsPlaceholder || !(bounds.Contains(position) || HasWaveform && waveformBounds.Contains(position)))
                continue;
            e.Handled = true;
            if (RowCount > 1)
            {
                // 展开层在定位时会关闭，先让它接收完整的按下和释放，避免主窗口的下一次点击被吃掉。
                e.Pointer.Capture(this);
                pendingExpandedClick = (e.Pointer, item.Pts);
            }
            else
                SeekRequested?.Invoke(this, item);
            break;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (pendingExpandedClick is not { } click || click.Pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
            return;

        pendingExpandedClick = null;
        e.Handled = true;
        var position = e.GetPosition(this);
        e.Pointer.Capture(null);
        // 按住期间可能滚动了导航条，只有在同一画面上松开才定位。
        foreach (var (item, bounds) in GetTiles())
        {
            if (!item.IsPlaceholder && item.Pts == click.Pts && bounds.Contains(position))
            {
                SeekRequested?.Invoke(this, item);
                break;
            }
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (pendingExpandedClick?.Pointer == e.Pointer)
            pendingExpandedClick = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled |= ApplyWheel(e);
    }

    internal bool ApplyWheel(PointerWheelEventArgs e)
    {
        var input = WheelInput.Read(this, e.Timestamp);
        // 远程输入按浏览器原始间隔分组，避免网络或宿主排队压缩间隔；本地输入使用单调时钟。
        return ApplyWheel(e.Delta, e.KeyModifiers, input.Timestamp ?? (ulong)Environment.TickCount64,
            input.Precise, input.Phase, input.Momentum,
            windowsWheel: OperatingSystem.IsWindows() && WheelInput.RemoteInput is null);
    }

    /// <summary>
    /// 普通滚轮每个有效事件移动一个配置步长；精细滚动每次连续手势只移动一次。
    /// 导航条、预览画面、时间轴和解码遮罩共用手势状态与步长、方向设置。
    /// </summary>
    internal bool ApplyWheel(Vector delta, KeyModifiers modifiers, ulong timestamp, bool precise = false,
        ulong phase = 0, bool momentum = false, bool windowsWheel = false)
    {
        var shift = modifiers.HasFlag(KeyModifiers.Shift);
        // macOS 按住 Shift 滚动时系统把纵向滚动换成横向，增量落在 X 上。
        var amount = delta.Y != 0 ? delta.Y : shift ? delta.X : 0;
        if (!IsEffectivelyEnabled)
            return false;
        if (precise && momentum)
            return true;
        // NSEventPhaseBegan (1) 开始新的手指滑动，即使前一次惯性尚未结束也能再次定位。
        if (precise && (phase & 1) != 0)
            lastPreciseWheelEvent = null;
        if (amount == 0)
            return false;
        var previousEvent = lastPreciseWheelEvent ?? (windowsWheel ? lastWheelStep : null);
        var recent = previousEvent is { } lastEvent && timestamp >= lastEvent && timestamp - lastEvent < PreciseWheelIdleMs;
        if (windowsWheel && !precise)
        {
            // Windows 每刻度为 120，Avalonia 换算后的整数仍按普通滚轮处理；小数表示高精度滚动。
            // 远程输入已换算过单位，须使用其显式标记，不能再次按 Windows 原始单位推断。
            precise = amount != Math.Truncate(amount) || lastPreciseWheelEvent.HasValue && recent;
        }
        if (precise)
        {
            var magnitude = Math.Abs(amount);
            var restart = false;
            // 浏览器没有原生手势阶段，与 Windows 高精度输入共用重新滑动、换向的判定。
            if (phase == 0 && recent && lastPreciseWheelEvent.HasValue)
            {
                restart = amount * preciseWheelLastAmount < 0;
                // 惯性降至峰值四分之一后，连续两条事件回升到谷值四倍，视为再次滑动。
                // 单条合并消息的尖峰不重启，避免惯性尾部偶发抖动导致重复定位。
                if (!restart && preciseWheelTrough <= preciseWheelPeak / 4 && magnitude >= preciseWheelTrough * 4)
                {
                    preciseWheelReboundEvents++;
                    restart = preciseWheelReboundEvents >= 2;
                }
                else if (!restart)
                {
                    preciseWheelReboundEvents = 0;
                    if (magnitude > preciseWheelPeak)
                        preciseWheelPeak = preciseWheelTrough = magnitude;
                    else
                        preciseWheelTrough = Math.Min(preciseWheelTrough, magnitude);
                }
            }
            if (phase != 0 || !recent || !lastPreciseWheelEvent.HasValue || restart)
            {
                preciseWheelPeak = preciseWheelTrough = magnitude;
                preciseWheelReboundEvents = 0;
            }
            preciseWheelLastAmount = amount;
            if (restart)
                lastPreciseWheelEvent = null;
            // Windows 手势可能先发整数再发小数；首步已移动时，后续事件归入同一次手势。
            else if (recent)
                lastPreciseWheelEvent = previousEvent;
            var previous = lastPreciseWheelEvent;
            lastPreciseWheelEvent = timestamp;
            // 无原生手势标记时按空闲间隔分组，同一次连续滑动不再触发定位。
            // 每个事件都延后手势结束时间，长滑也不会周期性地重复跳转。
            if (previous is { } last && (phase != 0 || timestamp >= last && timestamp - last < PreciseWheelIdleMs))
                return true;
        }
        else
        {
            lastPreciseWheelEvent = null;
            if (lastWheelStep is { } last && timestamp >= last && timestamp - last < WheelIntervalMs)
                return true;
        }
        lastWheelStep = timestamp;
        // 向上滚 Delta.Y 为正（后退），向下滚为负（前进）。
        var direction = amount < 0 ? 1 : -1;
        if (ReverseWheel)
            direction = -direction;
        var step = Math.Max(1, shift ? ShiftWheelStep : WheelStep);
        WheelStepRequested?.Invoke(this, direction * step);
        return true;
    }
}
