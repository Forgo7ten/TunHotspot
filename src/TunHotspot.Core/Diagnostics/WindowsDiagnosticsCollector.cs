using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;

namespace TunHotspot.Core.Diagnostics;

public sealed class WindowsDiagnosticsCollector : IDiagnosticsCollector
{
    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly ITetheringBackend _tetheringBackend;
    private readonly IIcsSharingBackend _icsBackend;
    private readonly HotspotPrivateAdapterDetector _privateDetector;
    private readonly ISessionStore _sessionStore;
    private readonly IConfigStore _configStore;
    private readonly StoragePaths _paths;

    public WindowsDiagnosticsCollector(
        INetworkAdapterProvider adapterProvider,
        ITetheringBackend tetheringBackend,
        IIcsSharingBackend icsBackend,
        HotspotPrivateAdapterDetector privateDetector,
        ISessionStore sessionStore,
        IConfigStore configStore,
        StoragePaths paths)
    {
        _adapterProvider = adapterProvider ?? throw new ArgumentNullException(nameof(adapterProvider));
        _tetheringBackend = tetheringBackend ?? throw new ArgumentNullException(nameof(tetheringBackend));
        _icsBackend = icsBackend ?? throw new ArgumentNullException(nameof(icsBackend));
        _privateDetector = privateDetector ?? throw new ArgumentNullException(nameof(privateDetector));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public async Task<DiagnosticReport> CollectAsync(CancellationToken cancellationToken = default)
    {
        var sessionLoad = _sessionStore.Load();
        var configLoad = _configStore.Load();
        var adapters = _adapterProvider.GetAdapters();
        var profiles = _tetheringBackend.GetAllProfiles();
        var internetProfile = _tetheringBackend.GetInternetProfileInfo();

        var profilesByAdapterId = profiles
            .Where(p => p.NetworkAdapterId.HasValue && p.NetworkAdapterId.Value != Guid.Empty)
            .GroupBy(p => p.NetworkAdapterId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var enrichedProfiles = new Dictionary<Guid, ConnectionProfileInfo>(profilesByAdapterId);
        var adapterEntries = new List<AdapterDiagnosticEntry>(adapters.Count);

        foreach (var adapter in adapters)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!enrichedProfiles.TryGetValue(adapter.Guid, out var matchedProfile) &&
                (adapter.IsCandidateTun || adapter.IsWiFi))
            {
                matchedProfile = await _tetheringBackend
                    .FindProfileByAdapterGuidAsync(adapter.Guid, cancellationToken)
                    .ConfigureAwait(false);
                if (matchedProfile is not null)
                {
                    enrichedProfiles[adapter.Guid] = matchedProfile;
                }
            }

            adapterEntries.Add(new AdapterDiagnosticEntry
            {
                Guid = adapter.Guid,
                Name = adapter.Name,
                Description = adapter.Description,
                Status = adapter.Status.ToString(),
                InterfaceIndex = adapter.InterfaceIndex,
                InterfaceType = adapter.InterfaceType,
                NdisPhysicalMedium = adapter.NdisPhysicalMedium,
                IsHardwareInterface = adapter.IsHardwareInterface,
                IsHidden = adapter.IsHidden,
                IsWiFi = adapter.IsWiFi,
                IsCandidateTun = adapter.IsCandidateTun,
                IPv4Addresses = adapter.IPv4Addresses,
                MatchedProfileName = matchedProfile?.ProfileName,
                MatchedProfileConnectivity = matchedProfile?.ConnectivityLevel,
                TetheringCapability = matchedProfile?.TetheringCapability
            });
        }

        ITetheringManagerHandle? manager = null;
        if (sessionLoad.Status == SessionLoadStatus.Valid)
        {
            manager = await _tetheringBackend
                .TryCreateManagerForAdapterAsync(sessionLoad.Session!.TunGuid, cancellationToken)
                .ConfigureAwait(false);
        }

        manager ??= _tetheringBackend.TryCreateManagerFromInternetProfile();

        var hotspotState = manager?.GetOperationalState() ?? HotspotOperationalState.Unknown;
        int? clientCount = manager?.GetClientCount();
        int? maxClientCount = manager?.GetMaxClientCount();

        var wirelessProbe = await ProbeWirelessCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        var visibilityProbe = _icsBackend.ProbeVisibility(adapters);
        var isElevated = _icsBackend.IsElevated;

        var allKnownProfiles = profiles
            .Concat(enrichedProfiles.Values)
            .GroupBy(p => (p.NetworkAdapterId, p.ProfileName))
            .Select(g => g.First())
            .ToList();

        var compatibility = DeviceCompatibilityAnalyzer.BuildPassiveAssessmentFromSnapshot(
            adapters: adapters,
            profiles: allKnownProfiles,
            internetProfile: internetProfile,
            configLoad: configLoad,
            hotspotState: hotspotState,
            hasManagedSession: sessionLoad.Status == SessionLoadStatus.Valid,
            isElevated: isElevated,
            privateDetector: _privateDetector,
            visibility: visibilityProbe,
            wireless: wirelessProbe);

        var hnetProbe = new HNetProbeResult
        {
            Available = visibilityProbe.Available,
            Source = visibilityProbe.Source,
            Connections = visibilityProbe.Connections,
            HNetError = visibilityProbe.HNetError,
            Error = visibilityProbe.Error
        };

        return new DiagnosticReport
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            OsVersion = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            IsElevated = isElevated,
            StateDirectory = _paths.StateDirectory,
            SessionStatus = sessionLoad.Status,
            ActiveSession = sessionLoad.Session,
            SessionError = sessionLoad.ErrorReason,
            ConfigStatus = configLoad.Status,
            Config = configLoad.Status == ConfigLoadStatus.Valid ? configLoad.Config : null,
            ConfigError = configLoad.ErrorReason,
            HotspotState = hotspotState,
            HotspotClientCount = clientCount,
            HotspotMaxClientCount = maxClientCount,
            InternetProfile = internetProfile,
            Profiles = profiles,
            Adapters = adapterEntries,
            WirelessCapabilities = wirelessProbe,
            HNetCfg = hnetProbe,
            Compatibility = compatibility
        };
    }

    internal static async Task<WirelessCapabilityProbe> ProbeWirelessCapabilitiesAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c \"chcp 65001 >nul && netsh wlan show wirelesscapabilities\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };

            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                var errText = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
                return new WirelessCapabilityProbe
                {
                    Available = false,
                    Error = $"netsh exited with code {process.ExitCode}: {errText}"
                };
            }

            var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var colonIdx = rawLine.IndexOf(':');
                if (colonIdx <= 0 || colonIdx >= rawLine.Length - 1)
                {
                    continue;
                }

                var key = rawLine[..colonIdx].Trim();
                var value = rawLine[(colonIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value) && !raw.ContainsKey(key))
                {
                    raw[key] = value;
                }
            }

            return new WirelessCapabilityProbe
            {
                Available = true,
                SoftAp = FindCapabilityValue(raw, "Soft AP", "软 AP"),
                WiFiDirectDevice = FindCapabilityValue(raw, "Wi-Fi Direct Device", "Wi-Fi Direct 设备"),
                WiFiDirectGo = FindCapabilityValue(raw, "Wi-Fi Direct GO", "Wi-Fi Direct GO (组所有者)", "Wi-Fi Direct 组所有者"),
                ConcurrentStaAndGo = FindCapabilityValue(raw, "Concurrent STA and GO", "并发 STA 和 GO", "同时支持 STA 和 GO"),
                RawCapabilities = raw
            };
        }
        catch (Exception ex)
        {
            return new WirelessCapabilityProbe
            {
                Available = false,
                Error = ex.Message
            };
        }
    }

    private static string? FindCapabilityValue(IReadOnlyDictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var exact))
            {
                return exact;
            }
        }

        foreach (var kvp in map)
        {
            foreach (var key in keys)
            {
                if (kvp.Key.Contains(key, StringComparison.OrdinalIgnoreCase))
                {
                    return kvp.Value;
                }
            }
        }

        return null;
    }
}
