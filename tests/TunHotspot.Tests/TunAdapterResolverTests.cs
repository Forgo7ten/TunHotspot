using System.Net.NetworkInformation;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;
using Xunit;

namespace TunHotspot.Tests;

public sealed class TunAdapterResolverTests
{
    private static readonly Guid MihomoGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid WireGuardGuid = Guid.Parse("22222222-3333-4444-5555-666666666666");
    private static readonly Guid WifiGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid HyperVGuid = Guid.Parse("77777777-8888-9999-aaaa-bbbbbbbbbbbb");

    private readonly TunAdapterResolver _resolver = new();

    [Theory]
    [InlineData("Mihomo")]
    [InlineData("mihomo")]
    [InlineData("Meta Tunnel")]
    [InlineData("meta tunnel")]
    [InlineData("11111111-1111-4111-8111-111111111111")]
    [InlineData("{11111111-1111-4111-8111-111111111111}")]
    public void Resolve_ExplicitSelector_MatchesNameDescriptionAndBraceGuid(string selector)
    {
        var adapters = new[]
        {
            CreateWifiAdapter(),
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Up),
            CreateTunAdapter(WireGuardGuid, "wg0", "WireGuard Tunnel", OperationalStatus.Up)
        };

        var resolved = _resolver.Resolve(adapters, selector, config: null);

        Assert.Equal(MihomoGuid, resolved.Adapter.Guid);
        Assert.Equal(TunResolutionSource.ExplicitArgument, resolved.Source);
    }

    [Fact]
    public void Resolve_ExplicitSelector_OverridesOfflineDefaultTun()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Down),
            CreateTunAdapter(WireGuardGuid, "wg0", "WireGuard Tunnel", OperationalStatus.Up)
        };
        var config = new UserConfig { DefaultTunGuid = MihomoGuid, DefaultTunDisplayName = "Mihomo" };

        var resolved = _resolver.Resolve(adapters, "wg0", config);

        Assert.Equal(WireGuardGuid, resolved.Adapter.Guid);
        Assert.Equal(TunResolutionSource.ExplicitArgument, resolved.Source);
    }

    [Fact]
    public void Resolve_ExplicitSelector_NotFound_ThrowsAdapterError()
    {
        var adapters = new[] { CreateWifiAdapter() };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, "NonExistent", null));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TunNotFound, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_ExplicitSelector_AmbiguousDescription_ThrowsAdapterError()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "tun1", "Wintun Userspace Tunnel", OperationalStatus.Up),
            CreateTunAdapter(WireGuardGuid, "tun2", "Wintun Userspace Tunnel", OperationalStatus.Up)
        };

        var ex = Assert.Throws<TunHotspotException>(() =>
            _resolver.Resolve(adapters, "Wintun Userspace Tunnel", null));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TunAmbiguous, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_ExplicitSelector_WhenDown_ThrowsTunNotUp()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Down)
        };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, "Mihomo", null));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TunNotUp, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_SavedDefaultTun_Online_SelectsSavedDefaultEvenWhenMultipleTunsExist()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Up),
            CreateTunAdapter(WireGuardGuid, "wg0", "WireGuard Tunnel", OperationalStatus.Up)
        };
        var config = new UserConfig { DefaultTunGuid = MihomoGuid, DefaultTunDisplayName = "Mihomo" };

        var resolved = _resolver.Resolve(adapters, explicitSelector: null, config);

        Assert.Equal(MihomoGuid, resolved.Adapter.Guid);
        Assert.Equal(TunResolutionSource.SavedDefault, resolved.Source);
    }

    [Fact]
    public void Resolve_SavedDefaultTun_Offline_ThrowsAndNeverFallsBackToOtherOnlineTun()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Down),
            CreateTunAdapter(WireGuardGuid, "wg0", "WireGuard Tunnel", OperationalStatus.Up)
        };
        var config = new UserConfig { DefaultTunGuid = MihomoGuid, DefaultTunDisplayName = "Mihomo" };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, null, config));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.DefaultTunUnavailable, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_SavedDefaultTun_Missing_ThrowsAndNeverFallsBack()
    {
        var adapters = new[]
        {
            CreateWifiAdapter(),
            CreateTunAdapter(WireGuardGuid, "wg0", "WireGuard Tunnel", OperationalStatus.Up)
        };
        var config = new UserConfig { DefaultTunGuid = MihomoGuid, DefaultTunDisplayName = "Mihomo" };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, null, config));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.DefaultTunUnavailable, ex.ErrorCode);
    }

    [Fact]
    public void Resolve_AutoDetect_SingleOnlineTun_IgnoresPhysicalAndNonTunVirtualAdapters()
    {
        var adapters = new[]
        {
            CreateWifiAdapter(),
            new NetworkAdapterInfo
            {
                Guid = HyperVGuid,
                Name = "vEthernet (Default Switch)",
                Description = "Hyper-V Virtual Ethernet Adapter",
                IsHardwareInterface = false,
                Status = OperationalStatus.Up
            },
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Up)
        };

        var resolved = _resolver.Resolve(adapters, null, null);

        Assert.Equal(MihomoGuid, resolved.Adapter.Guid);
        Assert.Equal(TunResolutionSource.AutoDetected, resolved.Source);
    }

    [Fact]
    public void Resolve_AutoDetect_NoOnlineTun_ThrowsAndListsOnlineVirtualAdaptersInHint()
    {
        var adapters = new[]
        {
            CreateWifiAdapter(),
            new NetworkAdapterInfo
            {
                Guid = HyperVGuid,
                Name = "vEthernet (WSL)",
                Description = "Hyper-V Virtual Ethernet Adapter",
                IsHardwareInterface = false,
                Status = OperationalStatus.Up
            }
        };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, null, null));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TunNotFound, ex.ErrorCode);
        Assert.Contains("vEthernet (WSL)", ex.Hint);
    }

    [Fact]
    public void Resolve_AutoDetect_MultipleOnlineTuns_ThrowsAmbiguous()
    {
        var adapters = new[]
        {
            CreateTunAdapter(MihomoGuid, "Mihomo", "Meta Tunnel", OperationalStatus.Up),
            CreateTunAdapter(WireGuardGuid, "singbox-tun", "sing-box Tunnel", OperationalStatus.Up)
        };

        var ex = Assert.Throws<TunHotspotException>(() => _resolver.Resolve(adapters, null, null));

        Assert.Equal(ExitCode.AdapterError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TunAmbiguous, ex.ErrorCode);
    }

    private static NetworkAdapterInfo CreateWifiAdapter() => new()
    {
        Guid = WifiGuid,
        Name = "WLAN",
        Description = "Qualcomm FastConnect 7800 Wi-Fi 7 HBS Network Adapter",
        InterfaceType = 71,
        NdisPhysicalMedium = 9,
        IsHardwareInterface = true,
        Status = OperationalStatus.Up
    };

    private static NetworkAdapterInfo CreateTunAdapter(
        Guid guid,
        string name,
        string description,
        OperationalStatus status) => new()
    {
        Guid = guid,
        Name = name,
        Description = description,
        InterfaceType = 53,
        IsHardwareInterface = false,
        Status = status,
        IsCandidateTun = true
    };
}
