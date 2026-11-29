using System.Diagnostics;
using System.Net.NetworkInformation;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Tethering;

public sealed class HotspotController
{
    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly TunAdapterResolver _tunResolver;
    private readonly HotspotPrivateAdapterDetector _privateDetector;
    private readonly ITetheringBackend _tetheringBackend;
    private readonly IIcsSharingBackend _icsBackend;
    private readonly ISessionStore _sessionStore;
    private readonly IConfigStore _configStore;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _transitionWaitTimeout;
    private readonly TimeSpan _privateAdapterPollTimeout;
    private readonly TimeSpan _privateAdapterPollInterval;

    public HotspotController(
        INetworkAdapterProvider adapterProvider,
        TunAdapterResolver tunResolver,
        ITetheringBackend tetheringBackend,
        IIcsSharingBackend icsBackend,
        HotspotPrivateAdapterDetector privateDetector,
        ISessionStore sessionStore,
        IConfigStore configStore,
        TimeSpan? operationTimeout = null,
        TimeSpan? transitionWaitTimeout = null,
        TimeSpan? privateAdapterPollTimeout = null,
        TimeSpan? privateAdapterPollInterval = null)
    {
        _adapterProvider = adapterProvider ?? throw new ArgumentNullException(nameof(adapterProvider));
        _tunResolver = tunResolver ?? throw new ArgumentNullException(nameof(tunResolver));
        _tetheringBackend = tetheringBackend ?? throw new ArgumentNullException(nameof(tetheringBackend));
        _icsBackend = icsBackend ?? throw new ArgumentNullException(nameof(icsBackend));
        _privateDetector = privateDetector ?? throw new ArgumentNullException(nameof(privateDetector));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(40);
        _transitionWaitTimeout = transitionWaitTimeout ?? TimeSpan.FromSeconds(5);
        _privateAdapterPollTimeout = privateAdapterPollTimeout ?? TimeSpan.FromSeconds(5);
        _privateAdapterPollInterval = privateAdapterPollInterval ?? TimeSpan.FromMilliseconds(300);
    }

    public async Task<StartHotspotResult> StartAsync(
        StartHotspotRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        // 1. Verify state files are not corrupted (never infer ownership or overwrite corrupted state).
        var sessionLoad = _sessionStore.Load();
        if (sessionLoad.Status == SessionLoadStatus.Corrupted)
        {
            throw new TunHotspotException(
                ErrorCodes.StateFileCorrupted,
                $"Session file '{sessionLoad.FilePath}' is corrupted or uses an unsupported schema: {sessionLoad.ErrorReason}",
                ExitCode.GeneralError,
                "Inspect the session.json file, verify hotspot status in Windows Settings, and manually remove session.json once resolved.");
        }

        var configLoad = _configStore.Load();
        if (configLoad.Status == ConfigLoadStatus.Corrupted &&
            (string.IsNullOrWhiteSpace(request.TunSelector) || request.SaveDefault))
        {
            throw new TunHotspotException(
                ErrorCodes.StateFileCorrupted,
                $"Configuration file '{configLoad.FilePath}' is corrupted or uses an unsupported schema: {configLoad.ErrorReason}",
                ExitCode.GeneralError,
                "Inspect or fix config.json before relying on or saving default TUN settings.");
        }

        // Mode = ICS: check elevation upfront before resolving or touching hotspot state.
        if (request.Mode == HotspotStartMode.Ics && !_icsBackend.IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                "Administrator privileges are required to start hotspot sharing in legacy ICS mode ('--mode ics').",
                ExitCode.CapabilityError,
                "Re-run 'tunhotspot start --mode ics' in an Administrator terminal, or use 'tunhotspot start' (WinRT mode) without elevation if your TUN has a ConnectionProfile.");
        }

        // 2. Resolve target TUN adapter.
        var adapters = _adapterProvider.GetAdapters();
        var resolvedTun = _tunResolver.Resolve(adapters, request.TunSelector, configLoad.Config);
        var tun = resolvedTun.Adapter;

        if (request.Mode == HotspotStartMode.Ics)
        {
            return await StartIcsInternalAsync(
                request,
                sessionLoad,
                resolvedTun,
                adapters,
                cancellationToken).ConfigureAwait(false);
        }

        // Mode = WinRt or Auto: evaluate WinRT eligibility first.
        var profile = await _tetheringBackend
            .FindProfileByAdapterGuidAsync(tun.Guid, cancellationToken)
            .ConfigureAwait(false);

        bool hasExactProfile = profile is not null && profile.NetworkAdapterId == tun.Guid;
        bool isWinRtCapable = hasExactProfile && profile!.TetheringCapability == HotspotCapability.Enabled;

        if (!isWinRtCapable)
        {
            if (request.Mode == HotspotStartMode.Auto && _icsBackend.IsElevated)
            {
                // Conditional ICS fallback when WinRT is unavailable and process is elevated!
                return await StartIcsInternalAsync(
                    request,
                    sessionLoad,
                    resolvedTun,
                    adapters,
                    cancellationToken).ConfigureAwait(false);
            }

            if (!hasExactProfile)
            {
                var hint = request.Mode == HotspotStartMode.Auto
                    ? "Verify the VPN/TUN client is connected, run 'tunhotspot check --probe-hotspot' to inspect compatibility, or run as Administrator ('tunhotspot start --mode ics') if your Wi-Fi driver exposes a legacy ICS hotspot interface."
                    : "Verify the VPN/TUN client is connected and assigned an IPv4 address, then run 'tunhotspot diagnose'.";

                throw new TunHotspotException(
                    ErrorCodes.ProfileNotFound,
                    $"No exact Windows ConnectionProfile was found for TUN adapter '{tun.Name}' ({tun.Guid:D}).",
                    ExitCode.CapabilityError,
                    hint);
            }

            var capHint = request.Mode == HotspotStartMode.Auto
                ? "Ensure a compatible Wi-Fi adapter is enabled, run 'tunhotspot check --probe-hotspot', or run as Administrator ('tunhotspot start --mode ics') if your Wi-Fi driver exposes a legacy ICS hotspot interface."
                : "Ensure a compatible Wi-Fi adapter is enabled and run 'tunhotspot diagnose' to inspect tethering capabilities.";

            throw new TunHotspotException(
                ErrorCodes.TetheringNotCapable,
                $"ConnectionProfile '{profile!.ProfileName}' for TUN adapter '{tun.Name}' ({tun.Guid:D}) reports tethering capability '{profile.TetheringCapability}', expected 'Enabled'.",
                ExitCode.CapabilityError,
                capHint);
        }

        return await StartWinRtInternalAsync(
            request,
            sessionLoad,
            resolvedTun,
            profile!,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<StartHotspotResult> StartWinRtInternalAsync(
        StartHotspotRequest request,
        SessionLoadResult sessionLoad,
        ResolvedTunAdapter resolvedTun,
        ConnectionProfileInfo profile,
        CancellationToken cancellationToken)
    {
        var tun = resolvedTun.Adapter;
        var manager = await _tetheringBackend
            .TryCreateManagerForAdapterAsync(tun.Guid, cancellationToken)
            .ConfigureAwait(false);

        if (manager is null || manager.Profile.NetworkAdapterId != tun.Guid)
        {
            throw new TunHotspotException(
                ErrorCodes.ProfileNotFound,
                $"Failed to initialize tethering manager for TUN adapter '{tun.Name}' ({tun.Guid:D}).",
                ExitCode.CapabilityError,
                "Run 'tunhotspot diagnose' to inspect ConnectionProfile availability.");
        }

        var currentState = manager.GetOperationalState();
        if (currentState == HotspotOperationalState.InTransition)
        {
            currentState = await manager.WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (currentState is HotspotOperationalState.InTransition or HotspotOperationalState.Unknown)
        {
            throw new TunHotspotException(
                ErrorCodes.HotspotInTransition,
                $"Windows Mobile Hotspot operational state is '{currentState}' and did not settle into 'On' or 'Off'.",
                ExitCode.OperationFailed,
                "Wait a few seconds or check Windows Settings -> Mobile hotspot, then retry.");
        }

        // Idempotent success when already ON and managed by the exact same WinRT TUN session.
        if (currentState == HotspotOperationalState.On &&
            sessionLoad.Status == SessionLoadStatus.Valid &&
            string.Equals(sessionLoad.Session!.Strategy, SessionRecord.WinRtStrategy, StringComparison.OrdinalIgnoreCase) &&
            sessionLoad.Session.TunGuid == tun.Guid)
        {
            if (request.SaveDefault)
            {
                SaveDefaultTun(tun);
            }

            return new StartHotspotResult
            {
                State = HotspotOperationalState.On,
                Strategy = SessionRecord.WinRtStrategy,
                AlreadyRunning = true,
                ForcedRestart = false,
                SavedAsDefault = request.SaveDefault,
                TunGuid = tun.Guid,
                TunAdapterName = tun.Name,
                TunDescription = tun.Description,
                ResolutionSource = resolvedTun.Source,
                ProfileName = profile.ProfileName,
                ClientCount = manager.GetClientCount(),
                SessionId = sessionLoad.Session.SessionId
            };
        }

        bool forcedRestart = false;

        if (currentState == HotspotOperationalState.On)
        {
            if (!request.Force)
            {
                var conflictMessage = sessionLoad.Status == SessionLoadStatus.Valid
                    ? $"Windows Mobile Hotspot is already ON (session strategy='{sessionLoad.Session!.Strategy}', TUN='{sessionLoad.Session.TunAdapterNameAtStart}', {sessionLoad.Session.TunGuid:D})."
                    : "Windows Mobile Hotspot is already ON and not managed by TunHotspot.";

                throw new TunHotspotException(
                    ErrorCodes.HotspotConflict,
                    conflictMessage,
                    ExitCode.HotspotConflict,
                    "Stop it in Windows Settings, or rerun with --force to restart it using the TUN adapter.");
            }

            if (sessionLoad.Status == SessionLoadStatus.Valid &&
                string.Equals(sessionLoad.Session!.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase))
            {
                _icsBackend.DisableSharing(sessionLoad.Session.TunGuid, sessionLoad.Session.PrivateAdapterGuid);
            }

            ITetheringManagerHandle? stopManager = null;
            if (sessionLoad.Status == SessionLoadStatus.Valid)
            {
                stopManager = await _tetheringBackend
                    .TryCreateManagerForAdapterAsync(sessionLoad.Session!.TunGuid, cancellationToken)
                    .ConfigureAwait(false);
            }

            stopManager ??= _tetheringBackend.TryCreateManagerFromInternetProfile() ?? manager;

            var stopOutcome = await stopManager.StopAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
            if (!stopOutcome.IsConfirmedOff)
            {
                throw new TunHotspotException(
                    ErrorCodes.StopFailed,
                    FormatOperationFailure("Failed to stop existing Mobile Hotspot during --force restart", stopOutcome),
                    ExitCode.OperationFailed,
                    "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot, then retry.");
            }

            if (sessionLoad.Status == SessionLoadStatus.Valid)
            {
                _sessionStore.Delete();
            }

            manager = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(tun.Guid, cancellationToken)
                .ConfigureAwait(false);

            if (manager is null || manager.Profile.NetworkAdapterId != tun.Guid)
            {
                throw new TunHotspotException(
                    ErrorCodes.ProfileNotFound,
                    $"Target TUN ConnectionProfile for '{tun.Name}' ({tun.Guid:D}) became unavailable after stopping the previous hotspot.",
                    ExitCode.CapabilityError,
                    "Verify the VPN/TUN client is still connected and run 'tunhotspot diagnose'.");
            }

            forcedRestart = true;
        }

        var startOutcome = await manager.StartAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
        if (!startOutcome.IsConfirmedOn)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                FormatOperationFailure("Failed to start Windows Mobile Hotspot on the selected TUN adapter", startOutcome),
                ExitCode.OperationFailed,
                "Check Windows Settings -> Mobile hotspot and run 'tunhotspot diagnose' for details.");
        }

        var newSession = new SessionRecord
        {
            SchemaVersion = SessionRecord.CurrentSchemaVersion,
            Strategy = SessionRecord.WinRtStrategy,
            SessionId = Guid.NewGuid().ToString("D"),
            TunGuid = tun.Guid,
            TunAdapterNameAtStart = tun.Name,
            ProfileNameAtStart = profile.ProfileName,
            StartedHotspot = true,
            StartedAtUtc = DateTimeOffset.UtcNow
        };

        _sessionStore.Save(newSession);

        if (request.SaveDefault)
        {
            SaveDefaultTun(tun);
        }

        return new StartHotspotResult
        {
            State = HotspotOperationalState.On,
            Strategy = SessionRecord.WinRtStrategy,
            AlreadyRunning = false,
            ForcedRestart = forcedRestart,
            SavedAsDefault = request.SaveDefault,
            TunGuid = tun.Guid,
            TunAdapterName = tun.Name,
            TunDescription = tun.Description,
            ResolutionSource = resolvedTun.Source,
            ProfileName = profile.ProfileName,
            ClientCount = manager.GetClientCount(),
            SessionId = newSession.SessionId
        };
    }

    private async Task<StartHotspotResult> StartIcsInternalAsync(
        StartHotspotRequest request,
        SessionLoadResult sessionLoad,
        ResolvedTunAdapter resolvedTun,
        IReadOnlyList<NetworkAdapterInfo> initialAdapters,
        CancellationToken cancellationToken)
    {
        if (!_icsBackend.IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                "Administrator privileges are required to configure legacy ICS sharing.",
                ExitCode.CapabilityError,
                "Re-run the command in an Administrator terminal ('tunhotspot start --mode ics').");
        }

        var tun = resolvedTun.Adapter;
        var controlManager = await SelectIcsControlManagerAsync(initialAdapters, tun.Guid, cancellationToken)
            .ConfigureAwait(false);

        if (controlManager is null)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                "No Windows ConnectionProfile is available to control Windows Mobile Hotspot for ICS setup.",
                ExitCode.OperationFailed,
                "Connect to Wi-Fi or Ethernet first so Windows Mobile Hotspot can be initialized.");
        }

        var currentState = controlManager.GetOperationalState();
        if (currentState == HotspotOperationalState.InTransition)
        {
            currentState = await controlManager
                .WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken)
                .ConfigureAwait(false);
        }

        if (currentState is HotspotOperationalState.InTransition or HotspotOperationalState.Unknown)
        {
            throw new TunHotspotException(
                ErrorCodes.HotspotInTransition,
                $"Windows Mobile Hotspot operational state is '{currentState}' and did not settle into 'On' or 'Off'.",
                ExitCode.OperationFailed,
                "Wait a few seconds or check Windows Settings -> Mobile hotspot, then retry.");
        }

        // Idempotent success when already ON with an active ICS session for the exact same TUN GUID.
        if (currentState == HotspotOperationalState.On &&
            sessionLoad.Status == SessionLoadStatus.Valid &&
            string.Equals(sessionLoad.Session!.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase) &&
            sessionLoad.Session.TunGuid == tun.Guid)
        {
            NetworkAdapterInfo? activePrivate = null;
            if (sessionLoad.Session.PrivateAdapterGuid is Guid savedPrivGuid && savedPrivGuid != Guid.Empty)
            {
                activePrivate = initialAdapters.FirstOrDefault(a =>
                    a.Guid == savedPrivGuid && a.Status == OperationalStatus.Up);
            }

            if (activePrivate is null)
            {
                var detected = _privateDetector.Detect(
                    initialAdapters,
                    _tetheringBackend.GetAllProfiles(),
                    _tetheringBackend.GetInternetProfileInfo(),
                    tun.Guid,
                    preStartUpAdapterGuids: null);

                activePrivate = detected.Adapter;
            }

            if (activePrivate is null)
            {
                throw new TunHotspotException(
                    ErrorCodes.HotspotPrivateAdapterNotFound,
                    "Hotspot is ON under an existing ICS session, but no unambiguous active hotspot private interface was found.",
                    ExitCode.OperationFailed,
                    "Rerun with '--force' to cleanly restart the hotspot and rebind ICS.");
            }

            _icsBackend.EnableSharing(
                tun.Guid,
                activePrivate.Guid,
                allowReplaceExistingPublic: true,
                forceClearExisting: request.Force);

            if (request.SaveDefault)
            {
                SaveDefaultTun(tun);
            }

            return new StartHotspotResult
            {
                State = HotspotOperationalState.On,
                Strategy = SessionRecord.IcsStrategy,
                AlreadyRunning = true,
                ForcedRestart = false,
                SavedAsDefault = request.SaveDefault,
                TunGuid = tun.Guid,
                TunAdapterName = tun.Name,
                TunDescription = tun.Description,
                ResolutionSource = resolvedTun.Source,
                ProfileName = string.Empty,
                PrivateAdapterGuid = activePrivate.Guid,
                PrivateAdapterName = activePrivate.Name,
                ClientCount = controlManager.GetClientCount(),
                SessionId = sessionLoad.Session.SessionId
            };
        }

        bool forcedRestart = false;
        IReadOnlyList<NetworkAdapterInfo> baselineAdapters = initialAdapters;

        if (currentState == HotspotOperationalState.On)
        {
            if (!request.Force)
            {
                var conflictMessage = sessionLoad.Status == SessionLoadStatus.Valid
                    ? $"Windows Mobile Hotspot is already ON (session strategy='{sessionLoad.Session!.Strategy}', TUN='{sessionLoad.Session.TunAdapterNameAtStart}', {sessionLoad.Session.TunGuid:D})."
                    : "Windows Mobile Hotspot is already ON and not managed by TunHotspot.";

                throw new TunHotspotException(
                    ErrorCodes.HotspotConflict,
                    conflictMessage,
                    ExitCode.HotspotConflict,
                    "Stop it in Windows Settings, or rerun with '--force' to restart it and bind ICS.");
            }

            if (sessionLoad.Status == SessionLoadStatus.Valid &&
                string.Equals(sessionLoad.Session!.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase))
            {
                _icsBackend.DisableSharing(sessionLoad.Session.TunGuid, sessionLoad.Session.PrivateAdapterGuid);
            }

            ITetheringManagerHandle? stopManager = null;
            if (sessionLoad.Status == SessionLoadStatus.Valid)
            {
                stopManager = await _tetheringBackend
                    .TryCreateManagerForAdapterAsync(sessionLoad.Session!.TunGuid, cancellationToken)
                    .ConfigureAwait(false);
            }

            stopManager ??= controlManager;

            var stopOutcome = await stopManager.StopAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
            if (!stopOutcome.IsConfirmedOff)
            {
                throw new TunHotspotException(
                    ErrorCodes.StopFailed,
                    FormatOperationFailure("Failed to stop existing Mobile Hotspot during --force ICS restart", stopOutcome),
                    ExitCode.OperationFailed,
                    "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot, then retry.");
            }

            if (sessionLoad.Status == SessionLoadStatus.Valid)
            {
                _sessionStore.Delete();
            }

            baselineAdapters = _adapterProvider.GetAdapters();
            var refreshedTun = baselineAdapters.FirstOrDefault(a => a.Guid == tun.Guid);
            if (refreshedTun is null || refreshedTun.Status != OperationalStatus.Up)
            {
                throw new TunHotspotException(
                    ErrorCodes.TunNotUp,
                    $"Target TUN adapter '{tun.Name}' ({tun.Guid:D}) is no longer 'Up' after stopping the previous hotspot.",
                    ExitCode.AdapterError,
                    "Verify the VPN/TUN client is still connected, then retry.");
            }

            controlManager = await SelectIcsControlManagerAsync(baselineAdapters, tun.Guid, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new TunHotspotException(
                    ErrorCodes.StartFailed,
                    "No Windows ConnectionProfile remained available to restart Mobile Hotspot.",
                    ExitCode.OperationFailed);

            forcedRestart = true;
        }

        // Snapshot Up adapters before turning hotspot On so we can pinpoint the newly created/activated hotspot interface.
        var preStartUpAdapterGuids = baselineAdapters
            .Where(a => a.Status == OperationalStatus.Up)
            .Select(a => a.Guid)
            .ToHashSet();

        var startOutcome = await controlManager.StartAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
        if (!startOutcome.IsConfirmedOn)
        {
            throw new TunHotspotException(
                ErrorCodes.StartFailed,
                FormatOperationFailure("Failed to start Windows Mobile Hotspot for ICS binding", startOutcome),
                ExitCode.OperationFailed,
                "Check Windows Settings -> Mobile hotspot and run 'tunhotspot diagnose' for details.");
        }

        // Fail-closed rollback block: if private interface detection or ICS binding fails, ALWAYS stop hotspot back to Off!
        NetworkAdapterInfo privateAdapter;
        try
        {
            privateAdapter = await WaitForUniquePrivateAdapterAsync(tun.Guid, preStartUpAdapterGuids, cancellationToken)
                .ConfigureAwait(false);

            _icsBackend.EnableSharing(
                tun.Guid,
                privateAdapter.Guid,
                allowReplaceExistingPublic: true,
                forceClearExisting: request.Force);
        }
        catch
        {
            try
            {
                await controlManager.StopAsync(_operationTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort fail-closed rollback; rethrow primary error.
            }

            throw;
        }

        var newSession = new SessionRecord
        {
            SchemaVersion = SessionRecord.CurrentSchemaVersion,
            Strategy = SessionRecord.IcsStrategy,
            SessionId = Guid.NewGuid().ToString("D"),
            TunGuid = tun.Guid,
            TunAdapterNameAtStart = tun.Name,
            ProfileNameAtStart = string.Empty,
            PrivateAdapterGuid = privateAdapter.Guid,
            PrivateAdapterNameAtStart = privateAdapter.Name,
            StartedHotspot = true,
            StartedAtUtc = DateTimeOffset.UtcNow
        };

        _sessionStore.Save(newSession);

        if (request.SaveDefault)
        {
            SaveDefaultTun(tun);
        }

        return new StartHotspotResult
        {
            State = HotspotOperationalState.On,
            Strategy = SessionRecord.IcsStrategy,
            AlreadyRunning = false,
            ForcedRestart = forcedRestart,
            SavedAsDefault = request.SaveDefault,
            TunGuid = tun.Guid,
            TunAdapterName = tun.Name,
            TunDescription = tun.Description,
            ResolutionSource = resolvedTun.Source,
            ProfileName = string.Empty,
            PrivateAdapterGuid = privateAdapter.Guid,
            PrivateAdapterName = privateAdapter.Name,
            ClientCount = controlManager.GetClientCount(),
            SessionId = newSession.SessionId
        };
    }

    private async Task<NetworkAdapterInfo> WaitForUniquePrivateAdapterAsync(
        Guid excludedTunGuid,
        IReadOnlySet<Guid> preStartUpAdapterGuids,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        PrivateAdapterDetectionResult lastResult;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var liveAdapters = _adapterProvider.GetAdapters();
            var liveProfiles = _tetheringBackend.GetAllProfiles();
            var liveInternet = _tetheringBackend.GetInternetProfileInfo();

            lastResult = _privateDetector.Detect(
                liveAdapters,
                liveProfiles,
                liveInternet,
                excludedTunGuid,
                preStartUpAdapterGuids);

            if (lastResult.Status == PrivateAdapterDetectionStatus.FoundUnique && lastResult.Adapter is not null)
            {
                return lastResult.Adapter;
            }

            if (sw.Elapsed >= _privateAdapterPollTimeout)
            {
                break;
            }

            await Task.Delay(_privateAdapterPollInterval, cancellationToken).ConfigureAwait(false);
        }

        if (lastResult.Status == PrivateAdapterDetectionStatus.Ambiguous)
        {
            var names = string.Join(", ", lastResult.Candidates.Select(c => $"'{c.Name}' ({c.Guid:D})"));
            throw new TunHotspotException(
                ErrorCodes.HotspotPrivateAdapterAmbiguous,
                $"Multiple candidate hotspot private interfaces were detected ({names}); refusing to guess ICS private target.",
                ExitCode.OperationFailed,
                "Disconnect extra virtual wireless adapters or use WinRT mode ('tunhotspot start --mode winrt').");
        }

        throw new TunHotspotException(
            ErrorCodes.HotspotPrivateAdapterNotFound,
            "Mobile Hotspot turned On, but no active hotspot private interface with a valid IPv4 address appeared within the timeout.",
            ExitCode.OperationFailed,
            "Run 'tunhotspot check --probe-hotspot' or 'tunhotspot diagnose' to inspect wireless adapter behavior.");
    }

    public async Task<StopHotspotResult> StopAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var sessionLoad = _sessionStore.Load();
        if (sessionLoad.Status == SessionLoadStatus.Corrupted)
        {
            throw new TunHotspotException(
                ErrorCodes.StateFileCorrupted,
                $"Session file '{sessionLoad.FilePath}' is corrupted or uses an unsupported schema: {sessionLoad.ErrorReason}",
                ExitCode.GeneralError,
                "Inspect session.json, check Windows Settings -> Mobile hotspot, and manually remove session.json once verified.");
        }

        // Branch 1: No valid session.json
        if (sessionLoad.Status == SessionLoadStatus.Missing)
        {
            if (!force)
            {
                var probeManager = _tetheringBackend.TryCreateManagerFromInternetProfile();
                var probeState = probeManager?.GetOperationalState();

                var msg = probeState == HotspotOperationalState.On
                    ? "Windows Mobile Hotspot is ON, but no active TunHotspot session was found."
                    : "No active TunHotspot session was found.";

                throw new TunHotspotException(
                    ErrorCodes.HotspotConflict,
                    msg,
                    ExitCode.HotspotConflict,
                    "Turn off Mobile Hotspot in Windows Settings, or rerun 'tunhotspot stop --force' to force stop any active hotspot.");
            }

            var forceManager = _tetheringBackend.TryCreateManagerFromInternetProfile()
                ?? await TryCreateAnyOnlineAdapterManagerAsync(cancellationToken).ConfigureAwait(false);

            if (forceManager is null)
            {
                throw new TunHotspotException(
                    ErrorCodes.StopFailed,
                    "No Windows ConnectionProfile is available to inspect or stop Mobile Hotspot.",
                    ExitCode.OperationFailed,
                    "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
            }

            var forceState = forceManager.GetOperationalState();
            if (forceState == HotspotOperationalState.InTransition)
            {
                forceState = await forceManager.WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken).ConfigureAwait(false);
            }

            if (forceState == HotspotOperationalState.Off)
            {
                return new StopHotspotResult
                {
                    State = HotspotOperationalState.Off,
                    WasAlreadyOff = true,
                    UsedFallbackRecovery = false,
                    Forced = true
                };
            }

            if (forceState != HotspotOperationalState.On)
            {
                throw new TunHotspotException(
                    ErrorCodes.StopFailed,
                    $"Mobile Hotspot operational state is '{forceState}' and could not be stopped.",
                    ExitCode.OperationFailed,
                    "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
            }

            var forceOutcome = await forceManager.StopAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
            if (!forceOutcome.IsConfirmedOff)
            {
                throw new TunHotspotException(
                    ErrorCodes.StopFailed,
                    FormatOperationFailure("Failed to force stop Windows Mobile Hotspot", forceOutcome),
                    ExitCode.OperationFailed,
                    "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
            }

            return new StopHotspotResult
            {
                State = HotspotOperationalState.Off,
                WasAlreadyOff = false,
                UsedFallbackRecovery = false,
                Forced = true
            };
        }

        // Branch 2: Valid session.json exists
        var session = sessionLoad.Session!;

        if (string.Equals(session.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase))
        {
            return await StopIcsSessionAsync(session, force, cancellationToken).ConfigureAwait(false);
        }

        bool usedFallback = false;

        // Path 1: Prefer original TUN ConnectionProfile.
        var sessionManager = await _tetheringBackend
            .TryCreateManagerForAdapterAsync(session.TunGuid, cancellationToken)
            .ConfigureAwait(false);

        // Path 2: TUN disappeared recovery via GetInternetConnectionProfile().
        if (sessionManager is null)
        {
            usedFallback = true;
            sessionManager = _tetheringBackend.TryCreateManagerFromInternetProfile();
        }

        if (sessionManager is null)
        {
            // Preserve session.json so ownership is not lost when Off cannot be confirmed.
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                $"Bound TUN ConnectionProfile ({session.TunGuid:D}) is unavailable and no fallback Internet ConnectionProfile could be obtained.",
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
        }

        var state = sessionManager.GetOperationalState();
        if (state == HotspotOperationalState.InTransition)
        {
            state = await sessionManager.WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (state == HotspotOperationalState.Off)
        {
            _sessionStore.Delete();
            return new StopHotspotResult
            {
                State = HotspotOperationalState.Off,
                Strategy = SessionRecord.WinRtStrategy,
                WasAlreadyOff = true,
                UsedFallbackRecovery = usedFallback,
                Forced = force,
                TunGuid = session.TunGuid,
                TunAdapterName = session.TunAdapterNameAtStart,
                SessionId = session.SessionId
            };
        }

        if (state != HotspotOperationalState.On)
        {
            // Preserve session.json because Off is not confirmed.
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                $"Mobile Hotspot operational state is '{state}' and could not be confirmed Off.",
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
        }

        var outcome = await sessionManager.StopAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsConfirmedOff)
        {
            // Preserve session.json because Off was not confirmed.
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                FormatOperationFailure("Failed to stop Windows Mobile Hotspot", outcome),
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Network & internet -> Mobile hotspot.");
        }

        _sessionStore.Delete();

        return new StopHotspotResult
        {
            State = HotspotOperationalState.Off,
            Strategy = SessionRecord.WinRtStrategy,
            WasAlreadyOff = false,
            UsedFallbackRecovery = usedFallback,
            Forced = force,
            TunGuid = session.TunGuid,
            TunAdapterName = session.TunAdapterNameAtStart,
            SessionId = session.SessionId
        };
    }

    private async Task<StopHotspotResult> StopIcsSessionAsync(
        SessionRecord session,
        bool force,
        CancellationToken cancellationToken)
    {
        if (!_icsBackend.IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                "Administrator privileges are required to disable legacy ICS sharing and stop an ICS-managed hotspot session.",
                ExitCode.CapabilityError,
                "Open an Administrator terminal and re-run 'tunhotspot stop'.");
        }

        _icsBackend.DisableSharing(session.TunGuid, session.PrivateAdapterGuid);

        var manager = _tetheringBackend.TryCreateManagerFromInternetProfile()
            ?? await TryCreateAnyOnlineAdapterManagerAsync(cancellationToken).ConfigureAwait(false);

        if (manager is null)
        {
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                "Disabled ICS sharing, but no Windows ConnectionProfile is available to verify or stop Mobile Hotspot.",
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot.");
        }

        var state = manager.GetOperationalState();
        if (state == HotspotOperationalState.InTransition)
        {
            state = await manager.WaitIfInTransitionAsync(_transitionWaitTimeout, cancellationToken).ConfigureAwait(false);
        }

        if (state == HotspotOperationalState.Off)
        {
            _sessionStore.Delete();
            return new StopHotspotResult
            {
                State = HotspotOperationalState.Off,
                Strategy = SessionRecord.IcsStrategy,
                WasAlreadyOff = true,
                UsedFallbackRecovery = false,
                DisabledIcsSharing = true,
                Forced = force,
                TunGuid = session.TunGuid,
                TunAdapterName = session.TunAdapterNameAtStart,
                PrivateAdapterGuid = session.PrivateAdapterGuid,
                SessionId = session.SessionId
            };
        }

        if (state != HotspotOperationalState.On)
        {
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                $"Disabled ICS sharing, but Mobile Hotspot state is '{state}' and could not be confirmed Off.",
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot.");
        }

        var outcome = await manager.StopAsync(_operationTimeout, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsConfirmedOff)
        {
            throw new TunHotspotException(
                ErrorCodes.StopFailed,
                FormatOperationFailure("Disabled ICS sharing, but failed to stop Windows Mobile Hotspot", outcome),
                ExitCode.OperationFailed,
                "Turn off Mobile Hotspot manually in Windows Settings -> Mobile hotspot.");
        }

        _sessionStore.Delete();

        return new StopHotspotResult
        {
            State = HotspotOperationalState.Off,
            Strategy = SessionRecord.IcsStrategy,
            WasAlreadyOff = false,
            UsedFallbackRecovery = false,
            DisabledIcsSharing = true,
            Forced = force,
            TunGuid = session.TunGuid,
            TunAdapterName = session.TunAdapterNameAtStart,
            PrivateAdapterGuid = session.PrivateAdapterGuid,
            SessionId = session.SessionId
        };
    }

    public async Task<HotspotStatusResult> GetStatusAsync(
        string? tunSelector = null,
        CancellationToken cancellationToken = default)
    {
        var sessionLoad = _sessionStore.Load();
        var configLoad = _configStore.Load();
        var adapters = _adapterProvider.GetAdapters();

        NetworkAdapterInfo? targetAdapter = null;
        Guid? targetGuid = null;
        string? targetName = null;
        string? targetDesc = null;
        bool? tunPresent = null;
        string? tunStatus = null;
        string? warning = null;

        if (sessionLoad.Status == SessionLoadStatus.Corrupted)
        {
            warning = $"Session file is corrupted: {sessionLoad.ErrorReason}";
        }
        else if (configLoad.Status == ConfigLoadStatus.Corrupted)
        {
            warning = $"Config file is corrupted: {configLoad.ErrorReason}";
        }

        if (!string.IsNullOrWhiteSpace(tunSelector))
        {
            targetAdapter = _tunResolver.MatchBySelector(adapters, tunSelector, requireUp: false);
            targetGuid = targetAdapter.Guid;
            targetName = targetAdapter.Name;
            targetDesc = targetAdapter.Description;
            tunPresent = true;
            tunStatus = targetAdapter.Status.ToString();
        }
        else if (sessionLoad.Status == SessionLoadStatus.Valid)
        {
            var session = sessionLoad.Session!;
            targetGuid = session.TunGuid;
            targetAdapter = adapters.FirstOrDefault(a => a.Guid == session.TunGuid);
            if (targetAdapter is not null)
            {
                targetName = targetAdapter.Name;
                targetDesc = targetAdapter.Description;
                tunPresent = true;
                tunStatus = targetAdapter.Status.ToString();
                if (targetAdapter.Status != OperationalStatus.Up)
                {
                    warning ??= $"Bound TUN adapter '{targetAdapter.Name}' is currently '{targetAdapter.Status}'.";
                }
            }
            else
            {
                targetName = session.TunAdapterNameAtStart;
                tunPresent = false;
                tunStatus = "Missing";
                warning ??= $"Bound TUN adapter '{session.TunAdapterNameAtStart}' ({session.TunGuid:D}) is no longer present.";
            }
        }
        else if (configLoad.Status == ConfigLoadStatus.Valid && configLoad.Config.DefaultTunGuid is Guid defaultGuid)
        {
            targetGuid = defaultGuid;
            targetAdapter = adapters.FirstOrDefault(a => a.Guid == defaultGuid);
            targetName = targetAdapter?.Name ?? configLoad.Config.DefaultTunDisplayName;
            targetDesc = targetAdapter?.Description;
            tunPresent = targetAdapter is not null;
            tunStatus = targetAdapter?.Status.ToString() ?? "Missing";
        }
        else
        {
            var candidates = adapters
                .Where(a => a.Status == OperationalStatus.Up && TunAdapterResolver.IsTunHeuristicMatch(a))
                .ToList();
            if (candidates.Count == 1)
            {
                targetAdapter = candidates[0];
                targetGuid = targetAdapter.Guid;
                targetName = targetAdapter.Name;
                targetDesc = targetAdapter.Description;
                tunPresent = true;
                tunStatus = targetAdapter.Status.ToString();
            }
        }

        ConnectionProfileInfo? targetProfile = null;
        ITetheringManagerHandle? manager = null;

        if (targetGuid.HasValue)
        {
            targetProfile = await _tetheringBackend
                .FindProfileByAdapterGuidAsync(targetGuid.Value, cancellationToken)
                .ConfigureAwait(false);
            manager = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(targetGuid.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        manager ??= _tetheringBackend.TryCreateManagerFromInternetProfile()
            ?? await TryCreateAnyOnlineAdapterManagerAsync(cancellationToken).ConfigureAwait(false);

        var state = manager?.GetOperationalState() ?? HotspotOperationalState.Unknown;
        int? clientCount = manager is not null ? manager.GetClientCount() : null;
        int? maxClients = manager is not null ? manager.GetMaxClientCount() : null;

        string ownership;
        if (sessionLoad.Status == SessionLoadStatus.Corrupted)
        {
            ownership = "SessionCorrupted";
        }
        else if (state == HotspotOperationalState.On)
        {
            ownership = sessionLoad.Status == SessionLoadStatus.Valid ? "Managed" : "Unmanaged";
            if (ownership == "Unmanaged" && targetAdapter?.Status == OperationalStatus.Up)
            {
                warning ??= $"Unmanaged Mobile Hotspot is ON while TUN adapter '{targetName}' is Up. Default Windows hotspot sharing may conflict with TUN routing or Fake-IP; run 'tunhotspot start --force' to bind hotspot upstream to TUN.";
            }
        }
        else if (sessionLoad.Status == SessionLoadStatus.Valid && state == HotspotOperationalState.Off)
        {
            ownership = "SessionStale";
            warning ??= "Hotspot is currently Off while a session.json exists; run 'tunhotspot stop' to clean up the session.";
        }
        else
        {
            ownership = "None";
        }

        return new HotspotStatusResult
        {
            State = state,
            Ownership = ownership,
            Strategy = sessionLoad.Session?.Strategy,
            ClientCount = clientCount,
            MaxClientCount = maxClients,
            TunGuid = targetGuid,
            TunAdapterName = targetName,
            TunDescription = targetDesc,
            TunAdapterPresent = tunPresent,
            TunAdapterStatus = tunStatus,
            ProfileName = targetProfile?.ProfileName ?? sessionLoad.Session?.ProfileNameAtStart,
            TetheringCapability = targetProfile?.TetheringCapability,
            PrivateAdapterGuid = sessionLoad.Session?.PrivateAdapterGuid,
            PrivateAdapterName = sessionLoad.Session?.PrivateAdapterNameAtStart,
            SessionId = sessionLoad.Session?.SessionId,
            StartedAtUtc = sessionLoad.Session?.StartedAtUtc,
            DefaultTunGuid = configLoad.Status == ConfigLoadStatus.Valid ? configLoad.Config.DefaultTunGuid : null,
            DefaultTunDisplayName = configLoad.Status == ConfigLoadStatus.Valid ? configLoad.Config.DefaultTunDisplayName : null,
            Warning = warning
        };
    }

    public async Task<HotspotClientsResult> GetClientsAsync(CancellationToken cancellationToken = default)
    {
        var sessionLoad = _sessionStore.Load();
        ITetheringManagerHandle? manager = null;

        if (sessionLoad.Status == SessionLoadStatus.Valid)
        {
            manager = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(sessionLoad.Session!.TunGuid, cancellationToken)
                .ConfigureAwait(false);
        }

        manager ??= _tetheringBackend.TryCreateManagerFromInternetProfile()
            ?? await TryCreateAnyOnlineAdapterManagerAsync(cancellationToken).ConfigureAwait(false);

        var state = manager?.GetOperationalState() ?? HotspotOperationalState.Unknown;
        var clients = state == HotspotOperationalState.On && manager is not null
            ? manager.GetClients()
            : Array.Empty<TetheringClientInfo>();

        string ownership = sessionLoad.Status switch
        {
            SessionLoadStatus.Corrupted => "SessionCorrupted",
            SessionLoadStatus.Valid when state == HotspotOperationalState.On => "Managed",
            SessionLoadStatus.Valid when state == HotspotOperationalState.Off => "SessionStale",
            _ => state == HotspotOperationalState.On ? "Unmanaged" : "None"
        };

        return new HotspotClientsResult
        {
            State = state,
            Ownership = ownership,
            ClientCount = clients.Count,
            MaxClientCount = manager?.GetMaxClientCount(),
            Clients = clients
        };
    }

    private void SaveDefaultTun(NetworkAdapterInfo tun)
    {
        _configStore.Save(new UserConfig
        {
            SchemaVersion = UserConfig.CurrentSchemaVersion,
            DefaultTunGuid = tun.Guid,
            DefaultTunDisplayName = tun.Name
        });
    }

    private async Task<ITetheringManagerHandle?> SelectIcsControlManagerAsync(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        Guid excludedTunGuid,
        CancellationToken cancellationToken)
    {
        var internetHandle = _tetheringBackend.TryCreateManagerFromInternetProfile();
        if (internetHandle is not null &&
            internetHandle.Profile.NetworkAdapterId != excludedTunGuid &&
            internetHandle.Profile.TetheringCapability == HotspotCapability.Enabled)
        {
            return internetHandle;
        }

        ITetheringManagerHandle? fallbackHandle = internetHandle;
        var orderedCandidates = adapters
            .Where(a => a.Status == OperationalStatus.Up && a.Guid != excludedTunGuid)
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

        return fallbackHandle ?? await TryCreateAnyOnlineAdapterManagerAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ITetheringManagerHandle?> TryCreateAnyOnlineAdapterManagerAsync(CancellationToken cancellationToken)
    {
        var adapters = _adapterProvider.GetAdapters();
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

    private static string FormatOperationFailure(string prefix, TetheringOperationOutcome outcome)
    {
        var detail = $"status='{outcome.Status}', finalState='{outcome.FinalOperationalState}'";
        if (!string.IsNullOrWhiteSpace(outcome.AdditionalErrorMessage))
        {
            detail += $", additionalError='{outcome.AdditionalErrorMessage}'";
        }

        return $"{prefix} ({detail}).";
    }
}
