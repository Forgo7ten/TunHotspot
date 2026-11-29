using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface ITetheringManagerHandle
{
    ConnectionProfileInfo Profile { get; }
    HotspotOperationalState GetOperationalState();
    int GetClientCount();
    int GetMaxClientCount();
    IReadOnlyList<TetheringClientInfo> GetClients();
    Task<HotspotOperationalState> WaitIfInTransitionAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    Task<TetheringOperationOutcome> StartAsync(TimeSpan stateConfirmTimeout, CancellationToken cancellationToken = default);
    Task<TetheringOperationOutcome> StopAsync(TimeSpan stateConfirmTimeout, CancellationToken cancellationToken = default);
}

public interface ITetheringBackend
{
    Task<ConnectionProfileInfo?> FindProfileByAdapterGuidAsync(Guid adapterGuid, CancellationToken cancellationToken = default);
    Task<ITetheringManagerHandle?> TryCreateManagerForAdapterAsync(Guid adapterGuid, CancellationToken cancellationToken = default);
    ITetheringManagerHandle? TryCreateManagerFromInternetProfile();
    ConnectionProfileInfo? GetInternetProfileInfo();
    IReadOnlyList<ConnectionProfileInfo> GetAllProfiles();
}
