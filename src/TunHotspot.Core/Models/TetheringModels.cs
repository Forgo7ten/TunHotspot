namespace TunHotspot.Core.Models;

public enum HotspotOperationalState
{
    Unknown,
    On,
    Off,
    InTransition
}

public enum HotspotCapability
{
    Enabled,
    DisabledByGroupPolicy,
    DisabledByHardwareLimitation,
    DisabledByOperator,
    DisabledBySku,
    DisabledByRequiredAppNotInstalled,
    DisabledBySystemCapability,
    Unknown
}

public enum HotspotOperationStatus
{
    Success,
    Unknown,
    MobileBroadbandDeviceOff,
    WiFiDeviceOff,
    EntitlementCheckTimeout,
    EntitlementCheckFailure,
    OperationInProgress,
    BluetoothDeviceOff,
    NetworkLimitedConnectivity
}

public sealed record ConnectionProfileInfo
{
    public string ProfileName { get; init; } = string.Empty;
    public Guid? NetworkAdapterId { get; init; }
    public string ConnectivityLevel { get; init; } = "None";
    public bool IsWlanConnectionProfile { get; init; }
    public bool IsWwanConnectionProfile { get; init; }
    public HotspotCapability TetheringCapability { get; init; } = HotspotCapability.Unknown;
    public bool IsInternetProfile { get; init; }
}

public sealed record TetheringClientInfo(
    string MacAddress,
    IReadOnlyList<string> HostNames);

public sealed record TetheringOperationOutcome(
    HotspotOperationStatus Status,
    string? AdditionalErrorMessage,
    HotspotOperationalState FinalOperationalState)
{
    public bool IsConfirmedOn =>
        Status == HotspotOperationStatus.Success &&
        FinalOperationalState == HotspotOperationalState.On;

    public bool IsConfirmedOff =>
        Status == HotspotOperationStatus.Success &&
        FinalOperationalState == HotspotOperationalState.Off;
}

public enum HotspotStartMode
{
    Auto,
    WinRt,
    Ics
}

public sealed record StartHotspotRequest
{
    public string? TunSelector { get; init; }
    public HotspotStartMode Mode { get; init; } = HotspotStartMode.Auto;
    public bool SaveDefault { get; init; }
    public bool Force { get; init; }
}

public sealed record StartHotspotResult
{
    public HotspotOperationalState State { get; init; }
    public string Strategy { get; init; } = SessionRecord.WinRtStrategy;
    public bool AlreadyRunning { get; init; }
    public bool ForcedRestart { get; init; }
    public bool SavedAsDefault { get; init; }
    public Guid TunGuid { get; init; }
    public string TunAdapterName { get; init; } = string.Empty;
    public string TunDescription { get; init; } = string.Empty;
    public TunResolutionSource ResolutionSource { get; init; }
    public string ProfileName { get; init; } = string.Empty;
    public Guid? PrivateAdapterGuid { get; init; }
    public string? PrivateAdapterName { get; init; }
    public int ClientCount { get; init; }
    public string SessionId { get; init; } = string.Empty;
}

public sealed record StopHotspotResult
{
    public HotspotOperationalState State { get; init; }
    public string? Strategy { get; init; }
    public bool WasAlreadyOff { get; init; }
    public bool UsedFallbackRecovery { get; init; }
    public bool DisabledIcsSharing { get; init; }
    public bool Forced { get; init; }
    public Guid? TunGuid { get; init; }
    public string? TunAdapterName { get; init; }
    public Guid? PrivateAdapterGuid { get; init; }
    public string? SessionId { get; init; }
}

public sealed record HotspotStatusResult
{
    public HotspotOperationalState State { get; init; }
    public string Ownership { get; init; } = "None";
    public string? Strategy { get; init; }
    public int? ClientCount { get; init; }
    public int? MaxClientCount { get; init; }
    public Guid? TunGuid { get; init; }
    public string? TunAdapterName { get; init; }
    public string? TunDescription { get; init; }
    public bool? TunAdapterPresent { get; init; }
    public string? TunAdapterStatus { get; init; }
    public string? ProfileName { get; init; }
    public HotspotCapability? TetheringCapability { get; init; }
    public Guid? PrivateAdapterGuid { get; init; }
    public string? PrivateAdapterName { get; init; }
    public string? SessionId { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public Guid? DefaultTunGuid { get; init; }
    public string? DefaultTunDisplayName { get; init; }
    public string? Warning { get; init; }
}

public sealed record HotspotClientsResult
{
    public HotspotOperationalState State { get; init; }
    public string Ownership { get; init; } = "None";
    public int ClientCount { get; init; }
    public int? MaxClientCount { get; init; }
    public IReadOnlyList<TetheringClientInfo> Clients { get; init; } = Array.Empty<TetheringClientInfo>();
}
