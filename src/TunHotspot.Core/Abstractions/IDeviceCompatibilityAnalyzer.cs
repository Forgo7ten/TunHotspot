using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface IDeviceCompatibilityAnalyzer
{
    Task<CompatibilityAssessment> AnalyzeAsync(
        string? tunSelector = null,
        bool probeHotspot = false,
        CancellationToken cancellationToken = default);
}
