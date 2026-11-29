using System.Net.NetworkInformation;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Diagnostics;
using TunHotspot.Core.Models;
using TunHotspot.Tests.Fakes;
using Xunit;

namespace TunHotspot.Tests;

public sealed class DeviceCompatibilityAnalyzerTests
{
    private static readonly Guid TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid PhysicalWifiGuid = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid PrivateHotspotGuid = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task AnalyzeAsync_PassiveWhenHotspotOff_NeverStartsHotspotAndHintsProbeFlag()
    {
        var h = CreateHarness(hotspotOn: false, privateIcsVisible: false, winRtCapable: true);

        var res = await h.Analyzer.AnalyzeAsync(probeHotspot: false);

        Assert.Equal(HotspotScenario.UnknownWhileHotspotOff, res.Scenario);
        Assert.Equal(HotspotIcsVisibility.UnknownWhileHotspotOff, res.IcsVisibility);
        Assert.False(res.UsedActiveHotspotProbe);
        Assert.True(res.WinRtSupported);
        Assert.False(res.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.WinRT, res.RecommendedMode);
        Assert.Equal("tunhotspot start", res.RecommendedCommand);
        Assert.Contains("--probe-hotspot", res.Hint);
        Assert.Empty(h.Backend.StartCallsByAdapterId);
        Assert.Empty(h.Backend.StopCallsByAdapterId);
    }

    [Fact]
    public async Task AnalyzeAsync_PassiveWhenHotspotOn_Case2IcsHidden_RecommendsWinRtOrUnsupported()
    {
        // Case 2a: WinRT capable -> RecommendedMode = WinRT
        var winRtHarness = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: true);
        var winRtRes = await winRtHarness.Analyzer.AnalyzeAsync(probeHotspot: false);

        Assert.Equal(HotspotScenario.Case2_IcsHidden, winRtRes.Scenario);
        Assert.Equal(HotspotIcsVisibility.IcsHidden, winRtRes.IcsVisibility);
        Assert.True(winRtRes.WinRtSupported);
        Assert.False(winRtRes.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.WinRT, winRtRes.RecommendedMode);
        Assert.Equal(PrivateHotspotGuid, winRtRes.HotspotPrivateInterface.Guid);

        // Case 2b: WinRT NOT capable + IcsHidden -> Unsupported!
        var unsupportedHarness = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: false);
        var unsupportedRes = await unsupportedHarness.Analyzer.AnalyzeAsync(probeHotspot: false);

        Assert.Equal(HotspotScenario.Case2_IcsHidden, unsupportedRes.Scenario);
        Assert.False(unsupportedRes.WinRtSupported);
        Assert.False(unsupportedRes.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.Unsupported, unsupportedRes.RecommendedMode);
    }

    [Fact]
    public async Task AnalyzeAsync_PassiveWhenHotspotOn_Case1IcsVisible_PrefersWinRtAndFallsBackToIcs()
    {
        // Case 1a: Both WinRT and ICS supported -> still prefers WinRT!
        var bothHarness = CreateHarness(hotspotOn: true, privateIcsVisible: true, winRtCapable: true);
        var bothRes = await bothHarness.Analyzer.AnalyzeAsync(probeHotspot: false);

        Assert.Equal(HotspotScenario.Case1_IcsVisible, bothRes.Scenario);
        Assert.Equal(HotspotIcsVisibility.IcsVisible, bothRes.IcsVisibility);
        Assert.True(bothRes.WinRtSupported);
        Assert.True(bothRes.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.WinRT, bothRes.RecommendedMode);

        // Case 1b: WinRT unavailable, ICS visible -> recommends ICS ('tunhotspot start --mode ics')!
        var icsOnlyHarness = CreateHarness(hotspotOn: true, privateIcsVisible: true, winRtCapable: false);
        var icsOnlyRes = await icsOnlyHarness.Analyzer.AnalyzeAsync(probeHotspot: false);

        Assert.Equal(HotspotScenario.Case1_IcsVisible, icsOnlyRes.Scenario);
        Assert.False(icsOnlyRes.WinRtSupported);
        Assert.True(icsOnlyRes.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.ICS, icsOnlyRes.RecommendedMode);
        Assert.Equal("tunhotspot start --mode ics", icsOnlyRes.RecommendedCommand);
    }

    [Fact]
    public async Task AnalyzeAsync_ActiveProbeWhenHotspotOff_StartsDetectsAndStopsHotspotCleanly()
    {
        var h = CreateHarness(hotspotOn: false, privateIcsVisible: true, winRtCapable: false);

        // Simulate private interface coming Up with IPv4 when hotspot turns On!
        h.Backend.OnStart = _ =>
        {
            h.Adapters.Adapters.Add(CreatePrivateAdapter("本地连接* 12", "Microsoft Hosted Network Virtual Adapter"));
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.On);
        };
        h.Backend.OnStop = _ =>
        {
            h.Adapters.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.Off);
        };

        var res = await h.Analyzer.AnalyzeAsync(probeHotspot: true);

        Assert.True(res.UsedActiveHotspotProbe);
        Assert.False(res.UnmanagedHotspotConflict);
        Assert.Equal(HotspotScenario.Case1_IcsVisible, res.Scenario);
        Assert.Equal(HotspotIcsVisibility.IcsVisible, res.IcsVisibility);
        Assert.True(res.IcsOneClickSupported);
        Assert.Equal(RecommendedHotspotMode.ICS, res.RecommendedMode);
        Assert.Single(h.Backend.StartCallsByAdapterId, PhysicalWifiGuid);
        Assert.Single(h.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, h.Backend.OperationalState);
    }

    [Fact]
    public async Task AnalyzeAsync_ActiveProbeWhenProbeVisibilityThrows_GuaranteesHotspotStopRollback()
    {
        var h = CreateHarness(hotspotOn: false, privateIcsVisible: false, winRtCapable: true);
        h.Backend.OnStart = _ =>
        {
            h.Adapters.Adapters.Add(CreatePrivateAdapter("WLAN 5", "Microsoft Wi-Fi Direct Virtual Adapter"));
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.On);
        };
        h.IcsBackend.OnProbeVisibility = _ => throw new InvalidOperationException("Simulated COM crash");

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Analyzer.AnalyzeAsync(probeHotspot: true));

        // Hotspot MUST be stopped back to Off in finally even though ProbeVisibility threw!
        Assert.Single(h.Backend.StartCallsByAdapterId, PhysicalWifiGuid);
        Assert.Single(h.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, h.Backend.OperationalState);
    }

    [Fact]
    public async Task AnalyzeAsync_WithProbeFlagWhenHotspotAlreadyOn_InspectsPassivelyWithoutStoppingUserHotspot()
    {
        var h = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: true);

        var res = await h.Analyzer.AnalyzeAsync(probeHotspot: true);

        Assert.False(res.UsedActiveHotspotProbe);
        Assert.True(res.UnmanagedHotspotConflict);
        Assert.Equal(HotspotScenario.Case2_IcsHidden, res.Scenario);
        Assert.Empty(h.Backend.StartCallsByAdapterId);
        Assert.Empty(h.Backend.StopCallsByAdapterId);
        Assert.Equal(HotspotOperationalState.On, h.Backend.OperationalState);
    }

    [Fact]
    public async Task AnalyzeAsync_UnmanagedHotspotConflict_ReportsTrueOnlyWhenUnmanagedHotspotIsOnAndTunIsUp()
    {
        // 1. Unmanaged hotspot On + WinRT-capable TUN Up -> conflict = true, recommends 'tunhotspot start --force'
        var unmanagedWinRt = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: true);
        var unmanagedWinRtRes = await unmanagedWinRt.Analyzer.AnalyzeAsync(probeHotspot: false);
        Assert.True(unmanagedWinRtRes.UnmanagedHotspotConflict);
        Assert.Contains("tunhotspot start --force", unmanagedWinRtRes.GetUnmanagedConflictWarning());

        // 2. Unmanaged hotspot On + WinRT unsupported & ICS supported + TUN Up -> conflict = true, recommends 'tunhotspot start --mode ics --force'
        var unmanagedIcs = CreateHarness(hotspotOn: true, privateIcsVisible: true, winRtCapable: false);
        var unmanagedIcsRes = await unmanagedIcs.Analyzer.AnalyzeAsync(probeHotspot: false);
        Assert.True(unmanagedIcsRes.UnmanagedHotspotConflict);
        Assert.Contains("tunhotspot start --mode ics --force", unmanagedIcsRes.GetUnmanagedConflictWarning());

        // 3. Managed hotspot On (valid session.json present) -> conflict = false!
        var managedHarness = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: true);
        managedHarness.SessionStore.SavedSession = new SessionRecord
        {
            SchemaVersion = 1,
            Strategy = SessionRecord.WinRtStrategy,
            SessionId = "managed-1",
            TunGuid = TunGuid,
            TunAdapterNameAtStart = "Mihomo",
            ProfileNameAtStart = "Mihomo",
            StartedHotspot = true,
            StartedAtUtc = DateTimeOffset.UtcNow
        };
        var managedRes = await managedHarness.Analyzer.AnalyzeAsync(probeHotspot: false);
        Assert.False(managedRes.UnmanagedHotspotConflict);
        Assert.Null(managedRes.GetUnmanagedConflictWarning());

        // 4. Unmanaged hotspot On, but TUN is Down -> conflict = false!
        var tunDownHarness = CreateHarness(hotspotOn: true, privateIcsVisible: false, winRtCapable: false);
        var idx = tunDownHarness.Adapters.Adapters.FindIndex(a => a.Guid == TunGuid);
        tunDownHarness.Adapters.Adapters[idx] = tunDownHarness.Adapters.Adapters[idx] with
        {
            Status = OperationalStatus.Down
        };
        var tunDownRes = await tunDownHarness.Analyzer.AnalyzeAsync(probeHotspot: false);
        Assert.False(tunDownRes.UnmanagedHotspotConflict);
    }

    private static NetworkAdapterInfo CreatePrivateAdapter(string name, string desc) => new()
    {
        Guid = PrivateHotspotGuid,
        Name = name,
        Description = desc,
        InterfaceType = 71,
        NdisPhysicalMedium = 9,
        IsHardwareInterface = false,
        Status = OperationalStatus.Up,
        IPv4Addresses = new[] { "192.168.137.1" }
    };

    private static AnalyzerHarness CreateHarness(bool hotspotOn, bool privateIcsVisible, bool winRtCapable)
    {
        var initialAdapters = new List<NetworkAdapterInfo>
        {
            new()
            {
                Guid = PhysicalWifiGuid,
                Name = "WLAN",
                Description = "Qualcomm FastConnect 7800 Wi-Fi 7 HBS",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = true,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.1.50" }
            },
            new()
            {
                Guid = TunGuid,
                Name = "Mihomo",
                Description = "Meta Tunnel",
                InterfaceType = 53,
                IsHardwareInterface = false,
                IsCandidateTun = true,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "198.18.0.1" }
            }
        };

        if (hotspotOn)
        {
            initialAdapters.Add(CreatePrivateAdapter(
                privateIcsVisible ? "本地连接* 12" : "WLAN 5",
                privateIcsVisible ? "Microsoft Hosted Network Virtual Adapter" : "Microsoft Wi-Fi Direct Virtual Adapter"));
        }

        var adapterProvider = new FakeNetworkAdapterProvider(initialAdapters.ToArray());
        var backend = new FakeTetheringBackend
        {
            OperationalState = hotspotOn ? HotspotOperationalState.On : HotspotOperationalState.Off,
            InternetProfile = new ConnectionProfileInfo
            {
                ProfileName = "HomeWiFi",
                NetworkAdapterId = PhysicalWifiGuid,
                ConnectivityLevel = "InternetAccess",
                IsWlanConnectionProfile = true,
                TetheringCapability = HotspotCapability.Enabled,
                IsInternetProfile = true
            }
        };

        if (winRtCapable)
        {
            backend.RegisterAdapterProfile(new ConnectionProfileInfo
            {
                ProfileName = "Mihomo",
                NetworkAdapterId = TunGuid,
                ConnectivityLevel = "InternetAccess",
                TetheringCapability = HotspotCapability.Enabled
            });
        }

        var icsBackend = new FakeIcsSharingBackend { IsElevated = false };
        icsBackend.VisibleAdapterGuids.Add(PhysicalWifiGuid);
        icsBackend.VisibleAdapterGuids.Add(TunGuid);
        if (privateIcsVisible)
        {
            icsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        }

        var wireless = new WirelessCapabilityProbe
        {
            Available = true,
            SoftAp = privateIcsVisible ? "Supported" : "Not supported",
            WiFiDirectDevice = "Supported",
            WiFiDirectGo = "Supported",
            ConcurrentStaAndGo = "Supported"
        };

        var sessionStore = new InMemorySessionStore();
        var analyzer = new DeviceCompatibilityAnalyzer(
            adapterProvider,
            new TunAdapterResolver(),
            new HotspotPrivateAdapterDetector(),
            backend,
            icsBackend,
            sessionStore,
            new InMemoryConfigStore(),
            wirelessProber: _ => Task.FromResult(wireless),
            operationTimeout: TimeSpan.FromSeconds(1),
            transitionWaitTimeout: TimeSpan.FromMilliseconds(30),
            privateAdapterPollTimeout: TimeSpan.FromMilliseconds(50),
            privateAdapterPollInterval: TimeSpan.FromMilliseconds(10));

        return new AnalyzerHarness(adapterProvider, backend, icsBackend, sessionStore, analyzer);
    }

    private sealed record AnalyzerHarness(
        FakeNetworkAdapterProvider Adapters,
        FakeTetheringBackend Backend,
        FakeIcsSharingBackend IcsBackend,
        InMemorySessionStore SessionStore,
        DeviceCompatibilityAnalyzer Analyzer);
}
