using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Cli.Commands;

public sealed class StartCommand : ICliCommand
{
    private static readonly string[] AllowedFlags = { "--save-default", "--force" };
    private static readonly string[] AllowedValueOptions = { "--tun", "--mode" };

    private readonly HotspotController _controller;

    public string Name => "start";
    public string Summary => "Bind a VPN/TUN adapter and start Windows Mobile Hotspot (WinRT or ICS)";

    public StartCommand(HotspotController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot start [options]

Description:
  Resolves the target VPN/TUN adapter and starts Windows Mobile Hotspot bound to
  that TUN adapter. Defaults to '--mode auto' (WinRT ConnectionProfile binding
  first; conditional legacy ICS fallback when WinRT is unavailable and elevated).

Options:
  --tun <Name|Desc|GUID>   Explicitly select the TUN adapter by name, description, or GUID
  --mode <auto|winrt|ics>  Select binding strategy: auto (default), winrt, or ics (requires Admin)
  --save-default           Save the selected TUN adapter as default in config.json after starting
  --force                  Stop an existing unmanaged/different hotspot first, then start on TUN
  --json                   Output structured JSON to stdout
  -h, --help               Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, AllowedFlags, AllowedValueOptions, maxPositionalArgs: 0);

        var mode = ParseMode(args.GetOptionValue("--mode"));

        var request = new StartHotspotRequest
        {
            TunSelector = args.GetOptionValue("--tun"),
            Mode = mode,
            SaveDefault = args.HasFlag("--save-default"),
            Force = args.HasFlag("--force")
        };

        var result = await _controller.StartAsync(request, cancellationToken).ConfigureAwait(false);

        renderer.WriteSuccess(Name, result, args.Json, static (w, r) =>
        {
            var actionNote = r.AlreadyRunning
                ? "Hotspot is already ON (idempotent)."
                : r.ForcedRestart
                    ? "Hotspot restarted on selected TUN adapter (--force)."
                    : "Hotspot started.";

            w.WriteLine(actionNote);
            w.WriteLine($"  State           : {r.State}");
            w.WriteLine($"  Strategy        : {r.Strategy}");
            w.WriteLine($"  TUN Adapter     : {r.TunAdapterName} ({r.TunDescription})");
            w.WriteLine($"  TUN GUID        : {r.TunGuid:D}");
            w.WriteLine($"  Resolution      : {r.ResolutionSource}");
            if (!string.IsNullOrWhiteSpace(r.ProfileName))
            {
                w.WriteLine($"  Profile         : {r.ProfileName}");
            }
            if (r.PrivateAdapterGuid.HasValue)
            {
                w.WriteLine($"  Private Adapter : {r.PrivateAdapterName ?? "Hotspot"} ({r.PrivateAdapterGuid.Value:D})");
            }
            w.WriteLine($"  Connected       : {r.ClientCount}");
            w.WriteLine($"  Session ID      : {r.SessionId}");
            if (r.SavedAsDefault)
            {
                w.WriteLine("  Default Saved   : Yes");
            }
        });

        return ExitCode.Success;
    }

    private static HotspotStartMode ParseMode(string? rawMode)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            return HotspotStartMode.Auto;
        }

        return rawMode.Trim().ToLowerInvariant() switch
        {
            "auto" => HotspotStartMode.Auto,
            "winrt" => HotspotStartMode.WinRt,
            "ics" => HotspotStartMode.Ics,
            _ => throw new TunHotspotException(
                ErrorCodes.InvalidArguments,
                $"Invalid value '{rawMode}' for '--mode'. Expected 'auto', 'winrt', or 'ics'.",
                ExitCode.GeneralError,
                "Supported modes: '--mode auto', '--mode winrt', or '--mode ics'.")
        };
    }
}
