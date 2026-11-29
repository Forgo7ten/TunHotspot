using System.Net.NetworkInformation;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;
using TunHotspot.Tests.Fakes;
using Xunit;

namespace TunHotspot.Tests;

public sealed class HotspotControllerTests
{
    private static readonly Guid TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SecondTunGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid PhysicalWifiGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid PrivateHotspotGuid = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid VmnetGuid = Guid.Parse("44444444-4444-4444-8444-444444444444");

    [Fact]
    public async Task StartAsync_WhenOffAndCapable_StartsHotspotWritesSessionAndSavesDefault()
    {
        var ctx = CreateContext();

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest
        {
            SaveDefault = true
        });

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.Equal("WinRT", result.Strategy);
        Assert.False(result.AlreadyRunning);
        Assert.False(result.ForcedRestart);
        Assert.True(result.SavedAsDefault);
        Assert.Equal(TunGuid, result.TunGuid);
        Assert.Single(ctx.Backend.StartCallsByAdapterId, TunGuid);
        Assert.NotNull(ctx.SessionStore.SavedSession);
        Assert.Equal("WinRT", ctx.SessionStore.SavedSession!.Strategy);
        Assert.Equal(TunGuid, ctx.SessionStore.SavedSession.TunGuid);
        Assert.Equal(TunGuid, ctx.ConfigStore.SavedConfig?.DefaultTunGuid);
    }

    [Fact]
    public async Task StartAsync_NeverFallsBackToPhysicalProfile_EvenWithForce()
    {
        var ctx = CreateContext();
        ctx.Backend.RemoveAdapterProfile(TunGuid); // TUN has NO profile, not elevated -> must NOT start physical hotspot!

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Force = true }));

        Assert.Equal(ExitCode.CapabilityError, ex.ExitCode);
        Assert.Equal(ErrorCodes.ProfileNotFound, ex.ErrorCode);
        Assert.Contains("--mode ics", ex.Hint);
        Assert.Empty(ctx.Backend.StartCallsByAdapterId);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_WhenCapabilityDisabled_FailsWithCapabilityErrorEvenWithForce()
    {
        var ctx = CreateContext();
        ctx.Backend.RegisterAdapterProfile(new ConnectionProfileInfo
        {
            ProfileName = "Mihomo",
            NetworkAdapterId = TunGuid,
            ConnectivityLevel = "InternetAccess",
            TetheringCapability = HotspotCapability.DisabledByHardwareLimitation
        });

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Force = true }));

        Assert.Equal(ExitCode.CapabilityError, ex.ExitCode);
        Assert.Equal(ErrorCodes.TetheringNotCapable, ex.ErrorCode);
        Assert.Empty(ctx.Backend.StartCallsByAdapterId);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_AutoMode_PrefersWinRtEvenWhenElevatedAndIcsVisible()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest
        {
            Mode = HotspotStartMode.Auto
        });

        Assert.Equal("WinRT", result.Strategy);
        Assert.Single(ctx.Backend.StartCallsByAdapterId, TunGuid);
        Assert.Empty(ctx.IcsBackend.EnableCalls);
    }

    [Fact]
    public async Task StartAsync_AutoMode_WhenWinRtUnavailableAndElevated_FallsBackToIcsAndBindsBothInterfaces()
    {
        var ctx = CreateContext();
        ctx.Backend.RemoveAdapterProfile(TunGuid);
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        WireHotspotPrivateInterfaceLifecycle(ctx, "本地连接* 12");

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest
        {
            Mode = HotspotStartMode.Auto
        });

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.Equal("ICS", result.Strategy);
        Assert.Equal(PrivateHotspotGuid, result.PrivateAdapterGuid);
        Assert.Single(ctx.IcsBackend.EnableCalls);
        Assert.Equal((TunGuid, PrivateHotspotGuid, true, false), ctx.IcsBackend.EnableCalls[0]);
        Assert.NotNull(ctx.SessionStore.SavedSession);
        Assert.Equal("ICS", ctx.SessionStore.SavedSession!.Strategy);
        Assert.Equal(PrivateHotspotGuid, ctx.SessionStore.SavedSession.PrivateAdapterGuid);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WithoutElevation_ThrowsElevationRequiredWithoutTouchingHotspot()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = false;

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics }));

        Assert.Equal(ExitCode.CapabilityError, ex.ExitCode);
        Assert.Equal(ErrorCodes.ElevationRequired, ex.ErrorCode);
        Assert.Empty(ctx.Backend.StartCallsByAdapterId);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WhenPrivateInterfaceHidden_RollsBackHotspotToOffAndDoesNotSaveSession()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        // PrivateHotspotGuid is NOT added to VisibleAdapterGuids -> Case 2: IcsHidden!
        WireHotspotPrivateInterfaceLifecycle(ctx, "WLAN 5");

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics }));

        Assert.Equal(ExitCode.CapabilityError, ex.ExitCode);
        Assert.Equal(ErrorCodes.IcsInterfaceNotVisible, ex.ErrorCode);
        // Fail-closed invariant: hotspot MUST be stopped back to Off!
        Assert.Single(ctx.Backend.StartCallsByAdapterId, PhysicalWifiGuid);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, ctx.Backend.OperationalState);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WhenEnableSharingFails_RollsBackHotspotToOff()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        WireHotspotPrivateInterfaceLifecycle(ctx, "本地连接* 12");
        ctx.IcsBackend.OnEnableSharing = (_, _, _, _) => throw new TunHotspotException(
            ErrorCodes.StartFailed,
            "SharedAccess service failed.",
            ExitCode.OperationFailed);

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics }));

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.Equal(ErrorCodes.StartFailed, ex.ErrorCode);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, ctx.Backend.OperationalState);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WhenNoPrivateAdapterAppears_RollsBackHotspotToOff()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        // OnStart turns hotspot On, but no private wireless interface with IPv4 appears!

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics }));

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.Equal(ErrorCodes.HotspotPrivateAdapterNotFound, ex.ErrorCode);
        Assert.Single(ctx.Backend.StartCallsByAdapterId, PhysicalWifiGuid);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, ctx.Backend.OperationalState);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WithoutForce_WhenWindowsAutoPopulatesPhysicalPublicAndHotspotPrivate_PreservesPrivateAndSwitchesPublicToTun()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        ctx.IcsBackend.ConnectionNamesByGuid[PhysicalWifiGuid] = "WLAN";
        ctx.IcsBackend.ConnectionNamesByGuid[TunGuid] = "Mihomo";
        ctx.IcsBackend.ConnectionNamesByGuid[PrivateHotspotGuid] = "本地连接* 12";

        // Simulate real Case1_IcsVisible icssvc behavior: turning Mobile Hotspot Off -> On
        // automatically enables PhysicalWifi = Public (0) and PrivateHotspot = Private (1).
        ctx.Backend.OnStart = _ =>
        {
            ctx.AdapterProvider.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            ctx.AdapterProvider.Adapters.Add(new NetworkAdapterInfo
            {
                Guid = PrivateHotspotGuid,
                Name = "本地连接* 12",
                Description = "Microsoft Hosted Network Virtual Adapter",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            });
            ctx.IcsBackend.ActiveSharedRolesByGuid[PhysicalWifiGuid] = 0;
            ctx.IcsBackend.ActiveSharedRolesByGuid[PrivateHotspotGuid] = 1;
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.On);
        };

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest
        {
            Mode = HotspotStartMode.Ics,
            Force = false
        });

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.Equal(SessionRecord.IcsStrategy, result.Strategy);
        Assert.Equal(0, ctx.IcsBackend.ActiveSharedRolesByGuid[TunGuid]);
        Assert.Equal(1, ctx.IcsBackend.ActiveSharedRolesByGuid[PrivateHotspotGuid]);
        Assert.False(ctx.IcsBackend.ActiveSharedRolesByGuid.ContainsKey(PhysicalWifiGuid));

        // Minimal-diff invariant: PrivateHotspotGuid was ALREADY Private (1), so it MUST NOT be bounced!
        Assert.DoesNotContain(PrivateHotspotGuid, ctx.IcsBackend.AdapterDisableHistory);
        Assert.DoesNotContain((PrivateHotspotGuid, 1), ctx.IcsBackend.AdapterEnableHistory);
        Assert.Single(ctx.IcsBackend.AdapterDisableHistory, PhysicalWifiGuid);
        Assert.Single(ctx.IcsBackend.AdapterEnableHistory, (TunGuid, 0));
    }

    [Fact]
    public async Task StartAsync_IcsMode_WhenUnrelatedPrivateIcsConflictExists_FailsWithoutForceAndClearsWithForce()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        ctx.IcsBackend.VisibleAdapterGuids.Add(SecondTunGuid);
        ctx.IcsBackend.VisibleAdapterGuids.Add(VmnetGuid);
        ctx.IcsBackend.ConnectionNamesByGuid[VmnetGuid] = "VMware Network Adapter VMnet8";
        ctx.IcsBackend.ActiveSharedRolesByGuid[SecondTunGuid] = 0; // Public
        ctx.IcsBackend.ActiveSharedRolesByGuid[VmnetGuid] = 1;     // Third-party Private ICS (e.g. VMnet8)
        WireHotspotPrivateInterfaceLifecycle(ctx, "本地连接* 12");

        // Without --force -> MUST throw HotspotConflict (ExitCode 4), preserve VMnet8 ICS, and roll back hotspot to Off!
        var conflictEx = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics, Force = false }));

        Assert.Equal(ExitCode.HotspotConflict, conflictEx.ExitCode);
        Assert.Equal(ErrorCodes.HotspotConflict, conflictEx.ErrorCode);
        Assert.Contains("VMnet8", conflictEx.Message);
        Assert.Equal(HotspotOperationalState.Off, ctx.Backend.OperationalState);
        Assert.Equal(0, ctx.IcsBackend.ActiveSharedRolesByGuid[SecondTunGuid]);
        Assert.Equal(1, ctx.IcsBackend.ActiveSharedRolesByGuid[VmnetGuid]);
        Assert.Empty(ctx.IcsBackend.AdapterDisableHistory);

        // With --force -> clears existing sharing and binds TunGuid (Public=0) + PrivateHotspotGuid (Private=1)!
        var okRes = await ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics, Force = true });

        Assert.Equal(HotspotOperationalState.On, okRes.State);
        Assert.Equal("ICS", okRes.Strategy);
        Assert.False(ctx.IcsBackend.ActiveSharedRolesByGuid.ContainsKey(SecondTunGuid));
        Assert.False(ctx.IcsBackend.ActiveSharedRolesByGuid.ContainsKey(VmnetGuid));
        Assert.Equal(0, ctx.IcsBackend.ActiveSharedRolesByGuid[TunGuid]);
        Assert.Equal(1, ctx.IcsBackend.ActiveSharedRolesByGuid[PrivateHotspotGuid]);
    }

    [Fact]
    public async Task StartAsync_IcsMode_WhenReadBackVerificationFails_RestoresIcsSnapshotAndRollsBackHotspotToOff()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        ctx.IcsBackend.VisibleAdapterGuids.Add(VmnetGuid);
        ctx.IcsBackend.ActiveSharedRolesByGuid[PhysicalWifiGuid] = 0;
        ctx.IcsBackend.ActiveSharedRolesByGuid[VmnetGuid] = 1;

        // Simulate SharedAccess silently failing to persist EnableSharing(0) on TunGuid during read-back verification!
        ctx.IcsBackend.SilentEnablePersistenceFailureGuids.Add(TunGuid);
        WireHotspotPrivateInterfaceLifecycle(ctx, "本地连接* 12");

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Mode = HotspotStartMode.Ics, Force = true }));

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.Equal(ErrorCodes.StartFailed, ex.ErrorCode);
        Assert.Contains("read-back verification", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 1. Pre-mutation ICS snapshot (PhysicalWifi=Public, Vmnet=Private) MUST be restored!
        Assert.False(ctx.IcsBackend.ActiveSharedRolesByGuid.ContainsKey(TunGuid));
        Assert.False(ctx.IcsBackend.ActiveSharedRolesByGuid.ContainsKey(PrivateHotspotGuid));
        Assert.Equal(0, ctx.IcsBackend.ActiveSharedRolesByGuid[PhysicalWifiGuid]);
        Assert.Equal(1, ctx.IcsBackend.ActiveSharedRolesByGuid[VmnetGuid]);

        // 2. Mobile Hotspot MUST be stopped back to Off and session.json MUST NOT be written!
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Equal(HotspotOperationalState.Off, ctx.Backend.OperationalState);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public void EnableSharing_WhenAllowReplaceExistingPublicIsFalse_RejectsOtherPublicShareWithoutForce()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;
        ctx.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        ctx.IcsBackend.ActiveSharedRolesByGuid[PhysicalWifiGuid] = 0;

        var ex = Assert.Throws<TunHotspotException>(() =>
            ctx.IcsBackend.EnableSharing(
                TunGuid,
                PrivateHotspotGuid,
                allowReplaceExistingPublic: false,
                forceClearExisting: false));

        Assert.Equal(ExitCode.HotspotConflict, ex.ExitCode);
        Assert.Equal(ErrorCodes.HotspotConflict, ex.ErrorCode);
        Assert.Equal(0, ctx.IcsBackend.ActiveSharedRolesByGuid[PhysicalWifiGuid]);
    }

    [Fact]
    public async Task StopAsync_WithIcsSession_RequiresElevationDisablesSharingStopsHotspotAndDeletesSession()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.IcsBackend.ActiveSharedRolesByGuid[TunGuid] = 0;
        ctx.IcsBackend.ActiveSharedRolesByGuid[PrivateHotspotGuid] = 1;
        ctx.SessionStore.SavedSession = new SessionRecord
        {
            SchemaVersion = 1,
            Strategy = "ICS",
            SessionId = "ics-session-1",
            TunGuid = TunGuid,
            TunAdapterNameAtStart = "Mihomo",
            PrivateAdapterGuid = PrivateHotspotGuid,
            PrivateAdapterNameAtStart = "本地连接* 12",
            StartedHotspot = true,
            StartedAtUtc = DateTimeOffset.UtcNow
        };

        // 1. Non-elevated stop MUST fail with ElevationRequired and preserve session.json!
        ctx.IcsBackend.IsElevated = false;
        var unprivEx = await Assert.ThrowsAsync<TunHotspotException>(() => ctx.Controller.StopAsync());
        Assert.Equal(ExitCode.CapabilityError, unprivEx.ExitCode);
        Assert.Equal(ErrorCodes.ElevationRequired, unprivEx.ErrorCode);
        Assert.NotNull(ctx.SessionStore.SavedSession);
        Assert.Equal(HotspotOperationalState.On, ctx.Backend.OperationalState);

        // 2. Elevated stop disables ICS sharing, stops hotspot, and deletes session.json!
        ctx.IcsBackend.IsElevated = true;
        var stopRes = await ctx.Controller.StopAsync();

        Assert.Equal(HotspotOperationalState.Off, stopRes.State);
        Assert.Equal("ICS", stopRes.Strategy);
        Assert.True(stopRes.DisabledIcsSharing);
        Assert.Single(ctx.IcsBackend.DisableCalls, (TunGuid, (Guid?)PrivateHotspotGuid));
        Assert.Empty(ctx.IcsBackend.ActiveSharedRolesByGuid);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_WhenAlreadyRunningWithMatchingSession_ReturnsIdempotentSuccess()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = new SessionRecord
        {
            SessionId = "existing-session-id",
            Strategy = "WinRT",
            TunGuid = TunGuid,
            TunAdapterNameAtStart = "Mihomo",
            ProfileNameAtStart = "Mihomo",
            StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
        };

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest { SaveDefault = true });

        Assert.True(result.AlreadyRunning);
        Assert.Equal("existing-session-id", result.SessionId);
        Assert.Empty(ctx.Backend.StartCallsByAdapterId);
        Assert.Equal(0, ctx.SessionStore.SaveCount);
        Assert.Equal(TunGuid, ctx.ConfigStore.SavedConfig?.DefaultTunGuid);
    }

    [Fact]
    public async Task StartAsync_WhenUnmanagedHotspotIsOn_WithoutForce_ThrowsConflict()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Force = false }));

        Assert.Equal(ExitCode.HotspotConflict, ex.ExitCode);
        Assert.Equal(ErrorCodes.HotspotConflict, ex.ErrorCode);
        Assert.Empty(ctx.Backend.StartCallsByAdapterId);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_WhenManagedOnDifferentTun_WithoutForce_ThrowsConflict()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = new SessionRecord
        {
            SessionId = "other-session",
            Strategy = "WinRT",
            TunGuid = SecondTunGuid,
            TunAdapterNameAtStart = "wg0",
            ProfileNameAtStart = "wg0",
            StartedAtUtc = DateTimeOffset.UtcNow
        };

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { TunSelector = "Mihomo", Force = false }));

        Assert.Equal(ExitCode.HotspotConflict, ex.ExitCode);
        Assert.Equal(ErrorCodes.HotspotConflict, ex.ErrorCode);
    }

    [Fact]
    public async Task StartAsync_WithForce_StopsUnmanagedHotspotThenRestartsOnTun()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest { Force = true });

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.True(result.ForcedRestart);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Single(ctx.Backend.StartCallsByAdapterId, TunGuid);
        Assert.NotNull(ctx.SessionStore.SavedSession);
        Assert.Equal(TunGuid, ctx.SessionStore.SavedSession!.TunGuid);
    }

    [Fact]
    public async Task StartAsync_WhenWinRtStartFailsOrDoesNotReachOn_DoesNotWriteSession()
    {
        var ctx = CreateContext();
        ctx.Backend.OnStart = _ => new TetheringOperationOutcome(
            HotspotOperationStatus.WiFiDeviceOff,
            "Wi-Fi radio is turned off.",
            HotspotOperationalState.Off);

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest()));

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.Equal(ErrorCodes.StartFailed, ex.ErrorCode);
        Assert.Contains("Wi-Fi radio is turned off", ex.Message);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StartAsync_WhenInTransitionSettlesToOff_Succeeds()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.InTransition;
        ctx.Backend.SettledStateAfterTransition = HotspotOperationalState.Off;

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest());

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.NotNull(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StopAsync_WithValidSessionAndTunPresent_StopsAndDeletesSession()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = CreateValidSession();

        var result = await ctx.Controller.StopAsync();

        Assert.Equal(HotspotOperationalState.Off, result.State);
        Assert.False(result.UsedFallbackRecovery);
        Assert.False(result.WasAlreadyOff);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, TunGuid);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StopAsync_WhenTunDisappearedAndHotspotStillOn_RecoversViaInternetProfileAndDeletesSession()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = CreateValidSession();

        // Simulate VPN exit: remove TUN adapter and its ConnectionProfile
        ctx.AdapterProvider.Adapters.RemoveAll(a => a.Guid == TunGuid);
        ctx.Backend.RemoveAdapterProfile(TunGuid);

        var result = await ctx.Controller.StopAsync();

        Assert.Equal(HotspotOperationalState.Off, result.State);
        Assert.True(result.UsedFallbackRecovery);
        Assert.False(result.WasAlreadyOff);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StopAsync_WhenTunDisappearedAndHotspotAlreadyOff_CleansUpSession()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.Off;
        ctx.SessionStore.SavedSession = CreateValidSession();
        ctx.Backend.RemoveAdapterProfile(TunGuid);

        var result = await ctx.Controller.StopAsync();

        Assert.Equal(HotspotOperationalState.Off, result.State);
        Assert.True(result.UsedFallbackRecovery);
        Assert.True(result.WasAlreadyOff);
        Assert.Empty(ctx.Backend.StopCallsByAdapterId);
        Assert.Null(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StopAsync_WhenNoProfileAvailableOrStopFails_PreservesSessionFile()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = CreateValidSession();
        ctx.Backend.RemoveAdapterProfile(TunGuid);
        ctx.Backend.InternetProfile = null; // Neither TUN nor Internet profile available

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() => ctx.Controller.StopAsync());

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.Equal(ErrorCodes.StopFailed, ex.ErrorCode);
        Assert.NotNull(ctx.SessionStore.SavedSession);
        Assert.Equal(0, ctx.SessionStore.DeleteCount);
    }

    [Fact]
    public async Task StopAsync_WhenStopDoesNotConfirmOff_PreservesSessionFile()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.SessionStore.SavedSession = CreateValidSession();
        ctx.Backend.OnStop = _ => new TetheringOperationOutcome(
            HotspotOperationStatus.Success,
            null,
            HotspotOperationalState.InTransition);

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() => ctx.Controller.StopAsync());

        Assert.Equal(ExitCode.OperationFailed, ex.ExitCode);
        Assert.NotNull(ctx.SessionStore.SavedSession);
    }

    [Fact]
    public async Task StopAsync_WithoutSession_WithoutForce_RefusesWithHotspotConflict()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;

        var ex = await Assert.ThrowsAsync<TunHotspotException>(() => ctx.Controller.StopAsync(force: false));

        Assert.Equal(ExitCode.HotspotConflict, ex.ExitCode);
        Assert.Equal(ErrorCodes.HotspotConflict, ex.ErrorCode);
        Assert.Empty(ctx.Backend.StopCallsByAdapterId);
    }

    [Fact]
    public async Task StopAsync_WithoutSession_WithForce_StopsUnmanagedHotspot()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;

        var result = await ctx.Controller.StopAsync(force: true);

        Assert.Equal(HotspotOperationalState.Off, result.State);
        Assert.True(result.Forced);
        Assert.Single(ctx.Backend.StopCallsByAdapterId, PhysicalWifiGuid);
    }

    [Fact]
    public async Task StartAndStop_WhenSessionCorrupted_RefuseAndPreserveFile()
    {
        var ctx = CreateContext();
        ctx.SessionStore.CorruptedReason = "Unsupported schemaVersion 99";

        var startEx = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StartAsync(new StartHotspotRequest { Force = true }));
        var stopEx = await Assert.ThrowsAsync<TunHotspotException>(() =>
            ctx.Controller.StopAsync(force: true));

        Assert.Equal(ExitCode.GeneralError, startEx.ExitCode);
        Assert.Equal(ErrorCodes.StateFileCorrupted, startEx.ErrorCode);
        Assert.Equal(ExitCode.GeneralError, stopEx.ExitCode);
        Assert.Equal(ErrorCodes.StateFileCorrupted, stopEx.ErrorCode);
        Assert.Equal(0, ctx.SessionStore.DeleteCount);
        Assert.Equal(0, ctx.SessionStore.SaveCount);
    }

    [Fact]
    public async Task StatusAndClients_ReadOnly_ReflectManagedStateAndConnectedClients()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;
        ctx.Backend.ConnectedClients.Add(new TetheringClientInfo("AA:BB:CC:DD:EE:FF", new[] { "Pixel-9" }));
        ctx.SessionStore.SavedSession = CreateValidSession();

        var status = await ctx.Controller.GetStatusAsync();
        var clients = await ctx.Controller.GetClientsAsync();

        Assert.Equal(HotspotOperationalState.On, status.State);
        Assert.Equal("Managed", status.Ownership);
        Assert.Equal("WinRT", status.Strategy);
        Assert.Equal(1, status.ClientCount);
        Assert.Equal(1, clients.ClientCount);
        Assert.Equal("AA:BB:CC:DD:EE:FF", clients.Clients[0].MacAddress);
        Assert.Contains("Pixel-9", clients.Clients[0].HostNames);
        Assert.Null(status.Warning);
    }

    [Fact]
    public async Task GetStatusAsync_WhenUnmanagedHotspotIsOnWhileTunIsUp_ReportsConflictWarning()
    {
        var ctx = CreateContext();
        ctx.Backend.OperationalState = HotspotOperationalState.On;

        var status = await ctx.Controller.GetStatusAsync();

        Assert.Equal(HotspotOperationalState.On, status.State);
        Assert.Equal("Unmanaged", status.Ownership);
        Assert.Equal("Up", status.TunAdapterStatus);
        Assert.NotNull(status.Warning);
        Assert.Contains("Unmanaged Mobile Hotspot is ON while TUN adapter 'Mihomo' is Up", status.Warning);
        Assert.Contains("tunhotspot start --force", status.Warning);
    }

    private static void WireHotspotPrivateInterfaceLifecycle(TestContext ctx, string adapterName)
    {
        ctx.Backend.OnStart = _ =>
        {
            ctx.AdapterProvider.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            ctx.AdapterProvider.Adapters.Add(new NetworkAdapterInfo
            {
                Guid = PrivateHotspotGuid,
                Name = adapterName,
                Description = "Microsoft Wi-Fi Direct Virtual Adapter",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            });
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.On);
        };

        ctx.Backend.OnStop = _ =>
        {
            ctx.AdapterProvider.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.Off);
        };
    }

    [Fact]
    public async Task StartAsync_AutoMode_WhenTunHijacksInternetProfileWithoutCapability_SelectsEnabledPhysicalProfileForIcs()
    {
        var ctx = CreateContext();
        ctx.IcsBackend.IsElevated = true;

        var privateHotspotGuid = Guid.Parse("77777777-8888-4999-aaaa-bbbbbbbbbbbb");
        ctx.IcsBackend.VisibleAdapterGuids.Add(privateHotspotGuid);

        // TUN hijacked default route (InternetProfile), but reports DisabledByHardwareLimitation.
        var disabledTunProfile = new ConnectionProfileInfo
        {
            ProfileName = "TapTunnel",
            NetworkAdapterId = TunGuid,
            ConnectivityLevel = "InternetAccess",
            TetheringCapability = HotspotCapability.DisabledByHardwareLimitation,
            IsInternetProfile = true
        };
        ctx.Backend.InternetProfile = disabledTunProfile;
        ctx.Backend.RegisterAdapterProfile(disabledTunProfile);

        // Physical Wi-Fi still has an Enabled ConnectionProfile.
        ctx.Backend.RegisterAdapterProfile(new ConnectionProfileInfo
        {
            ProfileName = "HomeWiFi",
            NetworkAdapterId = PhysicalWifiGuid,
            ConnectivityLevel = "InternetAccess",
            IsWlanConnectionProfile = true,
            TetheringCapability = HotspotCapability.Enabled
        });

        ctx.Backend.OnStart = profile =>
        {
            // Simulate Windows refusing StartTetheringAsync on a Disabled profile!
            if (profile.TetheringCapability != HotspotCapability.Enabled)
            {
                return new TetheringOperationOutcome(
                    HotspotOperationStatus.Unknown,
                    "Tethering not enabled on this profile",
                    HotspotOperationalState.Off);
            }

            ctx.AdapterProvider.Adapters.Add(new NetworkAdapterInfo
            {
                Guid = privateHotspotGuid,
                Name = "本地连接* 12",
                Description = "Microsoft Hosted Network Virtual Adapter",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            });

            return new TetheringOperationOutcome(
                HotspotOperationStatus.Success,
                null,
                HotspotOperationalState.On);
        };

        var result = await ctx.Controller.StartAsync(new StartHotspotRequest
        {
            Mode = HotspotStartMode.Auto
        });

        Assert.Equal(HotspotOperationalState.On, result.State);
        Assert.Equal(SessionRecord.IcsStrategy, result.Strategy);
        Assert.Single(ctx.Backend.StartCallsByAdapterId);
        Assert.Equal(PhysicalWifiGuid, ctx.Backend.StartCallsByAdapterId[0]);
        Assert.Single(ctx.IcsBackend.EnableCalls);
        Assert.Equal((TunGuid, privateHotspotGuid, true, false), ctx.IcsBackend.EnableCalls[0]);
    }

    private static SessionRecord CreateValidSession() => new()
    {
        SchemaVersion = 1,
        Strategy = "WinRT",
        SessionId = "session-1234",
        TunGuid = TunGuid,
        TunAdapterNameAtStart = "Mihomo",
        ProfileNameAtStart = "Mihomo",
        StartedAtUtc = new DateTimeOffset(2026, 11, 29, 1, 0, 0, TimeSpan.Zero)
    };

    private static TestContext CreateContext()
    {
        var adapterProvider = new FakeNetworkAdapterProvider(
            new NetworkAdapterInfo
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
            new NetworkAdapterInfo
            {
                Guid = TunGuid,
                Name = "Mihomo",
                Description = "Meta Tunnel",
                InterfaceType = 53,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IsCandidateTun = true,
                IPv4Addresses = new[] { "198.18.0.1" }
            });

        var backend = new FakeTetheringBackend
        {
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

        backend.RegisterAdapterProfile(new ConnectionProfileInfo
        {
            ProfileName = "Mihomo",
            NetworkAdapterId = TunGuid,
            ConnectivityLevel = "InternetAccess",
            TetheringCapability = HotspotCapability.Enabled
        });

        var icsBackend = new FakeIcsSharingBackend { IsElevated = false };
        icsBackend.VisibleAdapterGuids.Add(PhysicalWifiGuid);
        icsBackend.VisibleAdapterGuids.Add(TunGuid);

        var sessionStore = new InMemorySessionStore();
        var configStore = new InMemoryConfigStore();
        var controller = new HotspotController(
            adapterProvider,
            new TunAdapterResolver(),
            backend,
            icsBackend,
            new HotspotPrivateAdapterDetector(),
            sessionStore,
            configStore,
            operationTimeout: TimeSpan.FromSeconds(1),
            transitionWaitTimeout: TimeSpan.FromMilliseconds(50),
            privateAdapterPollTimeout: TimeSpan.FromMilliseconds(50),
            privateAdapterPollInterval: TimeSpan.FromMilliseconds(10));

        return new TestContext(adapterProvider, backend, icsBackend, sessionStore, configStore, controller);
    }

    private sealed record TestContext(
        FakeNetworkAdapterProvider AdapterProvider,
        FakeTetheringBackend Backend,
        FakeIcsSharingBackend IcsBackend,
        InMemorySessionStore SessionStore,
        InMemoryConfigStore ConfigStore,
        HotspotController Controller);
}
