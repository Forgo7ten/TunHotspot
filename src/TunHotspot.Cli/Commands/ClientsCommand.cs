using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Cli.Commands;

public sealed class ClientsCommand : ICliCommand
{
    private readonly HotspotController _controller;

    public string Name => "clients";
    public string Summary => "List devices currently connected to Windows Mobile Hotspot";

    public ClientsCommand(HotspotController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot clients [options]

Description:
  Lists devices currently connected to Windows Mobile Hotspot via WinRT
  GetTetheringClients() (MAC address and reported host names).

Options:
  --json       Output structured JSON to stdout
  -h, --help   Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, allowedFlags: null, allowedValueOptions: null, maxPositionalArgs: 0);

        var result = await _controller.GetClientsAsync(cancellationToken).ConfigureAwait(false);

        renderer.WriteSuccess(Name, result, args.Json, static (w, r) =>
        {
            var maxPart = r.MaxClientCount.HasValue && r.MaxClientCount.Value > 0
                ? $" / {r.MaxClientCount.Value}"
                : string.Empty;

            w.WriteLine($"Hotspot State: {r.State} ({r.Ownership}) | Connected Clients: {r.ClientCount}{maxPart}");

            if (r.Clients.Count == 0)
            {
                w.WriteLine("No connected clients.");
                return;
            }

            w.WriteLine();
            w.WriteLine($"{"MAC Address",-20} Host Names");
            w.WriteLine($"{new string('-', 20)} {new string('-', 32)}");
            foreach (var client in r.Clients)
            {
                var hosts = client.HostNames.Count > 0
                    ? string.Join(", ", client.HostNames)
                    : "(unknown)";
                w.WriteLine($"{client.MacAddress,-20} {hosts}");
            }
        });

        return ExitCode.Success;
    }
}
