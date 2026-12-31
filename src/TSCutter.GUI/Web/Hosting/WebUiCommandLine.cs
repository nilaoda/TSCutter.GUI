using System;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TSCutter.GUI.Models.Application;
using TSCutter.GUI.Services.Application;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Web;

internal sealed record WebUiLaunchOptions(int Port, string InputDirectory, string OutputDirectory,
    bool AllowLan, bool EnableIpv6, bool Accounts, string ConfigPath, int? MaxWorkers);

/// <summary>
/// 无头网页端的两组命令：<c>--web-ui</c> 启动服务，<c>--web-user</c> 管理账号和 MCP 访问令牌。
/// 由 System.CommandLine 解析；参数文件展开关闭，同一选项不能重复，取值不能是另一个选项，
/// 帮助和诊断不随系统语言变化，始终是英文。参数有误时抛出 <see cref="ArgumentException"/>，由入口返回退出码 2。
/// </summary>
internal static class WebUiCommandLine
{
    private const string LaunchName = "--web-ui";
    private const string UsersName = "--web-user";
    private static readonly ParserConfiguration Parser = new() { ResponseFileTokenReplacer = null };
    private static readonly string[] ValueOptions = ["--config", "--max-workers", "--input", "--output"];

    /// <summary>解析 <c>--web-ui</c> 的参数（含开头的 <c>--web-ui</c>）。</summary>
    internal static WebUiLaunchOptions ParseLaunch(string[] args)
    {
        var launch = new LaunchCommand();
        var result = Parse(launch.Command, args, LaunchName);
        if (result.Action is HelpAction)
            throw new ArgumentException($"Run TSCutterGUI {LaunchName} --help for usage.");
        var accounts = result.GetValue(launch.Accounts);
        return new WebUiLaunchOptions(result.GetValue(launch.Port), result.GetValue(launch.Input)!, result.GetValue(launch.Output)!,
            result.GetValue(launch.Lan), result.GetValue(launch.Ipv6), accounts,
            result.GetValue(launch.Config) ?? WebUiAccountStore.DefaultPath, result.GetValue(launch.MaxWorkers));
    }

    /// <summary>参数要求显示帮助时写出 <c>--web-ui</c> 的帮助并返回 true。</summary>
    internal static bool WriteLaunchHelp(string[] args, TextWriter output)
    {
        var launch = new LaunchCommand();
        var result = Parse(launch.Command, args, LaunchName, throwOnErrors: false);
        if (result.Action is not HelpAction)
            return false;
        WithInvariantText(() => result.Invoke(new InvocationConfiguration
        {
            Output = output, EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null
        }));
        return true;
    }

    /// <summary>执行 <c>--web-user</c> 命令（含开头的 <c>--web-user</c>）。</summary>
    internal static async Task<int> RunUsersAsync(string[] args, TextReader input, TextWriter output, Func<string>? readPassword = null)
    {
        // help 与 --help 相同。
        if (args is [UsersName, "help", ..])
            args = [UsersName, .. args[2..], "--help"];
        var users = new UsersCommand(input, readPassword);
        var result = Parse(users.Command, args, UsersName);
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            return await result.InvokeAsync(new InvocationConfiguration
            {
                Output = output, EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null
            });
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    private static ParseResult Parse(Command command, string[] args, string name, bool throwOnErrors = true)
    {
        if (args is not [_, ..] || args[0] != name)
            throw new ArgumentException($"Run TSCutterGUI {name} --help for usage.");
        var result = WithInvariantText(() => command.Parse(args[1..], Parser));
        if (!throwOnErrors || result.Action is HelpAction)
            return result;
        var errors = result.Errors.Select(error => error.Message).ToList();
        var tokens = result.Tokens;
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Type != TokenType.Option)
                continue;
            var option = tokens[index].Value;
            if (tokens.Take(index).Any(token => token.Type == TokenType.Option && token.Value == option))
                errors.Add($"Duplicate option: {option}.");
            // 取值为空白，或后面紧跟另一个选项时，视为缺少取值，不把选项当成取值。
            if (ValueOptions.Contains(option) && index + 1 < tokens.Count &&
                (string.IsNullOrWhiteSpace(tokens[index + 1].Value) || tokens[index + 1].Value.StartsWith("--", StringComparison.Ordinal)))
                errors.Add($"Missing value for {option}.");
        }
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(Environment.NewLine, errors.Distinct()) + Environment.NewLine +
                                        $"Run TSCutterGUI {name} --help for usage.");
        return result;
    }

    private static T WithInvariantText<T>(Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            return action();
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    private static Argument<int> PortArgument() => new("port")
    {
        Description = "Port to listen on: 0 assigns one automatically, or 1024-65535.",
        CustomParser = result =>
        {
            if (int.TryParse(result.Tokens.Single().Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
                (port == 0 || port is >= 1024 and <= 65535))
                return port;
            result.AddError("The port must be 0 or between 1024 and 65535.");
            return 0;
        }
    };

    private sealed class LaunchCommand
    {
        internal Argument<int> Port { get; } = PortArgument();
        internal Argument<string> Input { get; } = new("input-directory") { Description = "Existing folder to open media from." };
        internal Argument<string> Output { get; } = new("output-directory") { Description = "Existing folder to save files to." };
        internal Option<bool> Lan { get; } = new("--lan") { Description = "Allow access from the local network over IPv4." };
        internal Option<bool> Ipv6 { get; } = new("--ipv6") { Description = "Also listen on IPv6. Requires --lan." };
        internal Option<bool> Accounts { get; } = new("--accounts") { Description = "Sign in with Web UI accounts instead of a pairing code." };
        internal Option<string> Config { get; } = new("--config")
        {
            Description = "Account configuration file. Requires --accounts. Default: the desktop remote-editing.json.",
            HelpName = "path"
        };
        internal Option<int?> MaxWorkers { get; } = new("--max-workers")
        {
            Description = "Limit of retained editing processes, 1-16. Requires --accounts.",
            HelpName = "count",
            CustomParser = result =>
            {
                if (int.TryParse(result.Tokens.Single().Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 16)
                    return count;
                result.AddError("--max-workers must be between 1 and 16.");
                return null;
            }
        };
        internal Command Command { get; }

        internal LaunchCommand()
        {
            Command = new Command(LaunchName, "Start the Web UI service without a desktop window.")
            {
                Port, Input, Output, Lan, Ipv6, Accounts, Config, MaxWorkers, new HelpOption()
            };
            Command.Validators.Add(result =>
            {
                if (result.GetResult(Ipv6) is not null && result.GetResult(Lan) is null)
                    result.AddError("--ipv6 requires --lan.");
                if (result.GetResult(Accounts) is null && (result.GetResult(Config) is not null || result.GetResult(MaxWorkers) is not null))
                    result.AddError("--config and --max-workers require --accounts.");
            });
        }
    }

    private sealed class UsersCommand
    {
        private readonly Option<string> config = new("--config")
        {
            Description = "Account configuration file. Default: the desktop remote-editing.json.",
            HelpName = "path",
            Recursive = true
        };
        private readonly TextReader input;
        private readonly Func<string>? readPassword;
        internal Command Command { get; }

        internal UsersCommand(TextReader input, Func<string>? readPassword)
        {
            this.input = input;
            this.readPassword = readPassword;
            Command = new Command(UsersName, """
                Manage Web UI accounts and their MCP access tokens.
                Passwords are prompted without echo; account changes take effect in a running --web-ui --accounts service within a few seconds.
                MCP clients send an access token as "Authorization: Bearer <token>" to /mcp on the Web UI address.
                """) { config, new HelpOption() };

            var addInput = new Option<string>("--input") { Description = "Folder to open media from instead of the service default.", HelpName = "directory" };
            var addOutput = new Option<string>("--output") { Description = "Folder to save files to instead of the service default.", HelpName = "directory" };
            var add = AccountCommand("add", "Add an account and set its password.", stdin: true, addInput, addOutput);
            add.SetAction((result, _) => ChangeAccountAsync(result, "add", result.GetValue(addInput), result.GetValue(addOutput)));
            var list = new Command("list", "List the accounts and their folders.");
            list.SetAction((result, _) => ListAsync(result));
            var password = AccountCommand("password", "Set a new password; existing logins of the account are signed out.", stdin: true);
            password.SetAction((result, _) => ChangeAccountAsync(result, "password", null, null));
            Command.Subcommands.Add(add);
            Command.Subcommands.Add(list);
            Command.Subcommands.Add(password);
            foreach (var (name, description) in new[]
                     {
                         ("enable", "Enable the account."),
                         ("disable", "Disable the account; its logins, workspace and MCP calls stop."),
                         ("delete", "Delete the account and stop its workspace.")
                     })
            {
                var command = AccountCommand(name, description, stdin: false);
                command.SetAction((result, _) => ChangeAccountAsync(result, name, null, null));
                Command.Subcommands.Add(command);
            }
            Command.Subcommands.Add(TokenCommand("token-add", "Create an MCP access token; it is shown only once.", named: true));
            Command.Subcommands.Add(TokenCommand("token-list", "List the MCP access tokens of the account.", named: false));
            Command.Subcommands.Add(TokenCommand("token-revoke", "Revoke an MCP access token; calls using it stop.", named: true));
            var state = new Argument<string>("state") { Description = "on or off." };
            state.AcceptOnlyFromAmong("on", "off");
            var selfService = new Command("mcp-self-service",
                "Allow (on) or stop (off) accounts creating and revoking their own MCP tokens in the Web UI. Existing tokens stay valid.") { state };
            selfService.SetAction((result, _) => SetMcpSelfServiceAsync(result, result.GetValue(state) == "on"));
            Command.Subcommands.Add(selfService);
        }

        private async Task<int> SetMcpSelfServiceAsync(ParseResult result, bool allowed)
        {
            Store(result).Update(config => config.McpSelfService = allowed);
            await result.InvocationConfiguration.Output.WriteLineAsync(allowed
                ? "Accounts can create and revoke their own MCP tokens in the Web UI."
                : "Accounts can no longer manage their own MCP tokens; existing tokens stay valid.");
            return 0;
        }

        private static Argument<string> UserName() => Named("username", "The account's username.", WebUiPassword.ValidUserName, "Invalid username");

        private static Argument<string> Named(string name, string description, Func<string?, bool> valid, string error)
        {
            var argument = new Argument<string>(name) { Description = description };
            argument.Validators.Add(result =>
            {
                var value = result.GetValueOrDefault<string>();
                if (!valid(value))
                    result.AddError($"{error}: {value}. Use 1-32 letters, digits, _, - or .");
            });
            return argument;
        }

        private Command AccountCommand(string name, string description, bool stdin, params Option[] options)
        {
            var command = new Command(name, description) { UserName() };
            foreach (var option in options)
                command.Options.Add(option);
            if (stdin)
                command.Options.Add(new Option<bool>("--password-stdin") { Description = "Read one password line from standard input." });
            return command;
        }

        private WebUiAccountStore Store(ParseResult result)
        {
            if (result.GetValue(config) is { } path)
                return new WebUiAccountStore(path);
            MisplacedSettings.MoveToUserFolder(Console.Error);
            return new WebUiAccountStore(WebUiAccountStore.DefaultPath);
        }

        private static string AccountName(ParseResult result) =>
            result.GetValue<string>(result.CommandResult.Command.Arguments.OfType<Argument<string>>().First(argument => argument.Name == "username"))!;

        private async Task<int> ListAsync(ParseResult result)
        {
            var current = Store(result).Read();
            var output = result.InvocationConfiguration.Output;
            await output.WriteLineAsync("USERNAME\tENABLED\tOPEN FOLDER\tSAVE FOLDER");
            foreach (var account in current.Accounts)
                await output.WriteLineAsync($"{account.UserName}\t{account.Enabled}\t{account.InputDirectory ?? current.InputDirectory ?? "(default)"}\t{account.OutputDirectory ?? current.OutputDirectory ?? "(default)"}");
            return 0;
        }

        private async Task<int> ChangeAccountAsync(ParseResult result, string command, string? openFolder, string? saveFolder)
        {
            var store = Store(result);
            var output = result.InvocationConfiguration.Output;
            var name = AccountName(result);
            CheckAccount(store.Read(), command, name);
            var open = ResolveDirectory(openFolder);
            var save = ResolveDirectory(saveFolder);
            string? hash = null;
            if (command is "add" or "password")
            {
                string password;
                if (result.CommandResult.Command.Options.OfType<Option<bool>>().Any(option => option.Name == "--password-stdin" && result.GetValue(option)))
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

        private Command TokenCommand(string name, string description, bool named)
        {
            var command = new Command(name, description) { UserName() };
            var token = named ? Named("token-name", "The token's name, for example the client that uses it.", WebUiMcpTokens.ValidName, "Invalid token name") : null;
            if (token is not null)
                command.Arguments.Add(token);
            command.SetAction((result, _) => RunTokenAsync(result, name, token is null ? null : result.GetValue(token)));
            return command;
        }

        private async Task<int> RunTokenAsync(ParseResult result, string command, string? tokenName)
        {
            var store = Store(result);
            var output = result.InvocationConfiguration.Output;
            var name = AccountName(result);
            CheckAccount(store.Read(), command, name);
            if (command == "token-list")
            {
                var account = store.Read().Accounts.First(item => string.Equals(item.UserName, name, StringComparison.OrdinalIgnoreCase));
                await output.WriteLineAsync("TOKEN\tCREATED");
                foreach (var token in account.McpTokens ?? [])
                    await output.WriteLineAsync($"{token.Name}\t{token.Created.ToLocalTime():yyyy-MM-dd HH:mm}");
                return 0;
            }
            string? secret = null;
            store.Update(config =>
            {
                CheckAccount(config, command, name);
                var index = config.Accounts.FindIndex(account => string.Equals(account.UserName, name, StringComparison.OrdinalIgnoreCase));
                var tokens = config.Accounts[index].McpTokens ?? [];
                var exists = tokens.Any(token => string.Equals(token.Name, tokenName, StringComparison.OrdinalIgnoreCase));
                if (command == "token-add")
                {
                    if (exists)
                        throw new ArgumentException("The token already exists.");
                    if (tokens.Length >= WebUiMcpTokens.MaxPerAccount)
                        throw new ArgumentException($"An account can have at most {WebUiMcpTokens.MaxPerAccount} MCP tokens.");
                    var created = WebUiMcpTokens.Create(tokenName!);
                    secret = created.Secret;
                    config.Accounts[index] = config.Accounts[index] with { McpTokens = [.. tokens, created.Token] };
                }
                else
                {
                    if (!exists)
                        throw new ArgumentException("The token does not exist.");
                    config.Accounts[index] = config.Accounts[index] with
                    {
                        McpTokens = [.. tokens.Where(token => !string.Equals(token.Name, tokenName, StringComparison.OrdinalIgnoreCase))]
                    };
                }
            });
            if (secret is null)
                await output.WriteLineAsync($"MCP token {tokenName} of {name}: revoked.");
            else
            {
                await output.WriteLineAsync($"MCP token {tokenName} of {name}:");
                await output.WriteLineAsync(secret);
                await output.WriteLineAsync("The token is shown only once. MCP clients send it as \"Authorization: Bearer <token>\" to /mcp on the Web UI address.");
            }
            return 0;
        }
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
        var adding = command == "add";
        var exists = config.Accounts.Any(account => string.Equals(account.UserName, name, StringComparison.OrdinalIgnoreCase));
        if (adding ? exists : !exists)
            throw new ArgumentException(adding ? "The account already exists." : "The account does not exist.");
        if (adding && config.Accounts.Count >= 32)
            throw new ArgumentException("At most 32 accounts are supported.");
    }

    private static string? ResolveDirectory(string? path) => path is null ? null : new MediaWorkspace(path, path).InputDirectory;
}
