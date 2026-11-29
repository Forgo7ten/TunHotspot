using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface IIcsSharingBackend
{
    bool IsElevated { get; }
    IcsVisibilityProbe ProbeVisibility(IReadOnlyList<NetworkAdapterInfo> adapters);
    void EnableSharing(
        Guid publicTunGuid,
        Guid privateHotspotGuid,
        bool allowReplaceExistingPublic,
        bool forceClearExisting);
    void DisableSharing(Guid publicTunGuid, Guid? privateHotspotGuid);
}
