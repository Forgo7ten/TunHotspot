using System.Net.NetworkInformation;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;
using TunHotspot.Desktop;
using TunHotspot.Tests.Fakes;
using Xunit;

namespace TunHotspot.Tests;

public sealed class DesktopTests
{
    private readonly Guid _id = Guid.NewGuid();
    private readonly FakeNetworkAdapterProvider _adapters = new();
    private readonly FakeTetheringBackend _backend = new();
    private readonly InMemorySessionStore _sessions = new();
    private readonly InMemoryConfigStore _config = new();
    private readonly HotspotService _service;

    public DesktopTests()
    {
        _adapters.Adapters.Add(new NetworkAdapterInfo
        {
            Guid = _id, Name = "Mihomo", Status = OperationalStatus.Up,
            IsCandidateTun = true, IPv4Addresses = new[] { "198.18.0.1" }
        });
        _backend.InternetProfile = new ConnectionProfileInfo
        {
            NetworkAdapterId = Guid.NewGuid(), ProfileName = "Ethernet",
            TetheringCapability = HotspotCapability.Enabled, IsInternetProfile = true
        };
        _backend.RegisterAdapterProfile(new ConnectionProfileInfo
        {
            NetworkAdapterId = _id, ProfileName = "Mihomo", TetheringCapability = HotspotCapability.Enabled
        });
        _service = new HotspotService(_adapters, _backend, new FakeIcsSharingBackend(), _sessions, _config);
    }

    private Task Execute(Dashboard view) => _service.ExecuteAsync(view.Action, view.Preferences,
        view.TargetId, view.Status.SessionId);

    [Fact]
    public async Task StartShowsBoundAdapterAndClientsUntilStoppedEvenAfterPreferenceChanges()
    {
        var off = await _service.ReadAsync(new());
        Assert.Equal(PowerAction.Start, off.Action);
        await Execute(off);
        _backend.ConnectedClients.Add(new TetheringClientInfo("12:34:56:78:9A:BC", Array.Empty<string>()));
        var active = await _service.ReadAsync(new Preferences(Guid.NewGuid(), HotspotStartMode.Ics));
        Assert.True(active.Managed);
        Assert.Equal(_id, active.TargetId);
        Assert.Equal("198.18.0.1", active.Address);
        Assert.Equal("WinRT", active.Strategy);
        Assert.False(active.RequiresIcs);
        Assert.Equal("1 / 8", active.Capacity);
        Assert.Equal("未知设备", Assert.Single(active.DeviceRows).Name);
        Assert.Equal(PowerAction.Stop, active.Action);
        await Execute(active);
        Assert.Null(_sessions.SavedSession);
        Assert.Equal(HotspotOperationalState.Off, _backend.OperationalState);
        Assert.Equal(0, _config.SaveCount);
    }

    [Fact]
    public async Task LostTunStillAllowsStoppingAnOwnedHotspot()
    {
        await Execute(await _service.ReadAsync(new()));
        _adapters.Adapters.Clear();
        _backend.RemoveAdapterProfile(_id);
        var missing = await _service.ReadAsync(new());
        Assert.False(missing.Online);
        Assert.Equal(PowerAction.Stop, missing.Action);
        await Execute(missing);
        Assert.Equal(HotspotOperationalState.Off, _backend.OperationalState);
        Assert.Equal(PowerAction.None, (await _service.ReadAsync(new())).Action);
    }

    [Fact]
    public async Task UnexpectedManualHotspotIsNeverRestartedByAStaleClick()
    {
        var shown = await _service.ReadAsync(new());
        _backend.OperationalState = HotspotOperationalState.On;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(shown));
        Assert.Empty(_backend.StopCallsByAdapterId);
        var conflict = await _service.ReadAsync(new());
        Assert.Equal(PowerAction.TakeOver, conflict.Action);
        await Execute(conflict);
        Assert.Single(_backend.StopCallsByAdapterId);
        Assert.Equal(_id, _sessions.SavedSession!.TunGuid);
    }

    [Fact]
    public async Task SessionChangedWhileDialogOpenDoesNotStopNewOwner()
    {
        await Execute(await _service.ReadAsync(new()));
        var shown = await _service.ReadAsync(new());
        _sessions.SavedSession = _sessions.SavedSession! with { SessionId = Guid.NewGuid().ToString() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Execute(shown));
        Assert.Empty(_backend.StopCallsByAdapterId);
    }

    [Fact]
    public async Task MultipleTunsRequireChoiceAndMissingPreferenceNeverFallsBack()
    {
        _adapters.Adapters.Add(_adapters.Adapters[0] with { Name = "WireGuard", Guid = Guid.NewGuid() });
        var ambiguous = await _service.ReadAsync(new());
        Assert.True(ambiguous.Ambiguous);
        Assert.Equal(PowerAction.None, ambiguous.Action);
        Assert.Equal(PowerAction.Start, (await _service.ReadAsync(new(_id))).Action);
        _adapters.Adapters.RemoveAt(0);
        var missing = await _service.ReadAsync(new(_id));
        Assert.Equal(PowerAction.None, missing.Action);
        Assert.Equal(_id, missing.TargetId);
        Assert.Empty(_backend.StartCallsByAdapterId);
    }

    [Fact]
    public async Task InvalidConfigBlocksImplicitSelectionButExplicitSelectionWorks()
    {
        _config.CorruptedReason = "bad format";
        Assert.Equal(PowerAction.None, (await _service.ReadAsync(new())).Action);
        Assert.Equal(PowerAction.Start, (await _service.ReadAsync(new(_id))).Action);
        Assert.Equal(PowerAction.None, (await _service.ReadAsync(new(_id), true)).Action);
    }

    [Fact]
    public async Task HardwareAdapterIsNeverUsedAsGuiTarget()
    {
        _adapters.Adapters[0] = _adapters.Adapters[0] with { IsHardwareInterface = true };
        var shown = await _service.ReadAsync(new(_id));
        Assert.Equal(PowerAction.None, shown.Action);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ExecuteAsync(PowerAction.Start, shown.Preferences, _id, null));
        Assert.Empty(_backend.StartCallsByAdapterId);
    }

    [Fact]
    public async Task StaleWinRtCleanupDoesNotStartOrStopTheRadioAndRestoresStartAction()
    {
        _sessions.SavedSession = new SessionRecord
        {
            SessionId = Guid.NewGuid().ToString(), Strategy = SessionRecord.WinRtStrategy, TunGuid = _id
        };
        var stale = await _service.ReadAsync(new());
        Assert.Equal(PowerAction.CleanUp, stale.Action);
        Assert.False(stale.RequiresIcs);
        await Execute(stale);
        Assert.Null(_sessions.SavedSession);
        Assert.Empty(_backend.StartCallsByAdapterId);
        Assert.Empty(_backend.StopCallsByAdapterId);
        Assert.Equal(PowerAction.Start, (await _service.ReadAsync(new())).Action);
    }

    [Fact]
    public async Task StaleIcsSessionOffersElevatedCleanupInsteadOfRestart()
    {
        _sessions.SavedSession = new SessionRecord
        {
            SessionId = Guid.NewGuid().ToString(), Strategy = SessionRecord.IcsStrategy, TunGuid = _id
        };
        var stale = await _service.ReadAsync(new());
        Assert.Equal(PowerAction.CleanUp, stale.Action);
        Assert.True(stale.RequiresIcs);
        Assert.Empty(_backend.StartCallsByAdapterId);
    }

    [Theory]
    [InlineData(HotspotOperationalState.Unknown)]
    [InlineData(HotspotOperationalState.InTransition)]
    public async Task UncertainHotspotStateDisablesActions(HotspotOperationalState state)
    {
        _backend.OperationalState = state;
        Assert.Equal(PowerAction.None, (await _service.ReadAsync(new())).Action);
    }

    [Fact]
    public async Task CorruptSessionCannotBeTakenOver()
    {
        _backend.OperationalState = HotspotOperationalState.On;
        _sessions.CorruptedReason = "invalid session";
        var shown = await _service.ReadAsync(new());
        Assert.True(shown.Corrupt);
        Assert.Equal(PowerAction.None, shown.Action);
    }

    [Fact]
    public void DesktopPreferencesAreIndependentOfCliAndUseStableAdapterIds()
    {
        var paths = new StoragePaths(Path.Combine(Path.GetTempPath(), "tunhotspot-" + Guid.NewGuid().ToString("N")));
        var settings = new Preferences(_id, HotspotStartMode.Ics);
        try
        {
            settings.Save(paths);
            Assert.Equal(settings, Preferences.Load(paths));
            Assert.False(File.Exists(paths.ConfigFilePath));
            Assert.Equal($"tunhotspot start --tun {_id:D} --mode ics", settings.StartCommand);
            Assert.Equal("tunhotspot start", new Preferences().StartCommand);
        }
        finally
        {
            File.Delete(Path.Combine(paths.StateDirectory, "desktop.json"));
            Directory.Delete(paths.StateDirectory);
        }
    }
}
