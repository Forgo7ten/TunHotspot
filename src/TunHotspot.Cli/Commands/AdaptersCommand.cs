using System.Net.NetworkInformation;
using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Commands;

public sealed class AdaptersCommand : ICliCommand
{
    private static readonly string[] AllowedFlags = { "--all" };

    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly ITetheringBackend _tetheringBackend;
    private readonly IConfigStore _configStore;

    public string Name => "adapters";
    public string Summary => "List candidate TUN, Wi-Fi, and active network adapters";

    public AdaptersCommand(
        INetworkAdapterProvider adapterProvider,
        ITetheringBackend tetheringBackend,
        IConfigStore configStore)
    {
        _adapterProvider = adapterProvider ?? throw new ArgumentNullException(nameof(adapterProvider));
        _tetheringBackend = tetheringBackend ?? throw new ArgumentNullException(nameof(tetheringBackend));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot adapters [options]

Description:
  Lists candidate VPN/TUN adapters, Wi-Fi adapters, and active network interfaces
  along with their GUIDs, IPv4 addresses, Windows ConnectionProfiles, and tethering
  capabilities.

Options:
  --all        Include hidden and offline non-candidate adapters
  --json       Output structured JSON to stdout
  -h, --help   Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, AllowedFlags, allowedValueOptions: null, maxPositionalArgs: 0);

        bool includeAll = args.HasFlag("--all");
        var allAdapters = _adapterProvider.GetAdapters();
        var configLoad = _configStore.Load();
        var defaultGuid = configLoad.Status == ConfigLoadStatus.Valid
            ? configLoad.Config.DefaultTunGuid
            : null;

        var profiles = _tetheringBackend.GetAllProfiles();
        var profilesByAdapterId = profiles
            .Where(p => p.NetworkAdapterId.HasValue && p.NetworkAdapterId.Value != Guid.Empty)
            .GroupBy(p => p.NetworkAdapterId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var filtered = includeAll
            ? allAdapters
            : allAdapters
                .Where(a =>
                    !a.IsHidden &&
                    (a.IsCandidateTun ||
                     a.IsWiFi ||
                     a.Status == OperationalStatus.Up ||
                     (defaultGuid.HasValue && a.Guid == defaultGuid.Value)))
                .ToList();

        var items = new List<AdapterListItem>(filtered.Count);
        foreach (var adapter in filtered)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!profilesByAdapterId.TryGetValue(adapter.Guid, out var profile) &&
                (adapter.IsCandidateTun || adapter.IsWiFi))
            {
                profile = await _tetheringBackend
                    .FindProfileByAdapterGuidAsync(adapter.Guid, cancellationToken)
                    .ConfigureAwait(false);
            }

            string role = adapter.IsCandidateTun
                ? "TUN"
                : adapter.IsWiFi
                    ? (adapter.IsHardwareInterface ? "Wi-Fi" : "Wi-Fi Virtual")
                    : adapter.IsHardwareInterface
                        ? "Physical"
                        : "Virtual";

            items.Add(new AdapterListItem
            {
                Guid = adapter.Guid,
                Name = adapter.Name,
                Description = adapter.Description,
                Status = adapter.Status.ToString(),
                Role = role,
                IsCandidateTun = adapter.IsCandidateTun,
                IsWiFi = adapter.IsWiFi,
                IsHardwareInterface = adapter.IsHardwareInterface,
                IsHidden = adapter.IsHidden,
                IsDefaultTun = defaultGuid.HasValue && adapter.Guid == defaultGuid.Value,
                IPv4Addresses = adapter.IPv4Addresses,
                ProfileName = profile?.ProfileName,
                TetheringCapability = profile?.TetheringCapability
            });
        }

        var payload = new AdaptersCommandResult(
            IncludeAll: includeAll,
            TotalCount: allAdapters.Count,
            DisplayedCount: items.Count,
            Adapters: items);

        renderer.WriteSuccess(Name, payload, args.Json, static (w, p) =>
        {
            if (p.Adapters.Count == 0)
            {
                w.WriteLine("No matching network adapters found. Try 'tunhotspot adapters --all'.");
                return;
            }

            w.WriteLine($"{"Name",-22} {"Status",-10} {"Role",-14} {"Capability",-12} {"IPv4",-16} {"GUID",-36} Description");
            w.WriteLine($"{new string('-', 22)} {new string('-', 10)} {new string('-', 14)} {new string('-', 12)} {new string('-', 16)} {new string('-', 36)} {new string('-', 24)}");

            foreach (var a in p.Adapters)
            {
                var nameLabel = a.IsDefaultTun ? $"{a.Name}*" : a.Name;
                var capLabel = a.TetheringCapability?.ToString() ?? "-";
                var ipv4Label = a.IPv4Addresses.Count > 0 ? a.IPv4Addresses[0] : "-";
                w.WriteLine($"{Truncate(nameLabel, 22),-22} {Truncate(a.Status, 10),-10} {Truncate(a.Role, 14),-14} {Truncate(capLabel, 12),-12} {Truncate(ipv4Label, 16),-16} {a.Guid,-36:D} {a.Description}");
            }

            w.WriteLine();
            w.WriteLine($"Showing {p.DisplayedCount} of {p.TotalCount} adapter(s)." +
                        (p.IncludeAll ? string.Empty : " Pass '--all' to include hidden/offline adapters."));
        });

        return ExitCode.Success;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "~";

    public sealed record AdapterListItem
    {
        public Guid Guid { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string Role { get; init; } = string.Empty;
        public bool IsCandidateTun { get; init; }
        public bool IsWiFi { get; init; }
        public bool IsHardwareInterface { get; init; }
        public bool IsHidden { get; init; }
        public bool IsDefaultTun { get; init; }
        public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();
        public string? ProfileName { get; init; }
        public HotspotCapability? TetheringCapability { get; init; }
    }

    public sealed record AdaptersCommandResult(
        bool IncludeAll,
        int TotalCount,
        int DisplayedCount,
        IReadOnlyList<AdapterListItem> Adapters);
}
