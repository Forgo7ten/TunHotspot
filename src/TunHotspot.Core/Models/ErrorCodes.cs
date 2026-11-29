namespace TunHotspot.Core.Models;

public static class ErrorCodes
{
    public const string InvalidArguments = "INVALID_ARGUMENTS";
    public const string UnknownError = "UNKNOWN_ERROR";
    public const string StateFileCorrupted = "STATE_FILE_CORRUPTED";

    public const string TunNotFound = "TUN_NOT_FOUND";
    public const string TunAmbiguous = "TUN_AMBIGUOUS";
    public const string TunNotUp = "TUN_NOT_UP";
    public const string DefaultTunUnavailable = "DEFAULT_TUN_UNAVAILABLE";

    public const string ProfileNotFound = "PROFILE_NOT_FOUND";
    public const string TetheringNotCapable = "TETHERING_NOT_CAPABLE";
    public const string ElevationRequired = "ELEVATION_REQUIRED";
    public const string IcsInterfaceNotVisible = "ICS_INTERFACE_NOT_VISIBLE";

    public const string HotspotConflict = "HOTSPOT_CONFLICT";

    public const string HotspotInTransition = "HOTSPOT_IN_TRANSITION";
    public const string HotspotPrivateAdapterNotFound = "HOTSPOT_PRIVATE_ADAPTER_NOT_FOUND";
    public const string HotspotPrivateAdapterAmbiguous = "HOTSPOT_PRIVATE_ADAPTER_AMBIGUOUS";
    public const string StartFailed = "START_FAILED";
    public const string StopFailed = "STOP_FAILED";
}
