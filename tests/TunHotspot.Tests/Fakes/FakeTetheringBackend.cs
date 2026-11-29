using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Tests.Fakes;

public sealed class FakeTetheringBackend : ITetheringBackend
{
    private readonly Dictionary<Guid, ConnectionProfileInfo> _profilesByAdapter = new();

    public ConnectionProfileInfo? InternetProfile { get; set; }
    public HotspotOperationalState OperationalState { get; set; } = HotspotOperationalState.Off;
    public HotspotOperationalState? SettledStateAfterTransition { get; set; }
    public int MaxClientCount { get; set; } = 8;
    public List<TetheringClientInfo> ConnectedClients { get; } = new();

    public Func<ConnectionProfileInfo, TetheringOperationOutcome>? OnStart { get; set; }
    public Func<ConnectionProfileInfo, TetheringOperationOutcome>? OnStop { get; set; }

    public List<Guid?> StartCallsByAdapterId { get; } = new();
    public List<Guid?> StopCallsByAdapterId { get; } = new();

    public void RegisterAdapterProfile(ConnectionProfileInfo profile)
    {
        if (profile.NetworkAdapterId is not Guid id || id == Guid.Empty)
        {
            throw new ArgumentException("Profile must have a non-empty NetworkAdapterId.", nameof(profile));
        }

        _profilesByAdapter[id] = profile;
    }

    public void RemoveAdapterProfile(Guid adapterGuid)
    {
        _profilesByAdapter.Remove(adapterGuid);
    }

    public Task<ConnectionProfileInfo?> FindProfileByAdapterGuidAsync(
        Guid adapterGuid,
        CancellationToken cancellationToken = default)
    {
        _profilesByAdapter.TryGetValue(adapterGuid, out var profile);
        return Task.FromResult(profile);
    }

    public Task<ITetheringManagerHandle?> TryCreateManagerForAdapterAsync(
        Guid adapterGuid,
        CancellationToken cancellationToken = default)
    {
        if (!_profilesByAdapter.TryGetValue(adapterGuid, out var profile))
        {
            return Task.FromResult<ITetheringManagerHandle?>(null);
        }

        ITetheringManagerHandle handle = new FakeManagerHandle(this, profile);
        return Task.FromResult<ITetheringManagerHandle?>(handle);
    }

    public ITetheringManagerHandle? TryCreateManagerFromInternetProfile()
    {
        if (InternetProfile is null)
        {
            return null;
        }

        return new FakeManagerHandle(this, InternetProfile);
    }

    public ConnectionProfileInfo? GetInternetProfileInfo() => InternetProfile;

    public IReadOnlyList<ConnectionProfileInfo> GetAllProfiles()
    {
        var list = _profilesByAdapter.Values.ToList();
        if (InternetProfile is not null &&
            (!InternetProfile.NetworkAdapterId.HasValue || !_profilesByAdapter.ContainsKey(InternetProfile.NetworkAdapterId.Value)))
        {
            list.Add(InternetProfile);
        }

        return list;
    }

    private sealed class FakeManagerHandle : ITetheringManagerHandle
    {
        private readonly FakeTetheringBackend _backend;

        public ConnectionProfileInfo Profile { get; }

        public FakeManagerHandle(FakeTetheringBackend backend, ConnectionProfileInfo profile)
        {
            _backend = backend;
            Profile = profile;
        }

        public HotspotOperationalState GetOperationalState() => _backend.OperationalState;

        public int GetClientCount() =>
            _backend.OperationalState == HotspotOperationalState.On ? _backend.ConnectedClients.Count : 0;

        public int GetMaxClientCount() => _backend.MaxClientCount;

        public IReadOnlyList<TetheringClientInfo> GetClients() =>
            _backend.OperationalState == HotspotOperationalState.On
                ? _backend.ConnectedClients.ToList()
                : Array.Empty<TetheringClientInfo>();

        public Task<HotspotOperationalState> WaitIfInTransitionAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (_backend.OperationalState == HotspotOperationalState.InTransition &&
                _backend.SettledStateAfterTransition.HasValue)
            {
                _backend.OperationalState = _backend.SettledStateAfterTransition.Value;
            }

            return Task.FromResult(_backend.OperationalState);
        }

        public Task<TetheringOperationOutcome> StartAsync(
            TimeSpan stateConfirmTimeout,
            CancellationToken cancellationToken = default)
        {
            _backend.StartCallsByAdapterId.Add(Profile.NetworkAdapterId);

            if (_backend.OnStart is not null)
            {
                var custom = _backend.OnStart(Profile);
                _backend.OperationalState = custom.FinalOperationalState;
                return Task.FromResult(custom);
            }

            _backend.OperationalState = HotspotOperationalState.On;
            return Task.FromResult(new TetheringOperationOutcome(
                HotspotOperationStatus.Success,
                null,
                HotspotOperationalState.On));
        }

        public Task<TetheringOperationOutcome> StopAsync(
            TimeSpan stateConfirmTimeout,
            CancellationToken cancellationToken = default)
        {
            _backend.StopCallsByAdapterId.Add(Profile.NetworkAdapterId);

            if (_backend.OnStop is not null)
            {
                var custom = _backend.OnStop(Profile);
                _backend.OperationalState = custom.FinalOperationalState;
                return Task.FromResult(custom);
            }

            _backend.OperationalState = HotspotOperationalState.Off;
            return Task.FromResult(new TetheringOperationOutcome(
                HotspotOperationStatus.Success,
                null,
                HotspotOperationalState.Off));
        }
    }
}
