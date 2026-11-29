using System.Diagnostics;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace TunHotspot.Core.Tethering;

public sealed class WinRtTetheringBackend : ITetheringBackend
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);

    public async Task<ConnectionProfileInfo?> FindProfileByAdapterGuidAsync(
        Guid adapterGuid,
        CancellationToken cancellationToken = default)
    {
        var profile = await FindWinRtProfileByAdapterGuidAsync(adapterGuid, cancellationToken).ConfigureAwait(false);
        if (profile is null)
        {
            return null;
        }

        var internetAdapterId = TryGetInternetAdapterId();
        return MapProfileInfo(profile, internetAdapterId.HasValue && internetAdapterId.Value == adapterGuid);
    }

    public async Task<ITetheringManagerHandle?> TryCreateManagerForAdapterAsync(
        Guid adapterGuid,
        CancellationToken cancellationToken = default)
    {
        var profile = await FindWinRtProfileByAdapterGuidAsync(adapterGuid, cancellationToken).ConfigureAwait(false);
        if (profile is null)
        {
            return null;
        }

        // Strict double-verification: never create an adapter manager unless NetworkAdapterId matches.
        if (profile.NetworkAdapter is null || profile.NetworkAdapter.NetworkAdapterId != adapterGuid)
        {
            return null;
        }

        var internetAdapterId = TryGetInternetAdapterId();
        var info = MapProfileInfo(profile, internetAdapterId.HasValue && internetAdapterId.Value == adapterGuid);

        try
        {
            var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            return new WinRtTetheringManagerHandle(profile, info, manager, PollInterval);
        }
        catch
        {
            return null;
        }
    }

    public ITetheringManagerHandle? TryCreateManagerFromInternetProfile()
    {
        try
        {
            var internetProfile = NetworkInformation.GetInternetConnectionProfile();
            if (internetProfile is null)
            {
                return null;
            }

            var info = MapProfileInfo(internetProfile, isInternetProfile: true);
            var manager = NetworkOperatorTetheringManager.CreateFromConnectionProfile(internetProfile);
            return new WinRtTetheringManagerHandle(internetProfile, info, manager, PollInterval);
        }
        catch
        {
            return null;
        }
    }

    public ConnectionProfileInfo? GetInternetProfileInfo()
    {
        try
        {
            var internetProfile = NetworkInformation.GetInternetConnectionProfile();
            return internetProfile is null ? null : MapProfileInfo(internetProfile, isInternetProfile: true);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<ConnectionProfileInfo> GetAllProfiles()
    {
        var bestByAdapterId = new Dictionary<Guid, (ConnectionProfile Profile, int Rank, bool IsInternet)>();
        var adapterlessProfiles = new List<ConnectionProfileInfo>();

        Guid? internetAdapterId = null;
        ConnectionProfile? internetProfile = null;
        try
        {
            internetProfile = NetworkInformation.GetInternetConnectionProfile();
            internetAdapterId = internetProfile?.NetworkAdapter?.NetworkAdapterId;
        }
        catch
        {
            // Ignore errors fetching global internet profile.
        }

        if (internetProfile is not null)
        {
            var id = internetProfile.NetworkAdapter?.NetworkAdapterId;
            if (id.HasValue && id.Value != Guid.Empty)
            {
                bestByAdapterId[id.Value] = (internetProfile, RankProfile(internetProfile, isInternet: true), true);
            }
            else
            {
                adapterlessProfiles.Add(MapProfileInfo(internetProfile, isInternetProfile: true));
            }
        }

        try
        {
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (profile is null)
                {
                    continue;
                }

                var adapterId = profile.NetworkAdapter?.NetworkAdapterId;
                if (!adapterId.HasValue || adapterId.Value == Guid.Empty)
                {
                    continue;
                }

                bool isInternet = internetAdapterId.HasValue &&
                                  adapterId.Value == internetAdapterId.Value &&
                                  string.Equals(profile.ProfileName, internetProfile?.ProfileName, StringComparison.Ordinal);

                var rank = RankProfile(profile, isInternet);
                if (!bestByAdapterId.TryGetValue(adapterId.Value, out var existing) || rank > existing.Rank)
                {
                    bestByAdapterId[adapterId.Value] = (profile, rank, isInternet || existing.IsInternet && rank == existing.Rank);
                }
            }
        }
        catch
        {
            // Ignore partial profile list errors.
        }

        var results = bestByAdapterId.Values
            .OrderByDescending(x => x.Rank)
            .Select(x => MapProfileInfo(x.Profile, x.IsInternet))
            .ToList();

        results.AddRange(adapterlessProfiles);
        return results;
    }

    private static async Task<ConnectionProfile?> FindWinRtProfileByAdapterGuidAsync(
        Guid adapterGuid,
        CancellationToken cancellationToken)
    {
        if (adapterGuid == Guid.Empty)
        {
            return null;
        }

        // Step 1 & 2: Inspect GetConnectionProfiles() + GetInternetConnectionProfile(), selecting highest-ranked active profile for adapterGuid.
        ConnectionProfile? bestMatch = null;
        int bestRank = -1;

        try
        {
            var internetProfile = NetworkInformation.GetInternetConnectionProfile();
            if (internetProfile?.NetworkAdapter?.NetworkAdapterId == adapterGuid)
            {
                bestMatch = internetProfile;
                bestRank = RankProfile(internetProfile, isInternet: true);
            }
        }
        catch
        {
            // Continue to inspect GetConnectionProfiles() and GetHostNames() fallback.
        }

        try
        {
            foreach (var p in NetworkInformation.GetConnectionProfiles())
            {
                if (p?.NetworkAdapter?.NetworkAdapterId == adapterGuid)
                {
                    var rank = RankProfile(p, isInternet: false);
                    if (rank > bestRank)
                    {
                        bestMatch = p;
                        bestRank = rank;
                    }
                }
            }
        }
        catch
        {
            // Continue to return bestMatch or fallback.
        }

        if (bestMatch is not null)
        {
            return bestMatch;
        }

        // Step 3: Fallback via NetworkInformation.GetHostNames() -> GetConnectedProfileAsync() with strict re-verification.
        var checkedAdapters = new HashSet<Guid>();
        IReadOnlyList<Windows.Networking.HostName> hostNames;
        try
        {
            hostNames = NetworkInformation.GetHostNames();
        }
        catch
        {
            return null;
        }

        foreach (var hostName in hostNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var netAdapter = hostName?.IPInformation?.NetworkAdapter;
            if (netAdapter is null || netAdapter.NetworkAdapterId != adapterGuid || !checkedAdapters.Add(netAdapter.NetworkAdapterId))
            {
                continue;
            }

            try
            {
                var connectedProfile = await netAdapter.GetConnectedProfileAsync().AsTask(cancellationToken).ConfigureAwait(false);
                if (connectedProfile?.NetworkAdapter is not null &&
                    connectedProfile.NetworkAdapter.NetworkAdapterId == adapterGuid)
                {
                    return connectedProfile;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Ignore adapter profile retrieval errors and never return a mismatched profile.
            }
        }

        return null;
    }

    private static int RankProfile(ConnectionProfile profile, bool isInternet)
    {
        int baseRank = 0;
        try
        {
            baseRank = profile.GetNetworkConnectivityLevel() switch
            {
                NetworkConnectivityLevel.InternetAccess => 40,
                NetworkConnectivityLevel.ConstrainedInternetAccess => 30,
                NetworkConnectivityLevel.LocalAccess => 20,
                NetworkConnectivityLevel.None => 10,
                _ => 0
            };
        }
        catch
        {
            baseRank = 0;
        }

        return isInternet ? baseRank + 5 : baseRank;
    }

    private static Guid? TryGetInternetAdapterId()
    {
        try
        {
            return NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId;
        }
        catch
        {
            return null;
        }
    }

    internal static ConnectionProfileInfo MapProfileInfo(ConnectionProfile profile, bool isInternetProfile)
    {
        string profileName = string.Empty;
        Guid? adapterId = null;
        string connectivity = "None";
        bool isWlan = false;
        bool isWwan = false;
        var capability = HotspotCapability.Unknown;

        try { profileName = profile.ProfileName ?? string.Empty; } catch { }
        try { adapterId = profile.NetworkAdapter?.NetworkAdapterId; } catch { }
        try { connectivity = profile.GetNetworkConnectivityLevel().ToString(); } catch { }
        try { isWlan = profile.IsWlanConnectionProfile; } catch { }
        try { isWwan = profile.IsWwanConnectionProfile; } catch { }

        try
        {
            var rawCap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
            capability = MapCapability(rawCap);
        }
        catch
        {
            capability = HotspotCapability.Unknown;
        }

        return new ConnectionProfileInfo
        {
            ProfileName = profileName,
            NetworkAdapterId = adapterId,
            ConnectivityLevel = connectivity,
            IsWlanConnectionProfile = isWlan,
            IsWwanConnectionProfile = isWwan,
            TetheringCapability = capability,
            IsInternetProfile = isInternetProfile
        };
    }

    internal static HotspotCapability MapCapability(TetheringCapability capability) =>
        capability switch
        {
            TetheringCapability.Enabled => HotspotCapability.Enabled,
            TetheringCapability.DisabledByGroupPolicy => HotspotCapability.DisabledByGroupPolicy,
            TetheringCapability.DisabledByHardwareLimitation => HotspotCapability.DisabledByHardwareLimitation,
            TetheringCapability.DisabledByOperator => HotspotCapability.DisabledByOperator,
            TetheringCapability.DisabledBySku => HotspotCapability.DisabledBySku,
            TetheringCapability.DisabledByRequiredAppNotInstalled => HotspotCapability.DisabledByRequiredAppNotInstalled,
            TetheringCapability.DisabledBySystemCapability => HotspotCapability.DisabledBySystemCapability,
            _ => HotspotCapability.Unknown
        };

    internal static HotspotOperationalState MapOperationalState(TetheringOperationalState state) =>
        state switch
        {
            TetheringOperationalState.On => HotspotOperationalState.On,
            TetheringOperationalState.Off => HotspotOperationalState.Off,
            TetheringOperationalState.InTransition => HotspotOperationalState.InTransition,
            _ => HotspotOperationalState.Unknown
        };

    internal static HotspotOperationStatus MapOperationStatus(TetheringOperationStatus status) =>
        status switch
        {
            TetheringOperationStatus.Success => HotspotOperationStatus.Success,
            TetheringOperationStatus.MobileBroadbandDeviceOff => HotspotOperationStatus.MobileBroadbandDeviceOff,
            TetheringOperationStatus.WiFiDeviceOff => HotspotOperationStatus.WiFiDeviceOff,
            TetheringOperationStatus.EntitlementCheckTimeout => HotspotOperationStatus.EntitlementCheckTimeout,
            TetheringOperationStatus.EntitlementCheckFailure => HotspotOperationStatus.EntitlementCheckFailure,
            TetheringOperationStatus.OperationInProgress => HotspotOperationStatus.OperationInProgress,
            TetheringOperationStatus.BluetoothDeviceOff => HotspotOperationStatus.BluetoothDeviceOff,
            TetheringOperationStatus.NetworkLimitedConnectivity => HotspotOperationStatus.NetworkLimitedConnectivity,
            _ => HotspotOperationStatus.Unknown
        };

    private sealed class WinRtTetheringManagerHandle : ITetheringManagerHandle
    {
        private readonly ConnectionProfile _winRtProfile;
        private readonly NetworkOperatorTetheringManager _manager;
        private readonly TimeSpan _pollInterval;

        public ConnectionProfileInfo Profile { get; }

        public WinRtTetheringManagerHandle(
            ConnectionProfile winRtProfile,
            ConnectionProfileInfo profileInfo,
            NetworkOperatorTetheringManager manager,
            TimeSpan pollInterval)
        {
            _winRtProfile = winRtProfile;
            Profile = profileInfo;
            _manager = manager;
            _pollInterval = pollInterval;
        }

        public HotspotOperationalState GetOperationalState()
        {
            try
            {
                return MapOperationalState(_manager.TetheringOperationalState);
            }
            catch
            {
                try
                {
                    var refreshed = NetworkOperatorTetheringManager.CreateFromConnectionProfile(_winRtProfile);
                    return MapOperationalState(refreshed.TetheringOperationalState);
                }
                catch
                {
                    return HotspotOperationalState.Unknown;
                }
            }
        }

        public int GetClientCount()
        {
            try
            {
                return checked((int)_manager.ClientCount);
            }
            catch
            {
                return 0;
            }
        }

        public int GetMaxClientCount()
        {
            try
            {
                return checked((int)_manager.MaxClientCount);
            }
            catch
            {
                return 0;
            }
        }

        public IReadOnlyList<TetheringClientInfo> GetClients()
        {
            try
            {
                var rawClients = _manager.GetTetheringClients();
                if (rawClients is null || rawClients.Count == 0)
                {
                    return Array.Empty<TetheringClientInfo>();
                }

                var list = new List<TetheringClientInfo>(rawClients.Count);
                foreach (var client in rawClients)
                {
                    if (client is null)
                    {
                        continue;
                    }

                    var hostNames = new List<string>();
                    if (client.HostNames is not null)
                    {
                        foreach (var hn in client.HostNames)
                        {
                            var text = hn?.CanonicalName ?? hn?.DisplayName ?? hn?.RawName;
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                hostNames.Add(text);
                            }
                        }
                    }

                    list.Add(new TetheringClientInfo(client.MacAddress ?? string.Empty, hostNames));
                }

                return list;
            }
            catch
            {
                return Array.Empty<TetheringClientInfo>();
            }
        }

        public async Task<HotspotOperationalState> WaitIfInTransitionAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var state = GetOperationalState();

            while (state == HotspotOperationalState.InTransition && sw.Elapsed < timeout)
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
                state = GetOperationalState();
            }

            return state;
        }

        public async Task<TetheringOperationOutcome> StartAsync(
            TimeSpan stateConfirmTimeout,
            CancellationToken cancellationToken = default)
        {
            var opResult = await _manager.StartTetheringAsync().AsTask(cancellationToken).ConfigureAwait(false);
            var status = MapOperationStatus(opResult.Status);
            var extraError = string.IsNullOrWhiteSpace(opResult.AdditionalErrorMessage)
                ? null
                : opResult.AdditionalErrorMessage.Trim();

            if (status != HotspotOperationStatus.Success)
            {
                return new TetheringOperationOutcome(status, extraError, GetOperationalState());
            }

            var finalState = await PollUntilStateAsync(HotspotOperationalState.On, stateConfirmTimeout, cancellationToken)
                .ConfigureAwait(false);

            return new TetheringOperationOutcome(status, extraError, finalState);
        }

        public async Task<TetheringOperationOutcome> StopAsync(
            TimeSpan stateConfirmTimeout,
            CancellationToken cancellationToken = default)
        {
            var opResult = await _manager.StopTetheringAsync().AsTask(cancellationToken).ConfigureAwait(false);
            var status = MapOperationStatus(opResult.Status);
            var extraError = string.IsNullOrWhiteSpace(opResult.AdditionalErrorMessage)
                ? null
                : opResult.AdditionalErrorMessage.Trim();

            if (status != HotspotOperationStatus.Success)
            {
                return new TetheringOperationOutcome(status, extraError, GetOperationalState());
            }

            var finalState = await PollUntilStateAsync(HotspotOperationalState.Off, stateConfirmTimeout, cancellationToken)
                .ConfigureAwait(false);

            return new TetheringOperationOutcome(status, extraError, finalState);
        }

        private async Task<HotspotOperationalState> PollUntilStateAsync(
            HotspotOperationalState desiredState,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var sw = Stopwatch.StartNew();
            var current = GetOperationalState();
            if (current == desiredState)
            {
                return current;
            }

            while (sw.Elapsed < timeout)
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
                current = GetOperationalState();
                if (current == desiredState)
                {
                    return current;
                }
            }

            return current;
        }
    }
}
