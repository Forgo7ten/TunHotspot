using System.Text;
using System.Text.Json;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.State;

public sealed class JsonSessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public string FilePath { get; }

    public JsonSessionStore(StoragePaths paths)
    {
        if (paths is null)
        {
            throw new ArgumentNullException(nameof(paths));
        }

        FilePath = paths.SessionFilePath;
    }

    public SessionLoadResult Load()
    {
        if (!File.Exists(FilePath))
        {
            return new SessionLoadResult(SessionLoadStatus.Missing, null, FilePath);
        }

        try
        {
            var raw = File.ReadAllText(FilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new SessionLoadResult(
                    SessionLoadStatus.Corrupted,
                    null,
                    FilePath,
                    "Session file is empty.");
            }

            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new SessionLoadResult(
                        SessionLoadStatus.Corrupted,
                        null,
                        FilePath,
                        "Session JSON root must be an object.");
                }

                if (!TryReadSchemaVersion(doc.RootElement, out var schemaVersion))
                {
                    return new SessionLoadResult(
                        SessionLoadStatus.Corrupted,
                        null,
                        FilePath,
                        "Missing or non-integer 'schemaVersion' field.");
                }

                if (schemaVersion != SessionRecord.CurrentSchemaVersion)
                {
                    return new SessionLoadResult(
                        SessionLoadStatus.Corrupted,
                        null,
                        FilePath,
                        $"Unsupported session schemaVersion '{schemaVersion}' (expected {SessionRecord.CurrentSchemaVersion}).");
                }
            }

            var record = JsonSerializer.Deserialize<SessionRecord>(raw, SerializerOptions);
            if (record is null ||
                record.TunGuid == Guid.Empty ||
                string.IsNullOrWhiteSpace(record.SessionId))
            {
                return new SessionLoadResult(
                    SessionLoadStatus.Corrupted,
                    null,
                    FilePath,
                    "Session file is missing required 'sessionId' or valid 'tunGuid'.");
            }

            if (!string.Equals(record.Strategy, SessionRecord.WinRtStrategy, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(record.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase))
            {
                return new SessionLoadResult(
                    SessionLoadStatus.Corrupted,
                    null,
                    FilePath,
                    $"Unsupported session strategy '{record.Strategy}' (expected 'WinRT' or 'ICS').");
            }

            if (record.PrivateAdapterGuid.HasValue && record.PrivateAdapterGuid.Value == Guid.Empty)
            {
                return new SessionLoadResult(
                    SessionLoadStatus.Corrupted,
                    null,
                    FilePath,
                    "Session file contains an invalid empty 'privateAdapterGuid'.");
            }

            var normalizedStrategy = string.Equals(record.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase)
                ? SessionRecord.IcsStrategy
                : SessionRecord.WinRtStrategy;

            return new SessionLoadResult(SessionLoadStatus.Valid, record with { Strategy = normalizedStrategy }, FilePath);
        }
        catch (Exception ex)
        {
            return new SessionLoadResult(
                SessionLoadStatus.Corrupted,
                null,
                FilePath,
                $"Failed to parse session JSON: {ex.Message}");
        }
    }

    public void Save(SessionRecord session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        var directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException("Session file path has no parent directory.");

        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $"session.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(session, SerializerOptions);

        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Best-effort cleanup */ }
            }
        }
    }

    public void Delete()
    {
        if (File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }
    }

    private static bool TryReadSchemaVersion(JsonElement root, out int version)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out version))
                {
                    return true;
                }

                version = default;
                return false;
            }
        }

        version = default;
        return false;
    }
}
