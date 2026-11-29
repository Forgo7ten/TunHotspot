namespace TunHotspot.Core.Models;

public sealed record AdapterDiagnosticEntry
{
    public Guid Guid { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int? InterfaceIndex { get; init; }
    public int InterfaceType { get; init; }
    public uint? NdisPhysicalMedium { get; init; }
    public bool IsHardwareInterface { get; init; }
    public bool IsHidden { get; init; }
    public bool IsWiFi { get; init; }
    public bool IsCandidateTun { get; init; }
    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();
    public string? MatchedProfileName { get; init; }
    public string? MatchedProfileConnectivity { get; init; }
    public HotspotCapability? TetheringCapability { get; init; }
}

public sealed record WirelessCapabilityProbe
{
    public bool Available { get; init; }
    public string? SoftAp { get; init; }
    public string? WiFiDirectDevice { get; init; }
    public string? WiFiDirectGo { get; init; }
    public string? ConcurrentStaAndGo { get; init; }
    public IReadOnlyDictionary<string, string> RawCapabilities { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public string? Error { get; init; }
}

public sealed record HNetConnectionEntry
{
    public string Name { get; init; } = string.Empty;
    public string Guid { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public bool? SharingEnabled { get; init; }
    public string? SharingConnectionType { get; init; }
}

public sealed record HNetProbeResult
{
    public bool Available { get; init; }
    public IcsProbeSource Source { get; init; } = IcsProbeSource.None;
    public IReadOnlyList<HNetConnectionEntry> Connections { get; init; } = Array.Empty<HNetConnectionEntry>();
    public string? HNetError { get; init; }
    public string? Error { get; init; }
}

public sealed record DiagnosticReport
{
    public DateTimeOffset TimestampUtc { get; init; }
    public string OsVersion { get; init; } = string.Empty;
    public string Architecture { get; init; } = string.Empty;
    public bool IsElevated { get; init; }
    public string StateDirectory { get; init; } = string.Empty;
    public SessionLoadStatus SessionStatus { get; init; }
    public SessionRecord? ActiveSession { get; init; }
    public string? SessionError { get; init; }
    public ConfigLoadStatus ConfigStatus { get; init; }
    public UserConfig? Config { get; init; }
    public string? ConfigError { get; init; }
    public HotspotOperationalState HotspotState { get; init; }
    public int? HotspotClientCount { get; init; }
    public int? HotspotMaxClientCount { get; init; }
    public ConnectionProfileInfo? InternetProfile { get; init; }
    public IReadOnlyList<ConnectionProfileInfo> Profiles { get; init; } = Array.Empty<ConnectionProfileInfo>();
    public IReadOnlyList<AdapterDiagnosticEntry> Adapters { get; init; } = Array.Empty<AdapterDiagnosticEntry>();
    public WirelessCapabilityProbe WirelessCapabilities { get; init; } = new();
    public HNetProbeResult HNetCfg { get; init; } = new();
    public CompatibilityAssessment Compatibility { get; init; } = new();
}
