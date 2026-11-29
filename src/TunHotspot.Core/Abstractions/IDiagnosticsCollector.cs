using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface IDiagnosticsCollector
{
    Task<DiagnosticReport> CollectAsync(CancellationToken cancellationToken = default);
}
