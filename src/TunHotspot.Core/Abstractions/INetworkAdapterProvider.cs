using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface INetworkAdapterProvider
{
    IReadOnlyList<NetworkAdapterInfo> GetAdapters();
}
