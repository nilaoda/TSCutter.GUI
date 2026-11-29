using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Web;

internal sealed record WebUiLaunchOptions(int Port, string InputDirectory, string OutputDirectory,
    bool AllowLan, bool EnableIpv6, bool Accounts, string ConfigPath, int? MaxWorkers);

internal static class WebUiCommandLine
{
    internal const string LaunchUsage = "Usage: --web-ui <port> <input-directory> <output-directory> [--lan [--ipv6]] [--accounts [--config <path>] [--max-workers <1-16>]]";
    internal const string UserUsage = """
        Usage: --web-user <command> [username] [options]
          add <username> [--input <directory>] [--output <directory>] [--password-stdin]
          list
          password <username> [--password-stdin]
          enable|disable|delete <username>
        All commands accept --config <path>; the default is the desktop remote-editing.json.
        Passwords are prompted without echo. Use --password-stdin to read one line from standard input.
        Account changes take effect in a running --web-ui --accounts service within a few seconds.
        """;

    internal static WebUiLaunchOptions ParseLaunch(string[] args)
    {
        if (args.Length < 4 || args[0] != "--web-ui" ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port != 0 && port is < 1024 or > 65535)
            throw new ArgumentException(LaunchUsage);
        var flags = ParseOptions(args[4..], ["--lan", "--ipv6", "--accounts"], ["--config", "--max-workers"]);
        var accounts = flags.ContainsKey("--accounts");
        int? workers = null;
        if (flags.TryGetValue("--max-workers", out var count))
        {
            if (!int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 16)
                throw new ArgumentException(LaunchUsage);
            workers = number;
        }
        if (flags.ContainsKey("--ipv6") && !flags.ContainsKey("--lan") ||
            !accounts && (workers is not null || flags.ContainsKey("--config")))
            throw new ArgumentException(LaunchUsage);
        return new WebUiLaunchOptions(port, args[2], args[3], flags.ContainsKey("--lan"), flags.ContainsKey("--ipv6"),
            accounts, flags.GetValueOrDefault("--config") ?? WebUiAccountStore.DefaultPath, workers);
    }

    internal static async Task<int> RunUsersAsync(string[] args, TextReader input, TextWriter output, Func<string>? readPassword = null)
    {
        if (args.Length == 2 && args[1] is "--help" or "help")
        {
            await output.WriteLineAsync(UserUsage);
            return 0;
        }
        if (args.Length < 2 || args[0] != "--web-user")
            throw new ArgumentException(UserUsage);
        var command = args[1];
        if (command is not ("add" or "list" or "password" or "enable" or "disable" or "delete") ||
            command != "list" && (args.Length < 3 || !WebUiPassword.ValidUserName(args[2])))
            throw new ArgumentException(UserUsage);
        var flags = ParseOptions(args[(command == "list" ? 2 : 3)..],
            command is "add" or "password" ? ["--password-stdin"] : [],
            command == "add" ? ["--config", "--input", "--output"] : ["--config"]);
        var store = new WebUiAccountStore(flags.GetValueOrDefault("--config") ?? WebUiAccountStore.DefaultPath);
        var current = store.Read();
        if (command == "list")
        {
            await output.WriteLineAsync("USERNAME\tENABLED\tOPEN FOLDER\tSAVE FOLDER");
            foreach (var account in current.Accounts)
                await output.WriteLineAsync($"{account.UserName}\t{account.Enabled}\t{account.InputDirectory ?? current.InputDirectory ?? "(default)"}\t{account.OutputDirectory ?? current.OutputDirectory ?? "(default)"}");
            return 0;
        }
        var name = args[2];
        CheckAccount(current, command, name);
        var open = ResolveDirectory(flags.GetValueOrDefault("--input"));
        var save = ResolveDirectory(flags.GetValueOrDefault("--output"));
        string? hash = null;
        if (command is "add" or "password")
        {
            string password;
            if (flags.ContainsKey("--password-stdin"))
                password = await input.ReadLineAsync() ?? throw new ArgumentException("No password was supplied on standard input.");
            else
            {
                if (readPassword is null)
                    throw new ArgumentException("An interactive terminal is required; use --password-stdin for redirected input.");
                await output.WriteAsync("Password: ");
                password = readPassword();
                await output.WriteAsync("Confirm password: ");
                if (password != readPassword())
                    throw new ArgumentException("The passwords do not match.");
            }
            hash = WebUiPassword.Hash(password);
        }
        store.Update(config =>
        {
            CheckAccount(config, command, name);
            var index = config.Accounts.FindIndex(account => string.Equals(account.UserName, name, StringComparison.OrdinalIgnoreCase));
            if (command == "add")
                config.Accounts.Add(new WebUiAccount { UserName = name, PasswordHash = hash!, InputDirectory = open, OutputDirectory = save });
            else if (command == "delete")
                config.Accounts.RemoveAt(index);
            else
                config.Accounts[index] = command == "password"
                    ? config.Accounts[index] with { PasswordHash = hash! }
                    : config.Accounts[index] with { Enabled = command == "enable" };
        });
        await output.WriteLineAsync($"Account {name}: {command} completed.");
        return 0;
    }

    internal static string ReadPassword()
    {
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return password.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0)
                    password.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (password.Length >= 128)
                    throw new ArgumentException("A password must contain between 8 and 128 characters.");
                password.Append(key.KeyChar);
            }
        }
    }

    private static void CheckAccount(RemoteEditingConfig config, string command, string name)
    {
        var exists = config.Accounts.Any(account => string.Equals(account.UserName, name, StringComparison.OrdinalIgnoreCase));
        if (command == "add" ? exists : !exists)
            throw new ArgumentException(command == "add" ? "The account already exists." : "The account does not exist.");
        if (command == "add" && config.Accounts.Count >= 32)
            throw new ArgumentException("At most 32 accounts are supported.");
    }

    private static string? ResolveDirectory(string? path) => path is null ? null : new MediaWorkspace(path, path).InputDirectory;

    private static Dictionary<string, string?> ParseOptions(string[] args, string[] switches, string[] values)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            string? value = null;
            if (values.Contains(flag))
            {
                if (++index >= args.Length || string.IsNullOrWhiteSpace(args[index]) || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for {flag}.");
                value = args[index];
            }
            else if (!switches.Contains(flag))
                throw new ArgumentException($"Unknown option: {flag}.");
            if (!result.TryAdd(flag, value))
                throw new ArgumentException($"Duplicate option: {flag}.");
        }
        return result;
    }
}
