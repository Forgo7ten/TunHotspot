using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Commands;

public sealed class ConfigCommand : ICliCommand
{
    private readonly IConfigStore _configStore;
    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly TunAdapterResolver _tunResolver;

    public string Name => "config";
    public string Summary => "Show, set, or clear the default TUN adapter preference";

    public ConfigCommand(
        IConfigStore configStore,
        INetworkAdapterProvider adapterProvider,
        TunAdapterResolver tunResolver)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _adapterProvider = adapterProvider ?? throw new ArgumentNullException(nameof(adapterProvider));
        _tunResolver = tunResolver ?? throw new ArgumentNullException(nameof(tunResolver));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot config show [--json]
  tunhotspot config set-tun <Name|Desc|GUID> [--json]
  tunhotspot config clear-tun [--json]

Description:
  Manages user preferences stored in %LOCALAPPDATA%\TunHotspot\config.json.

Subcommands:
  show                       Display current saved configuration
  set-tun <Name|Desc|GUID>   Save a default TUN adapter by name, description, or GUID
  clear-tun                  Clear the saved default TUN adapter

Options:
  --json       Output structured JSON to stdout
  -h, --help   Show help for this command" + Environment.NewLine;

    public Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, allowedFlags: null, allowedValueOptions: null, maxPositionalArgs: 2);

        if (args.PositionalArgs.Count == 0)
        {
            throw new TunHotspotException(
                ErrorCodes.InvalidArguments,
                "Missing subcommand for 'config'. Expected 'show', 'set-tun', or 'clear-tun'.",
                ExitCode.GeneralError,
                "Run 'tunhotspot config --help' for usage.");
        }

        var subcommand = args.PositionalArgs[0].Trim().ToLowerInvariant();
        var configLoad = _configStore.Load();

        if (configLoad.Status == ConfigLoadStatus.Corrupted)
        {
            throw new TunHotspotException(
                ErrorCodes.StateFileCorrupted,
                $"Configuration file '{configLoad.FilePath}' is corrupted: {configLoad.ErrorReason}",
                ExitCode.GeneralError,
                "Inspect or manually repair/remove config.json before modifying configuration.");
        }

        switch (subcommand)
        {
            case "show":
            {
                if (args.PositionalArgs.Count > 1)
                {
                    throw new TunHotspotException(
                        ErrorCodes.InvalidArguments,
                        $"Unexpected argument '{args.PositionalArgs[1]}' for 'config show'.",
                        ExitCode.GeneralError,
                        "Usage: tunhotspot config show [--json]");
                }

                var result = new ConfigCommandResult(
                    Action: "show",
                    FilePath: _configStore.FilePath,
                    FileExists: configLoad.Status == ConfigLoadStatus.Valid,
                    DefaultTunGuid: configLoad.Config.DefaultTunGuid,
                    DefaultTunDisplayName: configLoad.Config.DefaultTunDisplayName);

                renderer.WriteSuccess(Name, result, args.Json, WriteHumanConfig);
                return Task.FromResult(ExitCode.Success);
            }

            case "set-tun":
            {
                if (args.PositionalArgs.Count < 2 || string.IsNullOrWhiteSpace(args.PositionalArgs[1]))
                {
                    throw new TunHotspotException(
                        ErrorCodes.InvalidArguments,
                        "Subcommand 'config set-tun' requires <Name|Description|GUID>.",
                        ExitCode.GeneralError,
                        "Usage: tunhotspot config set-tun <Name|Description|GUID>");
                }

                var selector = args.PositionalArgs[1];
                var adapters = _adapterProvider.GetAdapters();
                var matched = _tunResolver.MatchBySelector(adapters, selector, requireUp: false);

                var updated = new UserConfig
                {
                    SchemaVersion = UserConfig.CurrentSchemaVersion,
                    DefaultTunGuid = matched.Guid,
                    DefaultTunDisplayName = matched.Name
                };

                _configStore.Save(updated);

                var result = new ConfigCommandResult(
                    Action: "set-tun",
                    FilePath: _configStore.FilePath,
                    FileExists: true,
                    DefaultTunGuid: updated.DefaultTunGuid,
                    DefaultTunDisplayName: updated.DefaultTunDisplayName);

                renderer.WriteSuccess(Name, result, args.Json, WriteHumanConfig);
                return Task.FromResult(ExitCode.Success);
            }

            case "clear-tun":
            {
                if (args.PositionalArgs.Count > 1)
                {
                    throw new TunHotspotException(
                        ErrorCodes.InvalidArguments,
                        $"Unexpected argument '{args.PositionalArgs[1]}' for 'config clear-tun'.",
                        ExitCode.GeneralError,
                        "Usage: tunhotspot config clear-tun [--json]");
                }

                var cleared = new UserConfig
                {
                    SchemaVersion = UserConfig.CurrentSchemaVersion,
                    DefaultTunGuid = null,
                    DefaultTunDisplayName = null
                };

                _configStore.Save(cleared);

                var result = new ConfigCommandResult(
                    Action: "clear-tun",
                    FilePath: _configStore.FilePath,
                    FileExists: true,
                    DefaultTunGuid: null,
                    DefaultTunDisplayName: null);

                renderer.WriteSuccess(Name, result, args.Json, WriteHumanConfig);
                return Task.FromResult(ExitCode.Success);
            }

            default:
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Unknown config subcommand '{subcommand}'. Expected 'show', 'set-tun', or 'clear-tun'.",
                    ExitCode.GeneralError,
                    "Run 'tunhotspot config --help' for usage.");
        }
    }

    private static void WriteHumanConfig(TextWriter w, ConfigCommandResult r)
    {
        w.WriteLine($"Config File       : {r.FilePath} ({(r.FileExists ? "Present" : "Not created yet")})");
        if (r.DefaultTunGuid.HasValue)
        {
            w.WriteLine($"Default TUN Name  : {r.DefaultTunDisplayName ?? "(none)"}");
            w.WriteLine($"Default TUN GUID  : {r.DefaultTunGuid.Value:D}");
        }
        else
        {
            w.WriteLine("Default TUN       : (not configured)");
        }
    }

    public sealed record ConfigCommandResult(
        string Action,
        string FilePath,
        bool FileExists,
        Guid? DefaultTunGuid,
        string? DefaultTunDisplayName);
}
