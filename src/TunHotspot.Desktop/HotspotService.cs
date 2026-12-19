using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Diagnostics;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Desktop;

internal sealed class HotspotService
{
    private readonly INetworkAdapterProvider _adapters;
    private readonly ITetheringBackend _tethering;
    private readonly IIcsSharingBackend _ics;
    private readonly ISessionStore _session;
    private readonly IConfigStore _config;
    private readonly TunAdapterResolver _resolver = new();
    private readonly HotspotPrivateAdapterDetector _detector = new();

    public HotspotService(StoragePaths paths) : this(new WindowsNetworkAdapterProvider(),
        new WinRtTetheringBackend(), new HNetIcsBackend(), new JsonSessionStore(paths), new JsonConfigStore(paths)) { }

    internal HotspotService(INetworkAdapterProvider adapters, ITetheringBackend tethering,
        IIcsSharingBackend ics, ISessionStore session, IConfigStore config)
    {
        (_adapters, _tethering, _ics, _session, _config) = (adapters, tethering, ics, session, config);
    }

    public bool Elevated => _ics.IsElevated;
    private HotspotController Controller(INetworkAdapterProvider adapters) =>
        new(adapters, _resolver, _tethering, _ics, _detector, _session, _config);

    // Read WMI only once per refresh. Start/stop must always use the live provider for ICS polling.
    private sealed record Snapshot(IReadOnlyList<NetworkAdapterInfo> Adapters) : INetworkAdapterProvider
    {
        public IReadOnlyList<NetworkAdapterInfo> GetAdapters() => Adapters;
    }

    public async Task<Dashboard> ReadAsync(Preferences preferences, bool settingsInvalid = false)
    {
        var adapters = _adapters.GetAdapters();
        var controller = Controller(new Snapshot(adapters));
        var status = await controller.GetStatusAsync().ConfigureAwait(false);
        IReadOnlyList<TetheringClientInfo> clients = Array.Empty<TetheringClientInfo>();
        if (status.State == HotspotOperationalState.On)
        {
            var connected = await controller.GetClientsAsync().ConfigureAwait(false);
            clients = connected.Clients;
        }
        return new Dashboard(status, adapters, clients, preferences, settingsInvalid,
            status.Warning != null && _config.Load().Status == ConfigLoadStatus.Corrupted);
    }

    public Task<CompatibilityAssessment> DiagnoseAsync(Guid? tunId) =>
        new DeviceCompatibilityAnalyzer(_adapters, _resolver, _detector, _tethering, _ics, _session, _config)
            .AnalyzeAsync(tunId?.ToString("D"), probeHotspot: false);

    // Recheck after dialogs and UAC. Never reinterpret an old Start click as Stop or take over a new session.
    public async Task ExecuteAsync(PowerAction action, Preferences preferences, Guid? expectedTun, string? sessionId)
    {
        var current = await ReadAsync(preferences).ConfigureAwait(false);
        if (action == PowerAction.None || action != current.Action || current.TargetId != expectedTun ||
            sessionId != current.Status.SessionId)
            throw new InvalidOperationException("热点或网卡状态已变化，请核对后重试。");

        var controller = Controller(_adapters);
        if (action is PowerAction.Stop or PowerAction.CleanUp)
        {
            await controller.StopAsync().ConfigureAwait(false);
            return;
        }

        await controller.StartAsync(new StartHotspotRequest
        {
            TunSelector = current.TargetId!.Value.ToString("D"),
            Mode = preferences.Mode,
            Force = action == PowerAction.TakeOver
        }).ConfigureAwait(false);
    }
}
