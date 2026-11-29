using System.Reflection;
using System.Text;
using TunHotspot.Cli.Commands;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Parsing;

public sealed class CommandDispatcher
{
    private readonly Dictionary<string, ICliCommand> _commands;
    private readonly IReadOnlyList<ICliCommand> _orderedCommands;
    private readonly IOutputRenderer _renderer;
    private readonly string _version;

    public CommandDispatcher(IEnumerable<ICliCommand> commands, IOutputRenderer renderer, string? version = null)
    {
        if (commands is null)
        {
            throw new ArgumentNullException(nameof(commands));
        }

        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _orderedCommands = commands.ToList();
        _commands = new Dictionary<string, ICliCommand>(StringComparer.OrdinalIgnoreCase);

        foreach (var cmd in _orderedCommands)
        {
            _commands[cmd.Name] = cmd;
        }

        _version = version
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
            ?? "1.0.0";
    }

    public async Task<ExitCode> DispatchAsync(
        IReadOnlyList<string> rawArgs,
        CancellationToken cancellationToken = default)
    {
        var jsonMode = CliArguments.ContainsJsonFlag(rawArgs);
        var fallbackCommandName = CliArguments.PeekCommandName(rawArgs) ?? "cli";

        try
        {
            var args = CliArguments.Parse(rawArgs);

            if (args.Version && args.CommandName is null)
            {
                _renderer.WriteSuccess(
                    "version",
                    new VersionPayload("tunhotspot", _version),
                    args.Json,
                    static (w, payload) => w.WriteLine($"{payload.Name} {payload.Version}"));
                return ExitCode.Success;
            }

            if (args.CommandName is null)
            {
                var helpText = BuildGlobalHelpText();
                _renderer.WriteSuccess(
                    "help",
                    new HelpPayload("tunhotspot", _version, helpText),
                    args.Json,
                    static (w, payload) => w.Write(payload.Usage));
                return ExitCode.Success;
            }

            if (!_commands.TryGetValue(args.CommandName, out var command))
            {
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Unknown command '{args.CommandName}'.",
                    ExitCode.GeneralError,
                    $"Available commands: {string.Join(", ", _orderedCommands.Select(c => c.Name))}. Run 'tunhotspot --help' for usage.");
            }

            if (args.Help)
            {
                var cmdHelp = command.GetHelpText();
                _renderer.WriteSuccess(
                    command.Name,
                    new HelpPayload(command.Name, _version, cmdHelp),
                    args.Json,
                    static (w, payload) => w.Write(payload.Usage));
                return ExitCode.Success;
            }

            if (args.Version)
            {
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Option '--version' cannot be combined with subcommand '{command.Name}'.",
                    ExitCode.GeneralError,
                    "Run 'tunhotspot --version' without a subcommand.");
            }

            return await command.ExecuteAsync(args, _renderer, cancellationToken).ConfigureAwait(false);
        }
        catch (TunHotspotException ex)
        {
            _renderer.WriteError(fallbackCommandName, ex.ErrorCode, ex.Message, ex.Hint, jsonMode);
            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            _renderer.WriteError(
                fallbackCommandName,
                ErrorCodes.UnknownError,
                "Operation was canceled.",
                null,
                jsonMode);
            return ExitCode.GeneralError;
        }
        catch (Exception ex)
        {
            _renderer.WriteError(
                fallbackCommandName,
                ErrorCodes.UnknownError,
                $"Unexpected error: {ex.Message}",
                "Run 'tunhotspot diagnose' to inspect environment state.",
                jsonMode);
            return ExitCode.GeneralError;
        }
    }

    private string BuildGlobalHelpText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"tunhotspot {_version} - Bind Windows Mobile Hotspot directly to a VPN/TUN adapter");
        sb.AppendLine();
        sb.AppendLine("Usage:");
        sb.AppendLine("  tunhotspot <command> [options]");
        sb.AppendLine();
        sb.AppendLine("Commands:");
        foreach (var cmd in _orderedCommands)
        {
            sb.AppendLine($"  {cmd.Name,-12} {cmd.Summary}");
        }
        sb.AppendLine();
        sb.AppendLine("Global Options:");
        sb.AppendLine("  --json       Output a single structured JSON object to stdout");
        sb.AppendLine("  -h, --help   Show command help");
        sb.AppendLine("  --version    Show version information");
        sb.AppendLine();
        sb.AppendLine("Run 'tunhotspot <command> --help' for details on a specific command.");
        return sb.ToString();
    }

    private sealed record VersionPayload(string Name, string Version);
    private sealed record HelpPayload(string Name, string Version, string Usage);
}
