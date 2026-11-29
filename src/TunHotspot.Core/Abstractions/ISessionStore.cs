using TunHotspot.Core.Models;

namespace TunHotspot.Core.Abstractions;

public interface ISessionStore
{
    string FilePath { get; }
    SessionLoadResult Load();
    void Save(SessionRecord session);
    void Delete();
}
