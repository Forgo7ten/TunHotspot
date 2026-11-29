using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Tests.Fakes;

public sealed class FakeDiagnosticsCollector : IDiagnosticsCollector
{
    public DiagnosticReport Report { get; set; } = new()
    {
        TimestampUtc = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero),
        OsVersion = "Microsoft Windows 10.0.26100",
        Architecture = "X64",
        IsElevated = false,
        StateDirectory = @"C:\FakeState",
        SessionStatus = SessionLoadStatus.Missing,
        ConfigStatus = ConfigLoadStatus.Missing,
        HotspotState = HotspotOperationalState.Off
    };

    public Task<DiagnosticReport> CollectAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Report);
}
