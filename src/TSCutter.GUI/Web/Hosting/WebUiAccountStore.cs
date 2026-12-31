using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Web;

// 命令行账号修改和工作区偏好保存都先读取最新配置，再只更新各自负责的字段。
internal sealed class WebUiAccountStore(string path)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "TSCutter.GUI", "remote-editing.json");
    internal string PathName { get; } = Path.GetFullPath(path);

    internal RemoteEditingConfig Read()
    {
        if (!File.Exists(PathName))
            return new RemoteEditingConfig();
        // 读取完整快照时允许其他进程替换目录项，避免阻塞账号或偏好的原子保存。
        using var file = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var config = JsonSerializer.Deserialize(file, AppJsonContext.Default.RemoteEditingConfig)
            ?? throw new InvalidDataException("The remote editing configuration is empty.");
        WebUiLoginStore.ValidateAccounts(config.Accounts);
        return config;
    }

    internal void Update(Action<RemoteEditingConfig> update)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        using var fileLock = AcquireLock(PathName + ".lock");
        var config = Read();
        update(config);
        WebUiLoginStore.ValidateAccounts(config.Accounts);
        var temporary = PathName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
                JsonSerializer.Serialize(file, config, AppJsonContext.Default.RemoteEditingConfig);
            File.Move(temporary, PathName, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    internal void SavePreferences(string id, string preferences) => Update(config =>
    {
        var index = config.Accounts.FindIndex(account => account.Id == id);
        if (index >= 0)
            config.Accounts[index] = config.Accounts[index] with { Preferences = preferences };
    });

    private static FileStream AcquireLock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }
}
