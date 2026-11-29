using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Cli.Commands;

public sealed class StatusCommand : ICliCommand
{
    private static readonly string[] AllowedValueOptions = { "--tun" };

    private readonly HotspotController _controller;

    public string Name => "status";
    public string Summary => "Show current Mobile Hotspot state, session ownership, and TUN binding";

    public StatusCommand(HotspotController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot status [options]

Description:
  Displays the current Windows Mobile Hotspot operational state, session ownership,
  binding strategy, connected client count, and bound or candidate TUN adapter status
  (read-only).

Options:
  --tun <Name|Desc|GUID>   Inspect a specific TUN adapter when no session is active
  --json                   Output structured JSON to stdout
  -h, --help               Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, allowedFlags: null, AllowedValueOptions, maxPositionalArgs: 0);

        var status = await _controller
            .GetStatusAsync(args.GetOptionValue("--tun"), cancellationToken)
            .ConfigureAwait(false);

        renderer.WriteSuccess(Name, status, args.Json, static (w, s) =>
        {
            w.WriteLine($"Hotspot State     : {s.State}");
            w.WriteLine($"Ownership         : {s.Ownership}");
            if (!string.IsNullOrWhiteSpace(s.Strategy))
            {
                w.WriteLine($"Strategy          : {s.Strategy}");
            }

            if (s.ClientCount.HasValue)
            {
                var clientText = s.MaxClientCount.HasValue && s.MaxClientCount.Value > 0
                    ? $"{s.ClientCount.Value} / {s.MaxClientCount.Value}"
                    : s.ClientCount.Value.ToString();
                w.WriteLine($"Clients           : {clientText}");
            }

            if (s.TunGuid.HasValue || !string.IsNullOrWhiteSpace(s.TunAdapterName))
            {
                var descPart = string.IsNullOrWhiteSpace(s.TunDescription) ? string.Empty : $" ({s.TunDescription})";
                w.WriteLine($"TUN Adapter       : {s.TunAdapterName ?? "Unknown"}{descPart}");
                if (s.TunGuid.HasValue)
                {
                    w.WriteLine($"TUN GUID          : {s.TunGuid.Value:D}");
                }
                if (!string.IsNullOrWhiteSpace(s.TunAdapterStatus))
                {
                    w.WriteLine($"TUN Status        : {s.TunAdapterStatus}");
                }
            }

            if (!string.IsNullOrWhiteSpace(s.ProfileName))
            {
                w.WriteLine($"Profile           : {s.ProfileName}");
            }

            if (s.TetheringCapability.HasValue)
            {
                w.WriteLine($"Capability        : {s.TetheringCapability.Value}");
            }

            if (s.PrivateAdapterGuid.HasValue)
            {
                w.WriteLine($"Private Adapter   : {s.PrivateAdapterName ?? "Hotspot"} ({s.PrivateAdapterGuid.Value:D})");
            }

            if (!string.IsNullOrWhiteSpace(s.SessionId))
            {
                w.WriteLine($"Session ID        : {s.SessionId}");
            }

            if (s.StartedAtUtc.HasValue)
            {
                w.WriteLine($"Started At (UTC)  : {s.StartedAtUtc.Value:O}");
            }

            if (s.DefaultTunGuid.HasValue)
            {
                var defLabel = string.IsNullOrWhiteSpace(s.DefaultTunDisplayName)
                    ? s.DefaultTunGuid.Value.ToString("D")
                    : $"{s.DefaultTunDisplayName} ({s.DefaultTunGuid.Value:D})";
                w.WriteLine($"Default TUN       : {defLabel}");
            }

            if (!string.IsNullOrWhiteSpace(s.Warning))
            {
                w.WriteLine($"Warning           : {s.Warning}");
            }
        });

        return ExitCode.Success;
    }
}
