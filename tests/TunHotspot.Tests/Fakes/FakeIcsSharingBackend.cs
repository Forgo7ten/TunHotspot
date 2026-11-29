using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Tests.Fakes;

public sealed class FakeIcsSharingBackend : IIcsSharingBackend
{
    public bool IsElevated { get; set; }
    public IcsProbeSource ProbeSource { get; set; } = IcsProbeSource.ShellConnectionsFolder;
    public HashSet<Guid> VisibleAdapterGuids { get; } = new();
    public Dictionary<Guid, int> ActiveSharedRolesByGuid { get; } = new(); // 0 = Public, 1 = Private
    public Dictionary<Guid, string> ConnectionNamesByGuid { get; } = new();

    /// <summary>
    /// Adapter GUIDs for which EnableSharing(role) will silently fail to persist in ActiveSharedRolesByGuid,
    /// triggering read-back verification failure and snapshot rollback.
    /// </summary>
    public HashSet<Guid> SilentEnablePersistenceFailureGuids { get; } = new();

    public Func<IReadOnlyList<NetworkAdapterInfo>, IcsVisibilityProbe>? OnProbeVisibility { get; set; }
    public Action<Guid, Guid, bool, bool>? OnEnableSharing { get; set; }
    public Action<Guid, Guid?>? OnDisableSharing { get; set; }

    public List<(Guid PublicTunGuid, Guid PrivateHotspotGuid, bool AllowReplaceExistingPublic, bool ForceClear)> EnableCalls { get; } = new();
    public List<(Guid PublicTunGuid, Guid? PrivateHotspotGuid)> DisableCalls { get; } = new();
    public List<Guid> AdapterDisableHistory { get; } = new();
    public List<(Guid AdapterGuid, int Role)> AdapterEnableHistory { get; } = new();

    public IcsVisibilityProbe ProbeVisibility(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        if (OnProbeVisibility is not null)
        {
            return OnProbeVisibility(adapters);
        }

        var entries = adapters
            .Where(a => VisibleAdapterGuids.Contains(a.Guid))
            .Select(a =>
            {
                bool hasShare = ActiveSharedRolesByGuid.TryGetValue(a.Guid, out var role);
                return new HNetConnectionEntry
                {
                    Name = a.Name,
                    Guid = a.Guid.ToString("B").ToUpperInvariant(),
                    DeviceName = a.Description,
                    SharingEnabled = IsElevated ? hasShare : null,
                    SharingConnectionType = IsElevated && hasShare ? (role == 0 ? "Public" : "Private") : null
                };
            })
            .ToList();

        return new IcsVisibilityProbe
        {
            Available = true,
            Source = IsElevated ? IcsProbeSource.HNetCfg : ProbeSource,
            VisibleAdapterGuids = VisibleAdapterGuids.ToHashSet(),
            Connections = entries
        };
    }

    public void EnableSharing(
        Guid publicTunGuid,
        Guid privateHotspotGuid,
        bool allowReplaceExistingPublic,
        bool forceClearExisting)
    {
        EnableCalls.Add((publicTunGuid, privateHotspotGuid, allowReplaceExistingPublic, forceClearExisting));

        if (!IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                "Administrator privileges are required to configure legacy ICS.",
                ExitCode.CapabilityError);
        }

        if (OnEnableSharing is not null)
        {
            OnEnableSharing(publicTunGuid, privateHotspotGuid, allowReplaceExistingPublic, forceClearExisting);
            return;
        }

        var allGuids = VisibleAdapterGuids
            .Concat(ActiveSharedRolesByGuid.Keys.Where(g => g != publicTunGuid && g != privateHotspotGuid))
            .Distinct()
            .ToList();

        var handles = allGuids
            .Select(guid =>
            {
                bool isShared = ActiveSharedRolesByGuid.TryGetValue(guid, out var role);
                var name = ConnectionNamesByGuid.TryGetValue(guid, out var customName)
                    ? customName
                    : $"Adapter-{guid.ToString("D")[..8]}";
                return (HNetIcsBackend.IHNetConnectionHandle)new FakeHNetConnectionHandle(
                    this,
                    guid,
                    name,
                    isShared,
                    isShared ? role : null);
            })
            .ToList();

        HNetIcsBackend.ExecuteEnableSharingCore(
            handles,
            publicTunGuid,
            privateHotspotGuid,
            allowReplaceExistingPublic,
            forceClearExisting);
    }

    public void DisableSharing(Guid publicTunGuid, Guid? privateHotspotGuid)
    {
        DisableCalls.Add((publicTunGuid, privateHotspotGuid));

        if (!IsElevated)
        {
            throw new TunHotspotException(
                ErrorCodes.ElevationRequired,
                "Administrator privileges are required to disable legacy ICS.",
                ExitCode.CapabilityError);
        }

        if (OnDisableSharing is not null)
        {
            OnDisableSharing(publicTunGuid, privateHotspotGuid);
            return;
        }

        if (privateHotspotGuid.HasValue && ActiveSharedRolesByGuid.Remove(privateHotspotGuid.Value))
        {
            AdapterDisableHistory.Add(privateHotspotGuid.Value);
        }

        if (ActiveSharedRolesByGuid.Remove(publicTunGuid))
        {
            AdapterDisableHistory.Add(publicTunGuid);
        }
    }

    private sealed class FakeHNetConnectionHandle : HNetIcsBackend.IHNetConnectionHandle
    {
        private readonly FakeIcsSharingBackend _owner;
        private readonly Guid _guid;

        public string Name { get; }
        public string GuidText { get; }
        public Guid? ParsedGuid => _guid;
        public bool HasConfig => true;
        public bool InitialSharingEnabled { get; }
        public int? InitialSharingRole { get; }

        public FakeHNetConnectionHandle(
            FakeIcsSharingBackend owner,
            Guid guid,
            string name,
            bool initialSharingEnabled,
            int? initialSharingRole)
        {
            _owner = owner;
            _guid = guid;
            Name = name;
            GuidText = guid.ToString("B").ToUpperInvariant();
            InitialSharingEnabled = initialSharingEnabled;
            InitialSharingRole = initialSharingRole;
        }

        public void DisableSharing()
        {
            _owner.AdapterDisableHistory.Add(_guid);
            _owner.ActiveSharedRolesByGuid.Remove(_guid);
        }

        public void EnableSharing(int role)
        {
            _owner.AdapterEnableHistory.Add((_guid, role));
            if (_owner.SilentEnablePersistenceFailureGuids.Contains(_guid))
            {
                // Simulate SharedAccess returning S_OK without persisting the new role.
                return;
            }

            _owner.ActiveSharedRolesByGuid[_guid] = role;
        }

        public (bool Enabled, int? Role) ReadLiveSharingState()
        {
            if (_owner.ActiveSharedRolesByGuid.TryGetValue(_guid, out var liveRole))
            {
                return (true, liveRole);
            }

            return (false, null);
        }
    }
}
