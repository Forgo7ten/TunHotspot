using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Tests.Fakes;

public sealed class InMemorySessionStore : ISessionStore
{
    public string FilePath { get; } = @"C:\FakeState\session.json";
    public SessionRecord? SavedSession { get; set; }
    public string? CorruptedReason { get; set; }
    public int SaveCount { get; private set; }
    public int DeleteCount { get; private set; }

    public SessionLoadResult Load()
    {
        if (CorruptedReason is not null)
        {
            return new SessionLoadResult(SessionLoadStatus.Corrupted, null, FilePath, CorruptedReason);
        }

        if (SavedSession is null)
        {
            return new SessionLoadResult(SessionLoadStatus.Missing, null, FilePath);
        }

        return new SessionLoadResult(SessionLoadStatus.Valid, SavedSession, FilePath);
    }

    public void Save(SessionRecord session)
    {
        SavedSession = session;
        CorruptedReason = null;
        SaveCount++;
    }

    public void Delete()
    {
        SavedSession = null;
        DeleteCount++;
    }
}

public sealed class InMemoryConfigStore : IConfigStore
{
    public string FilePath { get; } = @"C:\FakeState\config.json";
    public UserConfig? SavedConfig { get; set; }
    public string? CorruptedReason { get; set; }
    public int SaveCount { get; private set; }

    public ConfigLoadResult Load()
    {
        if (CorruptedReason is not null)
        {
            return new ConfigLoadResult(ConfigLoadStatus.Corrupted, new UserConfig(), FilePath, CorruptedReason);
        }

        if (SavedConfig is null)
        {
            return new ConfigLoadResult(ConfigLoadStatus.Missing, new UserConfig(), FilePath);
        }

        return new ConfigLoadResult(ConfigLoadStatus.Valid, SavedConfig, FilePath);
    }

    public void Save(UserConfig config)
    {
        SavedConfig = config;
        CorruptedReason = null;
        SaveCount++;
    }
}
