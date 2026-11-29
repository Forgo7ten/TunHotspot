using System.Net.NetworkInformation;

namespace TunHotspot.Core.Models;

public enum TunResolutionSource
{
    ExplicitArgument,
    SavedDefault,
    AutoDetected
}

public sealed record NetworkAdapterInfo
{
    public Guid Guid { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int? InterfaceIndex { get; init; }
    public int InterfaceType { get; init; }
    public uint? NdisPhysicalMedium { get; init; }
    public bool IsHardwareInterface { get; init; }
    public bool IsHidden { get; init; }
    public OperationalStatus Status { get; init; } = OperationalStatus.Unknown;
    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();
    public bool IsCandidateTun { get; init; }

    public bool IsWiFi => InterfaceType == 71 || NdisPhysicalMedium is 9u or 1u;
}

public sealed record ResolvedTunAdapter(
    NetworkAdapterInfo Adapter,
    TunResolutionSource Source);
