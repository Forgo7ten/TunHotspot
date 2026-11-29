namespace TunHotspot.Core.Models;

public sealed record SessionRecord
{
    public const int CurrentSchemaVersion = 1;
    public const string WinRtStrategy = "WinRT";
    public const string IcsStrategy = "ICS";

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Strategy { get; init; } = WinRtStrategy;
    public string SessionId { get; init; } = string.Empty;
    public Guid TunGuid { get; init; }
    public string TunAdapterNameAtStart { get; init; } = string.Empty;
    public string ProfileNameAtStart { get; init; } = string.Empty;
    public Guid? PrivateAdapterGuid { get; init; }
    public string? PrivateAdapterNameAtStart { get; init; }
    public bool StartedHotspot { get; init; } = true;
    public DateTimeOffset StartedAtUtc { get; init; }
}

public enum SessionLoadStatus
{
    Missing,
    Valid,
    Corrupted
}

public sealed record SessionLoadResult(
    SessionLoadStatus Status,
    SessionRecord? Session,
    string FilePath,
    string? ErrorReason = null);

public sealed record UserConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Guid? DefaultTunGuid { get; init; }
    public string? DefaultTunDisplayName { get; init; }
}

public enum ConfigLoadStatus
{
    Missing,
    Valid,
    Corrupted
}

public sealed record ConfigLoadResult(
    ConfigLoadStatus Status,
    UserConfig Config,
    string FilePath,
    string? ErrorReason = null);
