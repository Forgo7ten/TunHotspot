using System.Diagnostics;
using System.Net.NetworkInformation;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Diagnostics;

public sealed class DeviceCompatibilityAnalyzer : IDeviceCompatibilityAnalyzer
{
    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly TunAdapterResolver _tunResolver;
    private readonly HotspotPrivateAdapterDetector _privateDetector;
    private readonly ITetheringBackend _tetheringBackend;
    private readonly IIcsSharingBackend _icsBackend;
    private readonly ISessionStore _sessionStore;
    private readonly IConfigStore _configStore;
    private readonly Func<CancellationToken, Task<WirelessCapabilityProbe>> _wirelessProber;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _transitionWaitTimeout;
    private readonly TimeSpan _privateAdapterPollTimeout;
    private readonly TimeSpan _privateAdapterPollInterval;

    public DeviceCompatibilityAnalyzer(
        INetworkAdapterProvider adapterProvider,
        TunAdapterResolver tunResolver,
        HotspotPrivateAdapterDetector privateDetector,
        ITetheringBackend tetheringBackend,
        IIcsSharingBackend icsBackend,
        ISessionStore sessionStore,
        IConfigStore configStore,
        Func<CancellationToken, Task<WirelessCapabilityProbe>>? wirelessProber = null,
        TimeSpan? operationTimeout = null,
        TimeSpan? transitionWaitTimeout = null,
        TimeSpan? privateAdapterPollTimeout = null,
        TimeSpan? privateAdapterPollInterval = null)
    {
        _adapterProvider = adapterProvider ?? throw new ArgumentNullException(nameof(adapterProvider));
        _tunResolver = tunResolver ?? throw new ArgumentNullException(nameof(tunResolver));
        _privateDetector = privateDetector ?? throw new ArgumentNullException(nameof(privateDetector));
        _tetheringBackend = tetheringBackend ?? throw new ArgumentNullException(nameof(tetheringBackend));
        _icsBackend = icsBackend ?? throw new ArgumentNullException(nameof(icsBackend));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _wirelessProber = wirelessProber ?? WindowsDiagnosticsCollector.ProbeWirelessCapabilitiesAsync;
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(40);
        _transitionWaitTimeout = transitionWaitTimeout ?? TimeSpan.FromSeconds(5);
        _privateAdapterPollTimeout = privateAdapterPollTimeout ?? TimeSpan.FromSeconds(5);
        _privateAdapterPollInterval = privateAdapterPollInterval ?? TimeSpan.FromMilliseconds(300);
    }

    public async Task<CompatibilityAssessment> AnalyzeAsync(
        string? tunSelector = null,
        bool probeHotspot = false,
        CancellationToken cancellationToken = default)
    {
        var sessionLoad = _sessionStore.Load();
        var configLoad = _configStore.Load();
        var adapters = _adapterProvider.GetAdapters();

        var tunEval = await EvaluateTunCandidateAsync(
            adapters,
            tunSelector,
            configLoad,
            cancellationToken).ConfigureAwait(false);

        ITetheringManagerHandle? manager = null;
        if (sessionLoad.Status == SessionLoadStatus.Valid)
        {
            manager = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(sessionLoad.Session!.TunGuid, cancellationToken)
                .ConfigureAwait(false);
        }

        manager ??= _tetheringBackend.TryCreateManagerFromInternetProfile()
            ?? await TryCreateAnyOnlineAdapterManagerAsync(adapters, cancellationToken).ConfigureAwait(false);

        var initialHotspotState = manager?.GetOperationalState() ?? HotspotOperationalState.Unknown;
        if (initialHotspotState == HotspotOperationalState.InTransition && manager is not null)
        {
            initialHotspotState = await manager
                .WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken)
                .ConfigureAwait(false);
        }

        var wireless = await _wirelessProber(cancellationToken).ConfigureAwait(false);
        bool hasManagedSession = sessionLoad.Status == SessionLoadStatus.Valid;

        // Case 1: Hotspot is already On -> passive read-only inspection (never stop an already running hotspot!)
        if (initialHotspotState == HotspotOperationalState.On)
        {
            var profiles = _tetheringBackend.GetAllProfiles();
            var internetProfile = _tetheringBackend.GetInternetProfileInfo();
            var detection = _privateDetector.Detect(
                adapters,
                profiles,
                internetProfile,
                tunEval.Adapter?.Guid,
                preStartUpAdapterGuids: null);
            var visibility = _icsBackend.ProbeVisibility(adapters);

            return BuildAssessment(
                explicitTunSelector: tunSelector,
                tunEval: tunEval,
                observedHotspotState: HotspotOperationalState.On,
                usedActiveProbe: false,
                hasManagedSession: hasManagedSession,
                isElevated: _icsBackend.IsElevated,
                detection: detection,
                visibility: visibility,
                wireless: wireless);
        }

        // Case 2: Hotspot is not On and --probe-hotspot was NOT requested -> strictly passive read-only!
        if (!probeHotspot)
        {
            var visibility = _icsBackend.ProbeVisibility(adapters);
            var emptyDetection = new PrivateAdapterDetectionResult(
                PrivateAdapterDetectionStatus.NotFound,
                null,
                Array.Empty<NetworkAdapterInfo>());

            return BuildAssessment(
                explicitTunSelector: tunSelector,
                tunEval: tunEval,
                observedHotspotState: initialHotspotState,
                usedActiveProbe: false,
                hasManagedSession: hasManagedSession,
                isElevated: _icsBackend.IsElevated,
                detection: emptyDetection,
                visibility: visibility,
                wireless: wireless);
        }

        // Case 3: Hotspot is Off and --probe-hotspot WAS requested -> temporary start, poll private adapter, unconditional stop in finally!
        if (initialHotspotState != HotspotOperationalState.Off)
        {
            if (manager is null)
            {
                throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    "No active Windows ConnectionProfile is available to start a temporary Mobile Hotspot probe.",
                    ExitCode.OperationFailed,
                    "Connect to Wi-Fi or Ethernet first, then retry 'tunhotspot check --probe-hotspot'.");
            }

            throw new TunHotspotException(
                ErrorCodes.HotspotInTransition,
                $"Windows Mobile Hotspot operational state is '{initialHotspotState}' and did not settle into 'Off' or 'On'.",
                ExitCode.OperationFailed,
                "Wait a few seconds or check Windows Settings -> Mobile hotspot, then retry.");
        }

        var probeManager = await SelectProbeControlManagerAsync(adapters, tunEval.Adapter?.Guid, cancellationToken)
            .ConfigureAwait(false) ?? manager;
        if (probeManager is null)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                "No Internet ConnectionProfile is available to start a temporary Mobile Hotspot probe.",
                ExitCode.OperationFailed,
                "Connect to an upstream network first, then retry 'tunhotspot check --probe-hotspot'.");
        }

        var preStartUpGuids = adapters
            .Where(a => a.Status == OperationalStatus.Up)
            .Select(a => a.Guid)
            .ToHashSet();

        PrivateAdapterDetectionResult? probedDetection = null;
        IcsVisibilityProbe? probedVisibility = null;
        bool probeStartInvoked = false;
        Exception? bodyException = null;

        try
        {
            probeStartInvoked = true;
            var startOutcome = await probeManager.StartAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
            if (!startOutcome.IsConfirmedOn)
            {
                throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    $"Temporary hotspot probe failed to start Windows Mobile Hotspot (status='{startOutcome.Status}', finalState='{startOutcome.FinalOperationalState}').",
                    ExitCode.OperationFailed,
                    "Verify Wi-Fi is turned on and Mobile Hotspot is configured in Windows Settings.");
            }

            var sw = Stopwatch.StartNew();
            IReadOnlyList<NetworkAdapterInfo> liveAdapters;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                liveAdapters = _adapterProvider.GetAdapters();
                var liveProfiles = _tetheringBackend.GetAllProfiles();
                var liveInternet = _tetheringBackend.GetInternetProfileInfo();

                probedDetection = _privateDetector.Detect(
                    liveAdapters,
                    liveProfiles,
                    liveInternet,
                    tunEval.Adapter?.Guid,
                    preStartUpGuids);

                if (probedDetection.Status == PrivateAdapterDetectionStatus.FoundUnique ||
                    sw.Elapsed >= _privateAdapterPollTimeout)
                {
                    break;
                }

                await Task.Delay(_privateAdapterPollInterval, cancellationToken).ConfigureAwait(false);
            }

            probedVisibility = _icsBackend.ProbeVisibility(liveAdapters);
        }
        catch (Exception ex)
        {
            bodyException = ex;
            throw;
        }
        finally
        {
            if (probeStartInvoked)
            {
                try
                {
                    var stopOutcome = await probeManager.StopAsync(_operationTimeout, CancellationToken.None).ConfigureAwait(false);
                    if (!stopOutcome.IsConfirmedOff && bodyException is null)
                    {
                        throw new TunHotspotException(
                            ErrorCodes.StopFailed,
                            $"Temporary hotspot probe finished, but failed to turn Mobile Hotspot back Off (status='{stopOutcome.Status}', finalState='{stopOutcome.FinalOperationalState}').",
                            ExitCode.OperationFailed,
                            "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot.");
                    }
                }
                catch when (bodyException is not null)
                {
                    // Do not mask the primary exception after attempting rollback.
                }
            }
        }

        return BuildAssessment(
            explicitTunSelector: tunSelector,
            tunEval: tunEval,
            observedHotspotState: HotspotOperationalState.On,
            usedActiveProbe: true,
            hasManagedSession: hasManagedSession,
            isElevated: _icsBackend.IsElevated,
            detection: probedDetection!,
            visibility: probedVisibility!,
            wireless: wireless);
    }

    internal static CompatibilityAssessment BuildPassiveAssessmentFromSnapshot(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        IReadOnlyList<ConnectionProfileInfo> profiles,
        ConnectionProfileInfo? internetProfile,
        ConfigLoadResult configLoad,
        HotspotOperationalState hotspotState,
        bool hasManagedSession,
        bool isElevated,
        HotspotPrivateAdapterDetector privateDetector,
        IcsVisibilityProbe visibility,
        WirelessCapabilityProbe wireless)
    {
        var profilesByAdapterId = profiles
            .Where(p => p.NetworkAdapterId.HasValue && p.NetworkAdapterId.Value != Guid.Empty)
            .GroupBy(p => p.NetworkAdapterId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var tunEval = SelectPassiveTunCandidate(adapters, configLoad, profilesByAdapterId);
        var detection = hotspotState == HotspotOperationalState.On
            ? privateDetector.Detect(adapters, profiles, internetProfile, tunEval.Adapter?.Guid, preStartUpAdapterGuids: null)
            : new PrivateAdapterDetectionResult(PrivateAdapterDetectionStatus.NotFound, null, Array.Empty<NetworkAdapterInfo>());

        return BuildAssessment(
            explicitTunSelector: null,
            tunEval: tunEval,
            observedHotspotState: hotspotState,
            usedActiveProbe: false,
            hasManagedSession: hasManagedSession,
            isElevated: isElevated,
            detection: detection,
            visibility: visibility,
            wireless: wireless);
    }

    private async Task<TunEvaluation> EvaluateTunCandidateAsync(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        string? explicitSelector,
        ConfigLoadResult configLoad,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitSelector))
        {
            var matched = _tunResolver.MatchBySelector(adapters, explicitSelector, requireUp: false);
            var profile = await _tetheringBackend
                .FindProfileByAdapterGuidAsync(matched.Guid, cancellationToken)
                .ConfigureAwait(false);
            return new TunEvaluation(matched, matched.Guid, matched.Name, "ExplicitArgument", profile, AmbiguousCount: 0);
        }

        if (configLoad.Status == ConfigLoadStatus.Valid && configLoad.Config.DefaultTunGuid is Guid defaultGuid)
        {
            var saved = adapters.FirstOrDefault(a => a.Guid == defaultGuid);
            ConnectionProfileInfo? profile = null;
            if (saved is not null)
            {
                profile = await _tetheringBackend
                    .FindProfileByAdapterGuidAsync(saved.Guid, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new TunEvaluation(
                saved,
                defaultGuid,
                saved?.Name ?? configLoad.Config.DefaultTunDisplayName,
                "SavedDefault",
                profile,
                AmbiguousCount: 0);
        }

        var onlineTuns = adapters
            .Where(a => a.Status == OperationalStatus.Up && TunAdapterResolver.IsTunHeuristicMatch(a))
            .ToList();

        if (onlineTuns.Count == 1)
        {
            var tun = onlineTuns[0];
            var profile = await _tetheringBackend
                .FindProfileByAdapterGuidAsync(tun.Guid, cancellationToken)
                .ConfigureAwait(false);
            return new TunEvaluation(tun, tun.Guid, tun.Name, "AutoDetected", profile, AmbiguousCount: 0);
        }

        if (onlineTuns.Count > 1)
        {
            return new TunEvaluation(null, null, null, null, null, AmbiguousCount: onlineTuns.Count);
        }

        var offlineTuns = adapters.Where(TunAdapterResolver.IsTunHeuristicMatch).ToList();
        if (offlineTuns.Count == 1)
        {
            var offline = offlineTuns[0];
            return new TunEvaluation(offline, offline.Guid, offline.Name, "AutoDetectedOffline", null, AmbiguousCount: 0);
        }

        return new TunEvaluation(null, null, null, null, null, AmbiguousCount: 0);
    }

    private static TunEvaluation SelectPassiveTunCandidate(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        ConfigLoadResult configLoad,
        IReadOnlyDictionary<Guid, ConnectionProfileInfo> profilesByAdapterId)
    {
        if (configLoad.Status == ConfigLoadStatus.Valid && configLoad.Config.DefaultTunGuid is Guid defaultGuid)
        {
            var saved = adapters.FirstOrDefault(a => a.Guid == defaultGuid);
            ConnectionProfileInfo? profile = null;
            if (saved is not null)
            {
                profilesByAdapterId.TryGetValue(saved.Guid, out profile);
            }

            return new TunEvaluation(
                saved,
                defaultGuid,
                saved?.Name ?? configLoad.Config.DefaultTunDisplayName,
                "SavedDefault",
                profile,
                AmbiguousCount: 0);
        }

        var onlineTuns = adapters
            .Where(a => a.Status == OperationalStatus.Up && TunAdapterResolver.IsTunHeuristicMatch(a))
            .ToList();

        if (onlineTuns.Count == 1)
        {
            var tun = onlineTuns[0];
            profilesByAdapterId.TryGetValue(tun.Guid, out var profile);
            return new TunEvaluation(tun, tun.Guid, tun.Name, "AutoDetected", profile, AmbiguousCount: 0);
        }

        if (onlineTuns.Count > 1)
        {
            return new TunEvaluation(null, null, null, null, null, AmbiguousCount: onlineTuns.Count);
        }

        var offlineTuns = adapters.Where(TunAdapterResolver.IsTunHeuristicMatch).ToList();
        if (offlineTuns.Count == 1)
        {
            var offline = offlineTuns[0];
            return new TunEvaluation(offline, offline.Guid, offline.Name, "AutoDetectedOffline", null, AmbiguousCount: 0);
        }

        return new TunEvaluation(null, null, null, null, null, AmbiguousCount: 0);
    }

    private static CompatibilityAssessment BuildAssessment(
        string? explicitTunSelector,
        TunEvaluation tunEval,
        HotspotOperationalState observedHotspotState,
        bool usedActiveProbe,
        bool hasManagedSession,
        bool isElevated,
        PrivateAdapterDetectionResult detection,
        IcsVisibilityProbe visibility,
        WirelessCapabilityProbe wireless)
    {
        bool? tunIcsVisible = tunEval.TargetGuid.HasValue && visibility.Available
            ? visibility.IsVisible(tunEval.TargetGuid.Value)
            : null;

        bool profileMatched = tunEval.Adapter is not null &&
                              tunEval.Profile is not null &&
                              tunEval.Profile.NetworkAdapterId == tunEval.Adapter.Guid;

        var tunStatus = new TunCompatibilityStatus
        {
            Detected = tunEval.Adapter is not null,
            Guid = tunEval.TargetGuid,
            Name = tunEval.TargetName,
            Description = tunEval.Adapter?.Description,
            Status = tunEval.Adapter?.Status.ToString() ?? (tunEval.TargetGuid.HasValue ? "Missing" : null),
            ResolutionSource = tunEval.ResolutionSource,
            ProfileFound = profileMatched,
            ProfileName = profileMatched ? tunEval.Profile!.ProfileName : null,
            TetheringCapability = profileMatched ? tunEval.Profile!.TetheringCapability : null,
            IcsVisible = tunIcsVisible
        };

        bool winRtSupported = false;
        string winRtReason;

        if (tunEval.AmbiguousCount > 1)
        {
            winRtReason = $"Multiple active TUN adapters ({tunEval.AmbiguousCount}) were detected; pass '--tun <Name|Desc|GUID>' to evaluate a specific adapter.";
        }
        else if (tunEval.Adapter is null)
        {
            winRtReason = tunEval.TargetGuid.HasValue
                ? $"Configured default TUN adapter '{tunEval.TargetName ?? tunEval.TargetGuid.Value.ToString("D")}' was not found."
                : "No active VPN/TUN virtual adapter was detected. Connect your VPN/TUN client first.";
        }
        else if (tunEval.Adapter.Status != OperationalStatus.Up)
        {
            winRtReason = $"TUN adapter '{tunEval.Adapter.Name}' ({tunEval.Adapter.Guid:D}) is '{tunEval.Adapter.Status}' (must be 'Up').";
        }
        else if (!profileMatched)
        {
            winRtReason = $"TUN adapter '{tunEval.Adapter.Name}' ({tunEval.Adapter.Guid:D}) is Up, but has no matching Windows ConnectionProfile.";
        }
        else if (tunEval.Profile!.TetheringCapability != HotspotCapability.Enabled)
        {
            winRtReason = $"ConnectionProfile '{tunEval.Profile.ProfileName}' reports TetheringCapability='{tunEval.Profile.TetheringCapability}' (expected 'Enabled').";
        }
        else
        {
            winRtSupported = true;
            winRtReason = $"TUN adapter '{tunEval.Adapter.Name}' has exact ConnectionProfile '{tunEval.Profile.ProfileName}' with TetheringCapability=Enabled (no Administrator privileges required).";
        }

        var privateInterfaceStatus = new HotspotPrivateInterfaceStatus
        {
            Detected = detection.Status == PrivateAdapterDetectionStatus.FoundUnique,
            Ambiguous = detection.Status == PrivateAdapterDetectionStatus.Ambiguous,
            CandidateCount = detection.Candidates.Count,
            Guid = detection.Adapter?.Guid,
            Name = detection.Adapter?.Name,
            Description = detection.Adapter?.Description,
            IPv4Addresses = detection.Adapter?.IPv4Addresses ?? Array.Empty<string>()
        };

        HotspotScenario scenario;
        HotspotIcsVisibility icsVisibility;
        bool icsOneClickSupported = false;
        string icsReason;

        if (observedHotspotState != HotspotOperationalState.On)
        {
            scenario = HotspotScenario.UnknownWhileHotspotOff;
            icsVisibility = HotspotIcsVisibility.UnknownWhileHotspotOff;
            icsReason = "Hotspot is currently Off; private hotspot interface visibility in legacy ICS cannot be observed passively.";
        }
        else if (detection.Status == PrivateAdapterDetectionStatus.Ambiguous)
        {
            scenario = HotspotScenario.PrivateInterfaceNotDetected;
            icsVisibility = HotspotIcsVisibility.ProbeUnavailable;
            icsReason = $"Multiple wireless interfaces ({detection.Candidates.Count}) matched hotspot private criteria; cannot unambiguously classify.";
        }
        else if (detection.Status == PrivateAdapterDetectionStatus.NotFound || detection.Adapter is null)
        {
            scenario = HotspotScenario.PrivateInterfaceNotDetected;
            icsVisibility = HotspotIcsVisibility.ProbeUnavailable;
            icsReason = "Mobile Hotspot reported On, but no active hotspot private interface with a valid non-APIPA IPv4 address was detected.";
        }
        else if (!visibility.Available)
        {
            scenario = HotspotScenario.PrivateInterfaceNotDetected;
            icsVisibility = HotspotIcsVisibility.ProbeUnavailable;
            icsReason = $"Hotspot private interface '{detection.Adapter.Name}' ({detection.Adapter.Guid:D}) is active, but Network Connections visibility could not be queried ({visibility.Error}).";
        }
        else if (visibility.IsVisible(detection.Adapter.Guid))
        {
            scenario = HotspotScenario.Case1_IcsVisible;
            icsVisibility = HotspotIcsVisibility.IcsVisible;

            if (tunStatus.Detected && tunIcsVisible == false)
            {
                icsOneClickSupported = false;
                icsReason = $"Hotspot private interface '{detection.Adapter.Name}' ({detection.Adapter.Guid:D}) is visible in Network Connections (Case 1: ICS_VISIBLE), but TUN adapter '{tunStatus.Name}' is hidden from Network Connections.";
            }
            else
            {
                icsOneClickSupported = true;
                icsReason = isElevated
                    ? $"Hotspot private interface '{detection.Adapter.Name}' ({detection.Adapter.Guid:D}) is exposed in Network Connections (Case 1: ICS_VISIBLE). One-click ICS setup is ready."
                    : $"Hotspot private interface '{detection.Adapter.Name}' ({detection.Adapter.Guid:D}) is exposed in Network Connections (Case 1: ICS_VISIBLE). Run as Administrator for one-click ICS setup ('tunhotspot start --mode ics').";
            }
        }
        else
        {
            scenario = HotspotScenario.Case2_IcsHidden;
            icsVisibility = HotspotIcsVisibility.IcsHidden;
            icsOneClickSupported = false;
            var ipv4Text = detection.Adapter.IPv4Addresses.Count > 0
                ? string.Join(", ", detection.Adapter.IPv4Addresses)
                : "none";
            icsReason = $"Hotspot private interface '{detection.Adapter.Name}' ({detection.Adapter.Guid:D}, IPv4: {ipv4Text}) exists in NDIS, but is hidden from Windows Network Connections / legacy ICS (Case 2: ICS_HIDDEN).";
        }

        var tunArg = FormatTunOption(explicitTunSelector);
        RecommendedHotspotMode recommendedMode;
        string recommendedCommand;
        string? hint;

        if (winRtSupported)
        {
            recommendedMode = RecommendedHotspotMode.WinRT;
            recommendedCommand = $"tunhotspot start{tunArg}";

            hint = scenario switch
            {
                HotspotScenario.UnknownWhileHotspotOff =>
                    "Run 'tunhotspot check --probe-hotspot' or start the hotspot to verify whether 'Local Area Connection*' is exposed to legacy ICS.",
                HotspotScenario.Case1_IcsVisible =>
                    "WinRT mode is ready without Administrator privileges and is preferred even on Case 1 (ICS_VISIBLE) PCs. For legacy ICS sharing instead, run 'tunhotspot start --mode ics' as Administrator.",
                HotspotScenario.Case2_IcsHidden =>
                    "Case 2 (ICS_HIDDEN) confirmed: legacy 'Local Area Connection*' sharing is unavailable on this Wi-Fi driver, and default WinRT mode ('tunhotspot start') works directly without elevation.",
                _ => null
            };
        }
        else if (icsOneClickSupported && tunEval.Adapter?.Status == OperationalStatus.Up)
        {
            recommendedMode = RecommendedHotspotMode.ICS;
            recommendedCommand = $"tunhotspot start --mode ics{tunArg}";
            hint = isElevated
                ? "WinRT is unavailable for this TUN adapter; run the recommended '--mode ics' command to bind via legacy ICS."
                : "WinRT is unavailable for this TUN adapter; open an Administrator terminal and run 'tunhotspot start --mode ics'.";
        }
        else if (scenario == HotspotScenario.UnknownWhileHotspotOff)
        {
            recommendedMode = RecommendedHotspotMode.Unsupported;
            recommendedCommand = $"tunhotspot check --probe-hotspot{tunArg}";
            hint = "Run 'tunhotspot check --probe-hotspot' or start the hotspot to verify whether 'Local Area Connection*' is exposed to legacy ICS.";
        }
        else if (tunEval.Adapter is null || tunEval.Adapter.Status != OperationalStatus.Up)
        {
            recommendedMode = icsOneClickSupported ? RecommendedHotspotMode.ICS : RecommendedHotspotMode.Unsupported;
            recommendedCommand = icsOneClickSupported
                ? $"tunhotspot start --mode ics{tunArg}"
                : $"tunhotspot check{tunArg}";
            hint = "Start and connect your VPN/TUN client so its virtual adapter is 'Up', then re-run 'tunhotspot check'.";
        }
        else
        {
            recommendedMode = RecommendedHotspotMode.Unsupported;
            recommendedCommand = "tunhotspot diagnose";
            hint = "Neither WinRT ConnectionProfile tethering nor legacy ICS sharing is available for this TUN and Wi-Fi driver combination. Use a Wintun/TUN client mode that registers a Windows ConnectionProfile.";
        }

        bool unmanagedHotspotConflict =
            observedHotspotState == HotspotOperationalState.On &&
            !usedActiveProbe &&
            !hasManagedSession &&
            tunEval.Adapter?.Status == OperationalStatus.Up;

        return new CompatibilityAssessment
        {
            Scenario = scenario,
            IcsVisibility = icsVisibility,
            HotspotStateObserved = observedHotspotState,
            UsedActiveHotspotProbe = usedActiveProbe,
            UnmanagedHotspotConflict = unmanagedHotspotConflict,
            IsElevated = isElevated,
            VisibilityProbeSource = visibility.Source,
            WinRtSupported = winRtSupported,
            WinRtReason = winRtReason,
            IcsOneClickSupported = icsOneClickSupported,
            IcsRequiresElevation = true,
            IcsReason = icsReason,
            RecommendedMode = recommendedMode,
            RecommendedCommand = recommendedCommand,
            Hint = hint,
            Tun = tunStatus,
            HotspotPrivateInterface = privateInterfaceStatus,
            WirelessCapabilities = wireless
        };
    }

    private async Task<ITetheringManagerHandle?> SelectProbeControlManagerAsync(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        Guid? excludedTunGuid,
        CancellationToken cancellationToken)
    {
        var internetHandle = _tetheringBackend.TryCreateManagerFromInternetProfile();
        if (internetHandle is not null &&
            (!excludedTunGuid.HasValue || internetHandle.Profile.NetworkAdapterId != excludedTunGuid.Value) &&
            internetHandle.Profile.TetheringCapability == HotspotCapability.Enabled)
        {
            return internetHandle;
        }

        ITetheringManagerHandle? fallbackHandle = internetHandle;
        var orderedCandidates = adapters
            .Where(a => a.Status == OperationalStatus.Up && (!excludedTunGuid.HasValue || a.Guid != excludedTunGuid.Value))
            .OrderByDescending(a => a.IsHardwareInterface)
            .ToList();

        foreach (var candidate in orderedCandidates)
        {
            var handle = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(candidate.Guid, cancellationToken)
                .ConfigureAwait(false);

            if (handle is null)
            {
                continue;
            }

            if (handle.Profile.TetheringCapability == HotspotCapability.Enabled)
            {
                return handle;
            }

            fallbackHandle ??= handle;
        }

        return fallbackHandle;
    }

    private async Task<ITetheringManagerHandle?> TryCreateAnyOnlineAdapterManagerAsync(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        CancellationToken cancellationToken)
    {
        foreach (var adapter in adapters.Where(a => a.Status == OperationalStatus.Up))
        {
            var handle = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(adapter.Guid, cancellationToken)
                .ConfigureAwait(false);
            if (handle is not null)
            {
                return handle;
            }
        }

        return null;
    }

    private static string FormatTunOption(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return string.Empty;
        }

        var trimmed = selector.Trim();
        return trimmed.Contains(' ') ? $" --tun \"{trimmed}\"" : $" --tun {trimmed}";
    }

    private sealed record TunEvaluation(
        NetworkAdapterInfo? Adapter,
        Guid? TargetGuid,
        string? TargetName,
        string? ResolutionSource,
        ConnectionProfileInfo? Profile,
        int AmbiguousCount);
}
