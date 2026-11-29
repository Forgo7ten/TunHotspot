using TunHotspot.Core.Models;
using TunHotspot.Core.State;
using Xunit;

namespace TunHotspot.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly string _tempDir;

    public StateStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TunHotspotTests_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void JsonSessionStore_RoundTrip_SaveLoadAndDelete()
    {
        var paths = new StoragePaths(_tempDir);
        var store = new JsonSessionStore(paths);

        Assert.Equal(SessionLoadStatus.Missing, store.Load().Status);

        var session = new SessionRecord
        {
            SchemaVersion = 1,
            Strategy = "WinRT",
            SessionId = "b8c4e123",
            TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111"),
            TunAdapterNameAtStart = "Mihomo",
            ProfileNameAtStart = "Mihomo",
            StartedAtUtc = new DateTimeOffset(2026, 11, 29, 1, 45, 0, TimeSpan.Zero)
        };

        store.Save(session);
        var loaded = store.Load();

        Assert.Equal(SessionLoadStatus.Valid, loaded.Status);
        Assert.NotNull(loaded.Session);
        Assert.Equal(session.TunGuid, loaded.Session!.TunGuid);
        Assert.Equal("b8c4e123", loaded.Session.SessionId);

        store.Delete();
        Assert.Equal(SessionLoadStatus.Missing, store.Load().Status);
    }

    [Fact]
    public void JsonSessionStore_IcsStrategy_RoundTrip_PreservesPrivateAdapterMetadata()
    {
        var paths = new StoragePaths(_tempDir);
        var store = new JsonSessionStore(paths);

        var privGuid = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var session = new SessionRecord
        {
            SchemaVersion = 1,
            Strategy = "ICS",
            SessionId = "ics-999",
            TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111"),
            TunAdapterNameAtStart = "Mihomo",
            PrivateAdapterGuid = privGuid,
            PrivateAdapterNameAtStart = "本地连接* 12",
            StartedHotspot = true,
            StartedAtUtc = new DateTimeOffset(2026, 11, 29, 2, 0, 0, TimeSpan.Zero)
        };

        store.Save(session);
        var loaded = store.Load();

        Assert.Equal(SessionLoadStatus.Valid, loaded.Status);
        Assert.NotNull(loaded.Session);
        Assert.Equal("ICS", loaded.Session!.Strategy);
        Assert.Equal(privGuid, loaded.Session.PrivateAdapterGuid);
        Assert.Equal("本地连接* 12", loaded.Session.PrivateAdapterNameAtStart);
        Assert.True(loaded.Session.StartedHotspot);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not-valid-json ")]
    [InlineData("{ \"sessionId\": \"abc\" }")]
    [InlineData("{ \"schemaVersion\": 99, \"sessionId\": \"abc\", \"tunGuid\": \"11111111-1111-4111-8111-111111111111\" }")]
    [InlineData("{ \"schemaVersion\": 1, \"sessionId\": \"\", \"tunGuid\": \"00000000-0000-0000-0000-000000000000\" }")]
    [InlineData("{ \"schemaVersion\": 1, \"strategy\": \"UnknownStrategy\", \"sessionId\": \"abc\", \"tunGuid\": \"11111111-1111-4111-8111-111111111111\" }")]
    [InlineData("{ \"schemaVersion\": 1, \"strategy\": \"ICS\", \"sessionId\": \"abc\", \"tunGuid\": \"11111111-1111-4111-8111-111111111111\", \"privateAdapterGuid\": \"00000000-0000-0000-0000-000000000000\" }")]
    public void JsonSessionStore_MalformedOrUnknownSchema_ReturnsCorruptedAndPreservesFile(string rawContent)
    {
        Directory.CreateDirectory(_tempDir);
        var paths = new StoragePaths(_tempDir);
        File.WriteAllText(paths.SessionFilePath, rawContent);

        var store = new JsonSessionStore(paths);
        var result = store.Load();

        Assert.Equal(SessionLoadStatus.Corrupted, result.Status);
        Assert.NotNull(result.ErrorReason);
        Assert.True(File.Exists(paths.SessionFilePath));
        Assert.Equal(rawContent, File.ReadAllText(paths.SessionFilePath));
    }

    [Fact]
    public void JsonConfigStore_RoundTrip_SaveLoadAndClear()
    {
        var paths = new StoragePaths(_tempDir);
        var store = new JsonConfigStore(paths);

        var initial = store.Load();
        Assert.Equal(ConfigLoadStatus.Missing, initial.Status);
        Assert.Null(initial.Config.DefaultTunGuid);

        var tunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        store.Save(new UserConfig
        {
            SchemaVersion = 1,
            DefaultTunGuid = tunGuid,
            DefaultTunDisplayName = "Mihomo"
        });

        var saved = store.Load();
        Assert.Equal(ConfigLoadStatus.Valid, saved.Status);
        Assert.Equal(tunGuid, saved.Config.DefaultTunGuid);
        Assert.Equal("Mihomo", saved.Config.DefaultTunDisplayName);

        store.Save(new UserConfig { SchemaVersion = 1, DefaultTunGuid = null, DefaultTunDisplayName = null });
        var cleared = store.Load();
        Assert.Equal(ConfigLoadStatus.Valid, cleared.Status);
        Assert.Null(cleared.Config.DefaultTunGuid);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"schemaVersion\": 2 }")]
    [InlineData("invalid")]
    public void JsonConfigStore_MalformedOrUnknownSchema_ReturnsCorrupted(string rawContent)
    {
        Directory.CreateDirectory(_tempDir);
        var paths = new StoragePaths(_tempDir);
        File.WriteAllText(paths.ConfigFilePath, rawContent);

        var store = new JsonConfigStore(paths);
        var result = store.Load();

        Assert.Equal(ConfigLoadStatus.Corrupted, result.Status);
        Assert.NotNull(result.ErrorReason);
    }
}
