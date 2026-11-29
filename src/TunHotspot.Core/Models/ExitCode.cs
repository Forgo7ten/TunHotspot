namespace TunHotspot.Core.Models;

public enum ExitCode
{
    Success = 0,
    GeneralError = 1,
    AdapterError = 2,
    CapabilityError = 3,
    HotspotConflict = 4,
    OperationFailed = 5
}
