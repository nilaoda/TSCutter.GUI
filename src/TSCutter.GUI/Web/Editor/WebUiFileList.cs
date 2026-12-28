using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Web;

internal enum WebUiFileSortKey
{
    Name, Size, Modified
}

/// <summary>文件列表的排序方式；同一个编辑会话中的各个文件对话框共用，关闭后再打开仍沿用。</summary>
internal sealed class WebUiFileSort
{
    public WebUiFileSortKey Key { get; private set; } = WebUiFileSortKey.Name;
    public ListSortDirection Direction { get; private set; } = ListSortDirection.Ascending;

    /// <summary>再次点击同一列时反向；换列时名称从小到大，大小和日期先显示最大、最新的。</summary>
    public void Toggle(WebUiFileSortKey key)
    {
        var descending = key == Key ? Direction == ListSortDirection.Ascending : key != WebUiFileSortKey.Name;
        Key = key;
        Direction = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
    }
}

/// <summary>文件或文件夹；文件夹不显示大小。读取时已被移走的项目，大小和日期留空。</summary>
internal sealed record WebUiFileEntry(string Name, bool IsDirectory, long? Size, DateTime? Modified)
{
    public static WebUiFileEntry Create(FileSystemInfo item)
    {
        var isDirectory = item.Attributes.HasFlag(FileAttributes.Directory);
        long? size = null;
        DateTime? modified = null;
        try
        {
            size = item is FileInfo file ? file.Length : null;
            modified = item.LastWriteTime;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // 单个文件读取失败不影响列出其余文件。
        }
        return new WebUiFileEntry(item.Name, isDirectory, size, modified);
    }

    public override string ToString() => IsDirectory ? Name + "/" : Name;
}

/// <summary>网页端文件对话框的列表：文件名、大小和修改日期三列，点击表头排序，文件夹始终在前。</summary>
internal sealed class WebUiFileList : DataGrid
{
    private static readonly IComparer FoldersFirst = Compare((left, right) => right.IsDirectory.CompareTo(left.IsDirectory));
    private static readonly IComparer ByName = CompareNames();
    private static readonly IComparer BySize = Compare((left, right) => Nullable.Compare(left.Size, right.Size));
    private static readonly IComparer ByModified = Compare((left, right) => Nullable.Compare(left.Modified, right.Modified));
    // 大小或日期相同时按名称排列。表头箭头按比较器实例识别所属的列，这里须用另一个实例。
    private static readonly IComparer NameTieBreaker = CompareNames();

    private readonly WebUiFileSort _sort;
    private readonly DataGridColumn _size;
    private readonly DataGridColumn _modified;
    private readonly DataGridColumn _modifiedDate;
    private DataGridCollectionView? _view;
    private bool _updating;
    private bool? _compact;

    public WebUiFileList(LocalizationManager strings, WebUiFileSort sort, bool multiple, bool foldersOnly)
    {
        _sort = sort;
        Classes.Add("file-list");
        AutoGenerateColumns = false;
        IsReadOnly = true;
        CanUserReorderColumns = false;
        CanUserResizeColumns = true;
        CanUserSortColumns = true;
        // 模板列没有可复制的文字，不让 Ctrl+C 用空白内容覆盖剪贴板。
        ClipboardCopyMode = DataGridClipboardCopyMode.None;
        GridLinesVisibility = DataGridGridLinesVisibility.None;
        HeadersVisibility = DataGridHeadersVisibility.Column;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        SelectionMode = multiple ? DataGridSelectionMode.Extended : DataGridSelectionMode.Single;
        RowHeight = 26;
        Columns.Add(new DataGridTemplateColumn
        {
            Header = strings.String_WebUi_FileName, CanUserSort = true, CustomSortComparer = ByName, MinWidth = 100,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star), CellTemplate = CreateNameTemplate()
        });
        Columns.Add(_size = new DataGridTemplateColumn
        {
            Header = strings.String_WebUi_FileSize, CanUserSort = true, CustomSortComparer = BySize, IsVisible = !foldersOnly,
            CellTemplate = CreateTextTemplate(
                entry => entry.Size is { } size ? CommonUtil.FormatFileSize(size) : string.Empty)
        });
        // 窄屏只显示日期，完整时间放在提示里；两列共用比较器，切换后排序和箭头不变。
        Columns.Add(_modified = CreateModifiedColumn("yyyy-MM-dd HH:mm", 130));
        Columns.Add(_modifiedDate = CreateModifiedColumn("yyyy-MM-dd", 88));
        SetCompact(false);

        Sorting += (_, args) =>
        {
            args.Handled = true;
            _sort.Toggle(ReferenceEquals(args.Column, _size) ? WebUiFileSortKey.Size
                : ReferenceEquals(args.Column, _modified) || ReferenceEquals(args.Column, _modifiedDate)
                    ? WebUiFileSortKey.Modified : WebUiFileSortKey.Name);
            ApplySort();
        };
        SelectionChanged += (_, _) =>
        {
            if (!_updating && SelectedEntry is { } entry)
                EntrySelected?.Invoke(entry);
        };
        DoubleTapped += (_, args) =>
        {
            // 双击表头、滚动条或空白处不打开文件。
            if (args.Source is Visual source && source.FindAncestorOfType<DataGridRow>(includeSelf: true) is not null)
                Activated?.Invoke(this, args);
        };
        // 表格默认用回车移到下一行；文件列表中回车等同于对话框的确认按钮。
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Enter)
                return;
            args.Handled = true;
            Activated?.Invoke(this, args);
        }, RoutingStrategies.Tunnel);

        DataGridTemplateColumn CreateModifiedColumn(string format, double width) => new()
        {
            Header = strings.String_WebUi_FileModified, CanUserSort = true, CustomSortComparer = ByModified,
            Width = new DataGridLength(width),
            CellTemplate = CreateTextTemplate(
                entry => entry.Modified?.ToString(format, CultureInfo.InvariantCulture) ?? string.Empty,
                entry => entry.Modified?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
        };
    }

    protected override Type StyleKeyOverride => typeof(DataGrid);

    /// <summary>用户选中了一项；载入目录和重新排序时恢复选择不触发。</summary>
    public event Action<WebUiFileEntry>? EntrySelected;

    /// <summary>双击一行或按下回车。</summary>
    public event EventHandler<RoutedEventArgs>? Activated;

    public WebUiFileEntry? SelectedEntry => SelectedItem as WebUiFileEntry;

    /// <summary>切换窄屏布局；布局不变时保留用户调整过的列宽。</summary>
    public void SetCompact(bool compact)
    {
        if (_compact == compact)
            return;
        _compact = compact;
        _size.Width = new DataGridLength(compact ? 76 : 96);
        _modified.IsVisible = !compact;
        _modifiedDate.IsVisible = compact;
    }

    public void ShowEntries(IEnumerable<WebUiFileEntry> entries)
    {
        _updating = true;
        try
        {
            _view = new DataGridCollectionView(entries.ToArray());
            ApplySort();
            ItemsSource = _view;
            // 表格会自动选中第一项；打开目录时不应选中任何文件。
            SelectedItem = null;
        }
        finally
        {
            _updating = false;
        }
    }

    private void ApplySort()
    {
        if (_view is not { } view)
            return;
        var updating = _updating;
        _updating = true;
        try
        {
            var current = SelectedEntry;
            var selected = SelectedItems.OfType<WebUiFileEntry>().ToArray();
            using (view.DeferRefresh())
            {
                view.SortDescriptions.Clear();
                view.SortDescriptions.Add(DataGridSortDescription.FromComparer(FoldersFirst));
                view.SortDescriptions.Add(DataGridSortDescription.FromComparer(_sort.Key switch
                {
                    WebUiFileSortKey.Size => BySize,
                    WebUiFileSortKey.Modified => ByModified,
                    _ => ByName
                }, _sort.Direction));
                view.SortDescriptions.Add(DataGridSortDescription.FromComparer(NameTieBreaker));
            }
            if (!ReferenceEquals(ItemsSource, view))
                return;
            SelectedItem = current;
            if (SelectionMode == DataGridSelectionMode.Extended)
                foreach (var entry in selected)
                    if (!SelectedItems.Contains(entry))
                        SelectedItems.Add(entry);
            if (current is not null)
                ScrollIntoView(current, null);
        }
        finally
        {
            _updating = updating;
        }
    }

    private static IComparer Compare(Comparison<WebUiFileEntry> comparison) => Comparer<WebUiFileEntry>.Create(comparison);

    private static IComparer CompareNames() =>
        Compare((left, right) => NaturalStringComparer.Instance.Compare(left.Name, right.Name));

    private static FuncDataTemplate<WebUiFileEntry> CreateNameTemplate() => new((_, _) =>
    {
        var icon = new Image
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(4, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "theme-icon", "file-entry-icon" }
        };
        var label = CreateText();
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { icon, label }, Background = Brushes.Transparent };
        Grid.SetColumn(label, 1);
        IDisposable? source = null;
        OnEntryChanged(row, entry =>
        {
            // 动态资源随主题及深浅色切换，文件列表与软件其余图标保持一致。
            source?.Dispose();
            source = icon.Bind(Image.SourceProperty, new DynamicResourceExtension(entry.IsDirectory ? "Icon.folder" : "Icon.file"));
            label.Text = entry.Name;
            ToolTip.SetTip(row, entry.Name);
        });
        return row;
    });

    private static FuncDataTemplate<WebUiFileEntry> CreateTextTemplate(
        Func<WebUiFileEntry, string> text, Func<WebUiFileEntry, string?>? tip = null) => new((_, _) =>
    {
        var label = CreateText();
        label.Margin = new Thickness(4, 0, 8, 0);
        OnEntryChanged(label, entry =>
        {
            label.Text = text(entry);
            if (tip is not null)
                ToolTip.SetTip(label, tip(entry));
        });
        return label;
    });

    private static TextBlock CreateText() => new()
    {
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    // 滚动时表格把已有的行换给其他文件使用，内容随行的数据更新。
    private static void OnEntryChanged(Control cell, Action<WebUiFileEntry> update) => cell.DataContextChanged += (_, _) =>
    {
        if (cell.DataContext is WebUiFileEntry entry)
            update(entry);
    };
}
