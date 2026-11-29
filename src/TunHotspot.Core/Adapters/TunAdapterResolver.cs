using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Adapters;

public sealed class TunAdapterResolver
{
    private static readonly Regex TunHeuristicRegex = new(
        @"(?i)(wintun|wireguard|meta\s*tunnel|mihomo|clash|sing.?box|openvpn|(^|[\s_-])tun([\s_-]|$)|tap)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsTunHeuristicMatch(string? name, string? description)
    {
        var combined = $"{name ?? string.Empty} {description ?? string.Empty}";
        return TunHeuristicRegex.IsMatch(combined);
    }

    public static bool IsTunHeuristicMatch(NetworkAdapterInfo adapter) =>
        !adapter.IsHardwareInterface && IsTunHeuristicMatch(adapter.Name, adapter.Description);

    public ResolvedTunAdapter Resolve(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        string? explicitSelector,
        UserConfig? config)
    {
        if (adapters is null)
        {
            throw new ArgumentNullException(nameof(adapters));
        }

        // Priority 1: Explicit --tun <Name|Description|GUID>
        if (!string.IsNullOrWhiteSpace(explicitSelector))
        {
            var matched = MatchBySelector(adapters, explicitSelector, requireUp: true);
            return new ResolvedTunAdapter(matched, TunResolutionSource.ExplicitArgument);
        }

        // Priority 2: Saved default TUN in config.json (never silently fall back)
        if (config?.DefaultTunGuid is Guid defaultGuid)
        {
            var savedAdapter = adapters.FirstOrDefault(a => a.Guid == defaultGuid);
            var displayLabel = string.IsNullOrWhiteSpace(config.DefaultTunDisplayName)
                ? defaultGuid.ToString("D")
                : $"{config.DefaultTunDisplayName} ({defaultGuid:D})";

            if (savedAdapter is null)
            {
                throw new TunHotspotException(
                    ErrorCodes.DefaultTunUnavailable,
                    $"Configured default TUN adapter '{displayLabel}' was not found on this system.",
                    ExitCode.AdapterError,
                    "Start your VPN/TUN client, specify '--tun <Name|Description|GUID>' to override, or run 'tunhotspot config clear-tun'.");
            }

            if (savedAdapter.Status != OperationalStatus.Up)
            {
                throw new TunHotspotException(
                    ErrorCodes.DefaultTunUnavailable,
                    $"Configured default TUN adapter '{savedAdapter.Name}' ({savedAdapter.Guid:D}) is '{savedAdapter.Status}', expected 'Up'.",
                    ExitCode.AdapterError,
                    "Connect your VPN/TUN client first, specify '--tun <Name|Description|GUID>' to override, or run 'tunhotspot config clear-tun'.");
            }

            return new ResolvedTunAdapter(savedAdapter, TunResolutionSource.SavedDefault);
        }

        // Priority 3: Auto-detect unique online virtual adapter matching TUN heuristics
        var candidates = adapters
            .Where(a => a.Status == OperationalStatus.Up && !a.IsHardwareInterface && IsTunHeuristicMatch(a.Name, a.Description))
            .ToList();

        if (candidates.Count == 1)
        {
            return new ResolvedTunAdapter(candidates[0], TunResolutionSource.AutoDetected);
        }

        if (candidates.Count == 0)
        {
            throw new TunHotspotException(
                ErrorCodes.TunNotFound,
                "No active TUN/VPN virtual adapter was automatically detected.",
                ExitCode.AdapterError,
                BuildOnlineVirtualAdaptersHint(adapters));
        }

        throw new TunHotspotException(
            ErrorCodes.TunAmbiguous,
            $"Multiple active TUN/VPN virtual adapters were detected ({candidates.Count}): {FormatAdapterSummary(candidates)}.",
            ExitCode.AdapterError,
            "Specify the target adapter explicitly with '--tun <Name|Description|GUID>' or save a preference via 'tunhotspot config set-tun <GUID>'.");
    }

    public NetworkAdapterInfo MatchBySelector(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        string selector,
        bool requireUp)
    {
        if (adapters is null)
        {
            throw new ArgumentNullException(nameof(adapters));
        }

        var trimmed = selector?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new TunHotspotException(
                ErrorCodes.InvalidArguments,
                "Adapter selector cannot be empty.",
                ExitCode.GeneralError,
                "Provide an adapter name, description, or GUID after '--tun'.");
        }

        var hasParsedGuid = Guid.TryParse(trimmed, out var targetGuid);

        var matches = adapters
            .Where(a =>
                (hasParsedGuid && a.Guid == targetGuid) ||
                string.Equals(a.Name, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.Description, trimmed, StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => a.Guid)
            .Select(g => g.First())
            .ToList();

        if (matches.Count == 0)
        {
            throw new TunHotspotException(
                ErrorCodes.TunNotFound,
                $"No network adapter matched '{trimmed}'.",
                ExitCode.AdapterError,
                BuildOnlineVirtualAdaptersHint(adapters));
        }

        if (matches.Count > 1)
        {
            throw new TunHotspotException(
                ErrorCodes.TunAmbiguous,
                $"Multiple network adapters matched '{trimmed}': {FormatAdapterSummary(matches)}.",
                ExitCode.AdapterError,
                "Disambiguate by passing the exact adapter GUID via '--tun <GUID>'.");
        }

        var selected = matches[0];
        if (requireUp && selected.Status != OperationalStatus.Up)
        {
            throw new TunHotspotException(
                ErrorCodes.TunNotUp,
                $"Adapter '{selected.Name}' ({selected.Description}, {selected.Guid:D}) is currently '{selected.Status}' (must be 'Up').",
                ExitCode.AdapterError,
                "Start or connect your VPN/TUN client so the adapter becomes 'Up', then retry.");
        }

        return selected;
    }

    private static string BuildOnlineVirtualAdaptersHint(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        var onlineVirtual = adapters
            .Where(a => a.Status == OperationalStatus.Up && !a.IsHardwareInterface && !a.IsHidden)
            .ToList();

        if (onlineVirtual.Count == 0)
        {
            return "Start your VPN/TUN client first, or run 'tunhotspot adapters --all' to inspect all adapters.";
        }

        return $"Online virtual adapters: {FormatAdapterSummary(onlineVirtual)}. Specify one with '--tun <Name|Description|GUID>'.";
    }

    private static string FormatAdapterSummary(IEnumerable<NetworkAdapterInfo> adapters) =>
        string.Join(", ", adapters.Select(a => $"'{a.Name}' ({a.Description}, {a.Guid:D})"));
}
