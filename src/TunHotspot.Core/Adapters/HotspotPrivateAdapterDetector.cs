using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Adapters;

public enum PrivateAdapterDetectionStatus
{
    NotFound,
    FoundUnique,
    Ambiguous
}

public sealed record PrivateAdapterDetectionResult(
    PrivateAdapterDetectionStatus Status,
    NetworkAdapterInfo? Adapter,
    IReadOnlyList<NetworkAdapterInfo> Candidates);

public sealed class HotspotPrivateAdapterDetector
{
    private static readonly Regex HotspotDescriptionRegex = new(
        @"(?i)(Hosted\s*Network|Wi-Fi\s*Direct|Mobile\s*Hotspot|Virtual\s*WiFi)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public PrivateAdapterDetectionResult Detect(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        IReadOnlyList<ConnectionProfileInfo> profiles,
        ConnectionProfileInfo? internetProfile = null,
        Guid? excludedTunGuid = null,
        IReadOnlySet<Guid>? preStartUpAdapterGuids = null)
    {
        if (adapters is null)
        {
            throw new ArgumentNullException(nameof(adapters));
        }

        if (profiles is null)
        {
            throw new ArgumentNullException(nameof(profiles));
        }

        var upstreamAdapterGuids = new HashSet<Guid>();
        if (excludedTunGuid.HasValue && excludedTunGuid.Value != Guid.Empty)
        {
            upstreamAdapterGuids.Add(excludedTunGuid.Value);
        }

        if (internetProfile?.NetworkAdapterId is Guid internetGuid && internetGuid != Guid.Empty)
        {
            upstreamAdapterGuids.Add(internetGuid);
        }

        foreach (var profile in profiles)
        {
            if (profile.NetworkAdapterId is not Guid profileAdapterId || profileAdapterId == Guid.Empty)
            {
                continue;
            }

            if (profile.IsInternetProfile ||
                profile.IsWlanConnectionProfile ||
                string.Equals(profile.ConnectivityLevel, "InternetAccess", StringComparison.OrdinalIgnoreCase))
            {
                upstreamAdapterGuids.Add(profileAdapterId);
            }
        }

        var allCandidates = adapters
            .Where(a => IsHotspotPrivateCandidate(a, upstreamAdapterGuids))
            .ToList();

        if (allCandidates.Count == 0)
        {
            return new PrivateAdapterDetectionResult(
                PrivateAdapterDetectionStatus.NotFound,
                null,
                Array.Empty<NetworkAdapterInfo>());
        }

        IReadOnlyList<NetworkAdapterInfo> effectiveCandidates = allCandidates;
        if (preStartUpAdapterGuids is not null)
        {
            var newlyUp = allCandidates
                .Where(a => !preStartUpAdapterGuids.Contains(a.Guid))
                .ToList();

            if (newlyUp.Count > 0)
            {
                effectiveCandidates = newlyUp;
            }
        }

        if (effectiveCandidates.Count == 1)
        {
            return new PrivateAdapterDetectionResult(
                PrivateAdapterDetectionStatus.FoundUnique,
                effectiveCandidates[0],
                effectiveCandidates);
        }

        return new PrivateAdapterDetectionResult(
            PrivateAdapterDetectionStatus.Ambiguous,
            null,
            effectiveCandidates);
    }

    public static bool HasValidPrivateIPv4(NetworkAdapterInfo adapter)
    {
        if (adapter.IPv4Addresses is null || adapter.IPv4Addresses.Count == 0)
        {
            return false;
        }

        foreach (var ip in adapter.IPv4Addresses)
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                continue;
            }

            var trimmed = ip.Trim();
            if (trimmed.StartsWith("169.254.", StringComparison.Ordinal) ||
                trimmed.StartsWith("127.", StringComparison.Ordinal) ||
                string.Equals(trimmed, "0.0.0.0", StringComparison.Ordinal))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool IsHotspotPrivateCandidate(
        NetworkAdapterInfo adapter,
        IReadOnlySet<Guid> upstreamAdapterGuids)
    {
        if (adapter.Guid == Guid.Empty ||
            adapter.Status != OperationalStatus.Up ||
            adapter.IsCandidateTun ||
            upstreamAdapterGuids.Contains(adapter.Guid))
        {
            return false;
        }

        bool hasHotspotTrait = adapter.IsWiFi || HotspotDescriptionRegex.IsMatch(adapter.Description ?? string.Empty);
        if (!hasHotspotTrait)
        {
            return false;
        }

        return HasValidPrivateIPv4(adapter);
    }
}
