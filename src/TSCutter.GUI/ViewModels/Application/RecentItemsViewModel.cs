using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils;
using TSCutter.GUI.Utils.Application;
using TSCutter.GUI.ViewModels.Editing;

namespace TSCutter.GUI.ViewModels.Application;

/// <summary>“文件 → 最近打开”中的一项。</summary>
public sealed class RecentItemRow(RecentItem item, int index, bool exists, long? fileSize)
{
    public RecentItem Item { get; } = item;
    public bool IsMissing { get; } = !exists;
    public string Detail { get; } = exists ? DescribeDetail(item, fileSize) : LocalizationManager.Instance.String_Recent_Missing;
    public string TimeText { get; } = FormatTime(item.LastOpenedUtc);
    // 悬停提示第二行：详情与打开时间，详情为空时不留多余的分隔符。
    public string Summary => string.Join(" · ", new[] { Detail, TimeText }.Where(text => text.Length > 0));
    // 菜单前 9 项带数字访问键；文件名中的下划线需要转义，否则会被当作访问键。
    public string MenuHeader { get; } = (index < 9 ? $"_{index + 1} " : "   ") + DisplayName(item.Path).Replace("_", "__") +
                                        (item.Kind == RecentItemKind.Disc ? $"  ({LocalizationManager.Instance.String_Recent_KindDisc})" : "");
    public string ToolTip => $"{Item.Path}\n{Summary}";

    private static string DisplayName(string path) => Path.GetFileName(path) is { Length: > 0 } name ? name : path;

    private static string DescribeDetail(RecentItem item, long? fileSize) => item.Kind switch
    {
        RecentItemKind.Project when item.ClipCount is { } count =>
            string.Format(LocalizationManager.Instance.String_Recent_ClipCount, count),
        RecentItemKind.Disc when item.DiscTitle is { } title => item.DiscKind == DiscKind.BluRay
            ? $"{LocalizationManager.Instance.String_Disc_KindBluRay} · {title:D5}.mpls"
            : $"{LocalizationManager.Instance.String_Disc_KindDvd} · {string.Format(LocalizationManager.Instance.String_Recent_DiscTitle, title)}",
        RecentItemKind.Video when fileSize is { } size => CommonUtil.FormatFileSize(size),
        _ => string.Empty
    };

    private static string FormatTime(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var today = DateTime.Today;
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today)
            return string.Format(LocalizationManager.Instance.String_Recent_Today, time);
        if (local.Date == today.AddDays(-1))
            return string.Format(LocalizationManager.Instance.String_Recent_Yesterday, time);
        return local.ToString("d", CultureInfo.CurrentCulture);
    }
}

/// <summary>“文件 → 最近打开”：记录打开过的视频、光盘和工程。</summary>
public sealed partial class RecentItemsViewModel : ObservableObject
{
    private readonly IEditorContext context;
    private readonly IConfigurationService configService;
    private int refreshVersion;

    internal RecentItemsViewModel(IEditorContext context, IConfigurationService configService)
    {
        this.context = context;
        this.configService = configService;
    }

    /// <summary>打开选中的一项；此时已确认文件存在。</summary>
    internal Func<RecentItem, Task>? OpenRequested { get; set; }

    public ObservableCollection<RecentItemRow> Items { get; } = [];
    public bool HasItems => Items.Count > 0;
    public string StartShortcutHint => string.Format(LocalizationManager.Instance.String_Recent_StartShortcut,
        OperatingSystem.IsMacOS() ? "⌘O" : "Ctrl+O");

    private bool CanOpen => !context.IsLoadingVideo && !context.IsTransferringClipPoints;

    /// <summary>视频加载状态变化后，更新打开命令。</summary>
    internal void RefreshCommands() => OpenCommand.NotifyCanExecuteChanged();

    /// <summary>
    /// 按配置重新生成列表。检查文件是否存在放在后台线程：离线的网络盘可能要等很久才返回，不能卡住界面。
    /// </summary>
    internal async Task RefreshAsync()
    {
        var version = ++refreshVersion;
        var items = configService.CurrentConfig.RememberRecentItems
            ? configService.CurrentConfig.RecentItems.Select(item => item.Clone()).ToList()
            : [];
        var states = await Task.Run(() => items.Select(Probe).ToList());
        if (version != refreshVersion)
            return;
        Items.Clear();
        for (var index = 0; index < items.Count; index++)
            Items.Add(new RecentItemRow(items[index], index, states[index].Exists, states[index].Size));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(StartShortcutHint));
        ClearCommand.NotifyCanExecuteChanged();
    }

    private static (bool Exists, long? Size) Probe(RecentItem item)
    {
        try
        {
            if (File.Exists(item.Path))
                return (true, new FileInfo(item.Path).Length);
            return (item.Kind == RecentItemKind.Disc && Directory.Exists(item.Path), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (false, null);
        }
    }

    internal void Record(RecentItem item)
    {
        var config = configService.CurrentConfig;
        if (!config.RememberRecentItems)
            return;
        item.LastOpenedUtc = DateTime.UtcNow;
        config.RecentItems = RecentItemList.Record(config.RecentItems, item);
        configService.Save();
        _ = RefreshAsync();
    }

    internal void RecordProject(string projectPath, int clipCount) =>
        Record(new RecentItem { Kind = RecentItemKind.Project, Path = projectPath, ClipCount = clipCount });

    private void Forget(string path)
    {
        var config = configService.CurrentConfig;
        config.RecentItems = RecentItemList.Remove(config.RecentItems, path);
        configService.Save();
        _ = RefreshAsync();
    }

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenAsync(RecentItemRow? row)
    {
        if (row is null || context.IsLoadingVideo)
            return;
        var item = row.Item;
        var exists = await Task.Run(() => Probe(item).Exists);
        if (!exists)
        {
            if (await MainWindowMessages.ConfirmAsync(string.Format(LocalizationManager.Instance.String_Recent_MissingConfirm, item.Path)))
                Forget(item.Path);
            else
                _ = RefreshAsync();
            return;
        }
        if (OpenRequested is { } open)
            await open(item);
    }

    [RelayCommand(CanExecute = nameof(HasItems))]
    private void Clear()
    {
        configService.CurrentConfig.RecentItems = [];
        configService.Save();
        _ = RefreshAsync();
    }
}
