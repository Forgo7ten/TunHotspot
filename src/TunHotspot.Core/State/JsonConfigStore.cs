using System.Text;
using System.Text.Json;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.State;

public sealed class JsonConfigStore : IConfigStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public string FilePath { get; }

    public JsonConfigStore(StoragePaths paths)
    {
        if (paths is null)
        {
            throw new ArgumentNullException(nameof(paths));
        }

        FilePath = paths.ConfigFilePath;
    }

    public ConfigLoadResult Load()
    {
        if (!File.Exists(FilePath))
        {
            return new ConfigLoadResult(ConfigLoadStatus.Missing, new UserConfig(), FilePath);
        }

        try
        {
            var raw = File.ReadAllText(FilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return new ConfigLoadResult(
                    ConfigLoadStatus.Corrupted,
                    new UserConfig(),
                    FilePath,
                    "Configuration file is empty.");
            }

            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new ConfigLoadResult(
                        ConfigLoadStatus.Corrupted,
                        new UserConfig(),
                        FilePath,
                        "Configuration JSON root must be an object.");
                }

                if (!TryReadSchemaVersion(doc.RootElement, out var schemaVersion))
                {
                    return new ConfigLoadResult(
                        ConfigLoadStatus.Corrupted,
                        new UserConfig(),
                        FilePath,
                        "Missing or non-integer 'schemaVersion' field.");
                }

                if (schemaVersion != UserConfig.CurrentSchemaVersion)
                {
                    return new ConfigLoadResult(
                        ConfigLoadStatus.Corrupted,
                        new UserConfig(),
                        FilePath,
                        $"Unsupported config schemaVersion '{schemaVersion}' (expected {UserConfig.CurrentSchemaVersion}).");
                }
            }

            var config = JsonSerializer.Deserialize<UserConfig>(raw, SerializerOptions);
            if (config is null || config.DefaultTunGuid == Guid.Empty)
            {
                return new ConfigLoadResult(
                    ConfigLoadStatus.Corrupted,
                    new UserConfig(),
                    FilePath,
                    "Configuration file contains an invalid empty GUID.");
            }

            return new ConfigLoadResult(ConfigLoadStatus.Valid, config, FilePath);
        }
        catch (Exception ex)
        {
            return new ConfigLoadResult(
                ConfigLoadStatus.Corrupted,
                new UserConfig(),
                FilePath,
                $"Failed to parse config JSON: {ex.Message}");
        }
    }

    public void Save(UserConfig config)
    {
        if (config is null)
        {
            throw new ArgumentNullException(nameof(config));
        }

        var directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException("Configuration file path has no parent directory.");

        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $"config.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(config, SerializerOptions);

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
