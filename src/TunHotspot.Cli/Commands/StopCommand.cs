using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Cli.Commands;

public sealed class StopCommand : ICliCommand
{
    private static readonly string[] AllowedFlags = { "--force" };

    private readonly HotspotController _controller;

    public string Name => "stop";
    public string Summary => "Stop Windows Mobile Hotspot, unbind ICS if applicable, and clean up session state";

    public StopCommand(HotspotController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot stop [options]

Description:
  Stops a TunHotspot-managed Windows Mobile Hotspot (including disabling legacy ICS
  sharing for ICS sessions, or recovering via the Internet ConnectionProfile if the
  VPN/TUN adapter already exited) and deletes session.json once Off is confirmed.

Options:
  --force      Force stop any active Mobile Hotspot even when no session.json exists
  --json       Output structured JSON to stdout
  -h, --help   Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, AllowedFlags, allowedValueOptions: null, maxPositionalArgs: 0);

        var result = await _controller.StopAsync(args.HasFlag("--force"), cancellationToken).ConfigureAwait(false);

        renderer.WriteSuccess(Name, result, args.Json, static (w, r) =>
        {
            var headline = r.WasAlreadyOff
                ? "Hotspot was already OFF."
                : "Hotspot stopped.";

            w.WriteLine(headline);
            w.WriteLine($"  State           : {r.State}");
            if (!string.IsNullOrWhiteSpace(r.Strategy))
            {
                w.WriteLine($"  Strategy        : {r.Strategy}");
            }
            if (r.TunAdapterName is not null || r.TunGuid.HasValue)
            {
                w.WriteLine($"  Session TUN     : {r.TunAdapterName ?? "Unknown"} ({r.TunGuid:D})");
            }
            if (r.DisabledIcsSharing)
            {
                w.WriteLine("  ICS Sharing     : Disabled");
            }
            if (r.UsedFallbackRecovery)
            {
                w.WriteLine("  Recovery Mode   : Fallback via Internet ConnectionProfile (TUN disappeared)");
            }
            if (r.Forced)
            {
                w.WriteLine("  Force           : Yes");
            }
        });

        return ExitCode.Success;
    }
}
