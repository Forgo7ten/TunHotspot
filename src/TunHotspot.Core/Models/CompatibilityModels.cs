namespace TunHotspot.Core.Models;

public enum IcsProbeSource
{
    None,
    HNetCfg,
    ShellConnectionsFolder
}

public sealed record IcsVisibilityProbe
{
    private static readonly IReadOnlySet<Guid> EmptySet = new HashSet<Guid>();

    public bool Available { get; init; }
    public IcsProbeSource Source { get; init; } = IcsProbeSource.None;
    public IReadOnlySet<Guid> VisibleAdapterGuids { get; init; } = EmptySet;
    public IReadOnlyList<HNetConnectionEntry> Connections { get; init; } = Array.Empty<HNetConnectionEntry>();
    public string? HNetError { get; init; }
    public string? Error { get; init; }

    public bool IsVisible(Guid adapterGuid) => VisibleAdapterGuids.Contains(adapterGuid);
}

public enum HotspotScenario
{
    UnknownWhileHotspotOff,
    Case1_IcsVisible,
    Case2_IcsHidden,
    PrivateInterfaceNotDetected
}

public enum HotspotIcsVisibility
{
    UnknownWhileHotspotOff,
    IcsVisible,
    IcsHidden,
    ProbeUnavailable
}

public enum RecommendedHotspotMode
{
    WinRT,
    ICS,
    Unsupported
}

public sealed record TunCompatibilityStatus
{
    public bool Detected { get; init; }
    public Guid? Guid { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Status { get; init; }
    public string? ResolutionSource { get; init; }
    public bool ProfileFound { get; init; }
    public string? ProfileName { get; init; }
    public HotspotCapability? TetheringCapability { get; init; }
    public bool? IcsVisible { get; init; }
}

public sealed record HotspotPrivateInterfaceStatus
{
    public bool Detected { get; init; }
    public bool Ambiguous { get; init; }
    public int CandidateCount { get; init; }
    public Guid? Guid { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> IPv4Addresses { get; init; } = Array.Empty<string>();
}

public sealed record CompatibilityAssessment
{
    public HotspotScenario Scenario { get; init; } = HotspotScenario.UnknownWhileHotspotOff;
    public HotspotIcsVisibility IcsVisibility { get; init; } = HotspotIcsVisibility.UnknownWhileHotspotOff;
    public HotspotOperationalState HotspotStateObserved { get; init; } = HotspotOperationalState.Unknown;
    public bool UsedActiveHotspotProbe { get; init; }
    public bool UnmanagedHotspotConflict { get; init; }
    public bool IsElevated { get; init; }
    public IcsProbeSource VisibilityProbeSource { get; init; } = IcsProbeSource.None;
    public bool WinRtSupported { get; init; }
    public string WinRtReason { get; init; } = string.Empty;
    public bool IcsOneClickSupported { get; init; }
    public bool IcsRequiresElevation { get; init; } = true;
    public string IcsReason { get; init; } = string.Empty;
    public RecommendedHotspotMode RecommendedMode { get; init; } = RecommendedHotspotMode.Unsupported;
    public string RecommendedCommand { get; init; } = string.Empty;
    public string? Hint { get; init; }
    public TunCompatibilityStatus Tun { get; init; } = new();
    public HotspotPrivateInterfaceStatus HotspotPrivateInterface { get; init; } = new();
    public WirelessCapabilityProbe WirelessCapabilities { get; init; } = new();

    public string? GetUnmanagedConflictWarning()
    {
        if (!UnmanagedHotspotConflict)
        {
            return null;
        }

        var takeoverCommand = RecommendedCommand.StartsWith("tunhotspot start", StringComparison.Ordinal)
            ? $"{RecommendedCommand} --force"
            : (!WinRtSupported && IcsOneClickSupported
                ? "tunhotspot start --mode ics --force"
                : "tunhotspot start --force");

        var tunLabel = !string.IsNullOrWhiteSpace(Tun.Name) ? $" '{Tun.Name}'" : string.Empty;
        return $"Unmanaged Mobile Hotspot is ON while TUN adapter{tunLabel} is Up. Default Windows hotspot sharing may conflict with TUN routing or Fake-IP; run '{takeoverCommand}' to bind hotspot upstream to TUN.";
    }
}
