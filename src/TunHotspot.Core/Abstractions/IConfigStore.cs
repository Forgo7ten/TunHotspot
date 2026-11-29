using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface IConfigStore
{
    string FilePath { get; }
    ConfigLoadResult Load();
    void Save(UserConfig config);
}
