using System.Net.NetworkInformation;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;
using Xunit;

namespace TunHotspot.Tests;

public sealed class HotspotPrivateAdapterDetectorTests
{
    private static readonly Guid TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid UpstreamWlanGuid = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid EthernetGuid = Guid.Parse("f9f88d4c-ec79-4740-9b9a-589d3700a75a");
    private static readonly Guid Wlan5GoGuid = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid HostedNetGuid = Guid.Parse("12345678-1234-4321-abcd-111122223333");
    private static readonly Guid SecondGoGuid = Guid.Parse("87654321-4321-1234-dcba-444455556666");

    private readonly HotspotPrivateAdapterDetector _detector = new();

    [Fact]
    public void Detect_SelectsUniqueWiFiDirectGoAdapter_WhileExcludingUpstreamWlanEthernetAndTun()
    {
        var adapters = new[]
        {
            CreateUpstreamWlan(),
            CreateEthernet(),
            CreateTun(),
            new NetworkAdapterInfo
            {
                Guid = Wlan5GoGuid,
                Name = "WLAN 5",
                Description = "Microsoft Wi-Fi Direct Virtual Adapter #2",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            }
        };

        // Even when TUN has taken over GetInternetConnectionProfile(), upstream WLAN still has IsWlanConnectionProfile=true!
        var tunProfile = new ConnectionProfileInfo
        {
            ProfileName = "Mihomo",
            NetworkAdapterId = TunGuid,
            ConnectivityLevel = "InternetAccess",
            IsInternetProfile = true
        };
        var wlanProfile = new ConnectionProfileInfo
        {
            ProfileName = "HomeRouter-5G",
            NetworkAdapterId = UpstreamWlanGuid,
            ConnectivityLevel = "LocalAccess",
            IsWlanConnectionProfile = true
        };
        var ethProfile = new ConnectionProfileInfo
        {
            ProfileName = "OfficeLAN",
            NetworkAdapterId = EthernetGuid,
            ConnectivityLevel = "InternetAccess"
        };

        var result = _detector.Detect(
            adapters,
            new[] { tunProfile, wlanProfile, ethProfile },
            internetProfile: tunProfile,
            excludedTunGuid: TunGuid);

        Assert.Equal(PrivateAdapterDetectionStatus.FoundUnique, result.Status);
        Assert.NotNull(result.Adapter);
        Assert.Equal(Wlan5GoGuid, result.Adapter!.Guid);
    }

    [Fact]
    public void Detect_SelectsLegacyHostedNetworkVirtualAdapter_EvenWhenInterfaceTypeIsEthernet()
    {
        var adapters = new[]
        {
            CreateUpstreamWlan(),
            CreateTun(),
            new NetworkAdapterInfo
            {
                Guid = HostedNetGuid,
                Name = "本地连接* 12",
                Description = "Microsoft Hosted Network Virtual Adapter",
                InterfaceType = 6,
                NdisPhysicalMedium = 0,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            }
        };

        var profiles = new[]
        {
            new ConnectionProfileInfo
            {
                ProfileName = "HomeWiFi",
                NetworkAdapterId = UpstreamWlanGuid,
                ConnectivityLevel = "InternetAccess",
                IsWlanConnectionProfile = true,
                IsInternetProfile = true
            }
        };

        var result = _detector.Detect(adapters, profiles, profiles[0], TunGuid);

        Assert.Equal(PrivateAdapterDetectionStatus.FoundUnique, result.Status);
        Assert.Equal(HostedNetGuid, result.Adapter!.Guid);
    }

    [Fact]
    public void Detect_IgnoresDownOrApipaOnlyAdapters()
    {
        var adapters = new[]
        {
            CreateUpstreamWlan(),
            new NetworkAdapterInfo
            {
                Guid = Wlan5GoGuid,
                Name = "WLAN 5",
                Description = "Microsoft Wi-Fi Direct Virtual Adapter",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "169.254.10.25" } // APIPA only!
            },
            new NetworkAdapterInfo
            {
                Guid = SecondGoGuid,
                Name = "WLAN 4",
                Description = "Microsoft Wi-Fi Direct Virtual Adapter #2",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                Status = OperationalStatus.Down,
                IPv4Addresses = new[] { "192.168.137.1" }
            }
        };

        var profiles = new[]
        {
            new ConnectionProfileInfo
            {
                ProfileName = "HomeWiFi",
                NetworkAdapterId = UpstreamWlanGuid,
                ConnectivityLevel = "InternetAccess",
                IsWlanConnectionProfile = true,
                IsInternetProfile = true
            }
        };

        var result = _detector.Detect(adapters, profiles, profiles[0], TunGuid);

        Assert.Equal(PrivateAdapterDetectionStatus.NotFound, result.Status);
        Assert.Null(result.Adapter);
    }

    [Fact]
    public void Detect_PrefersNewlyUpAdapterFromPreStartSnapshot_AndRejectsAmbiguousNewlyUpCandidates()
    {
        var preExistingGo = new NetworkAdapterInfo
        {
            Guid = SecondGoGuid,
            Name = "WLAN 2",
            Description = "Microsoft Wi-Fi Direct Virtual Adapter",
            InterfaceType = 71,
            NdisPhysicalMedium = 9,
            Status = OperationalStatus.Up,
            IPv4Addresses = new[] { "192.168.49.1" }
        };
        var newlyStartedHotspot = new NetworkAdapterInfo
        {
            Guid = Wlan5GoGuid,
            Name = "WLAN 5",
            Description = "Microsoft Wi-Fi Direct Virtual Adapter #2",
            InterfaceType = 71,
            NdisPhysicalMedium = 9,
            Status = OperationalStatus.Up,
            IPv4Addresses = new[] { "192.168.137.1" }
        };

        var adapters = new[] { CreateUpstreamWlan(), preExistingGo, newlyStartedHotspot };
        var profiles = new[]
        {
            new ConnectionProfileInfo
            {
                ProfileName = "HomeWiFi",
                NetworkAdapterId = UpstreamWlanGuid,
                ConnectivityLevel = "InternetAccess",
                IsWlanConnectionProfile = true,
                IsInternetProfile = true
            }
        };

        // Without snapshot -> ambiguous (2 candidates)
        var withoutSnapshot = _detector.Detect(adapters, profiles, profiles[0], TunGuid, preStartUpAdapterGuids: null);
        Assert.Equal(PrivateAdapterDetectionStatus.Ambiguous, withoutSnapshot.Status);
        Assert.Equal(2, withoutSnapshot.Candidates.Count);

        // With snapshot containing preExistingGo -> unambiguously selects newlyStartedHotspot!
        var snapshot = new HashSet<Guid> { UpstreamWlanGuid, SecondGoGuid };
        var withSnapshot = _detector.Detect(adapters, profiles, profiles[0], TunGuid, snapshot);
        Assert.Equal(PrivateAdapterDetectionStatus.FoundUnique, withSnapshot.Status);
        Assert.Equal(Wlan5GoGuid, withSnapshot.Adapter!.Guid);
    }

    private static NetworkAdapterInfo CreateUpstreamWlan() => new()
    {
        Guid = UpstreamWlanGuid,
        Name = "WLAN",
        Description = "Qualcomm FastConnect 7800 Wi-Fi 7 HBS",
        InterfaceType = 71,
        NdisPhysicalMedium = 9,
        IsHardwareInterface = true,
        Status = OperationalStatus.Up,
        IPv4Addresses = new[] { "192.168.1.50" }
    };

    private static NetworkAdapterInfo CreateEthernet() => new()
    {
        Guid = EthernetGuid,
        Name = "Ethernet",
        Description = "Intel Ethernet Controller I225-V",
        InterfaceType = 6,
        IsHardwareInterface = true,
        Status = OperationalStatus.Up,
        IPv4Addresses = new[] { "10.0.0.15" }
    };

    private static NetworkAdapterInfo CreateTun() => new()
    {
        Guid = TunGuid,
        Name = "Mihomo",
        Description = "Meta Tunnel",
        InterfaceType = 53,
        IsHardwareInterface = false,
        IsCandidateTun = true,
        Status = OperationalStatus.Up,
        IPv4Addresses = new[] { "198.18.0.1" }
    };
}
