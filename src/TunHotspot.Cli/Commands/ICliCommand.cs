using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Commands;

public interface ICliCommand
{
    string Name { get; }
    string Summary { get; }
    string GetHelpText();
    Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default);
}
