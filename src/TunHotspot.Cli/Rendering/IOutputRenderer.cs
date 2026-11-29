using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Rendering;

public interface IOutputRenderer
{
    void WriteSuccess<T>(string commandName, T data, bool jsonMode, Action<TextWriter, T> humanFormatter);
    void WriteError(string commandName, string errorCode, string message, string? hint, bool jsonMode);
}
