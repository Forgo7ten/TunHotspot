using System.Text;
using TunHotspot.Cli.Commands;
using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Diagnostics;
using TunHotspot.Core.State;
using TunHotspot.Core.Tethering;

namespace TunHotspot.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch
        {
            // Ignore when stdout is redirected without a console handle.
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        var paths = new StoragePaths();
        var sessionStore = new JsonSessionStore(paths);
        var configStore = new JsonConfigStore(paths);
        var adapterProvider = new WindowsNetworkAdapterProvider();
        var tunResolver = new TunAdapterResolver();
        var privateDetector = new HotspotPrivateAdapterDetector();
        var tetheringBackend = new WinRtTetheringBackend();
        var icsBackend = new HNetIcsBackend();

        var controller = new HotspotController(
            adapterProvider,
            tunResolver,
            tetheringBackend,
            icsBackend,
            privateDetector,
            sessionStore,
            configStore);

        var compatibilityAnalyzer = new DeviceCompatibilityAnalyzer(
            adapterProvider,
            tunResolver,
            privateDetector,
            tetheringBackend,
            icsBackend,
            sessionStore,
            configStore);

        var diagnosticsCollector = new WindowsDiagnosticsCollector(
            adapterProvider,
            tetheringBackend,
            icsBackend,
            privateDetector,
            sessionStore,
            configStore,
            paths);

        var commands = new ICliCommand[]
        {
            new StartCommand(controller),
            new StopCommand(controller),
            new StatusCommand(controller),
            new ClientsCommand(controller),
            new AdaptersCommand(adapterProvider, tetheringBackend, configStore),
            new CheckCommand(compatibilityAnalyzer),
            new DiagnoseCommand(diagnosticsCollector),
            new ConfigCommand(configStore, adapterProvider, tunResolver)
        };

        var renderer = new OutputRenderer();
        var dispatcher = new CommandDispatcher(commands, renderer);

        var exitCode = await dispatcher.DispatchAsync(args, cts.Token).ConfigureAwait(false);
        return (int)exitCode;
    }
}
