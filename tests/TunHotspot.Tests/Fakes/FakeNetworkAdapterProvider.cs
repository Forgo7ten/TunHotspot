using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Tests.Fakes;

public sealed class FakeNetworkAdapterProvider : INetworkAdapterProvider
{
    public List<NetworkAdapterInfo> Adapters { get; } = new();

    public FakeNetworkAdapterProvider(params NetworkAdapterInfo[] initial)
    {
        Adapters.AddRange(initial);
    }

    public IReadOnlyList<NetworkAdapterInfo> GetAdapters() => Adapters.ToList();
}
