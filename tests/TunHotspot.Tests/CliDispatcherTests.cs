using System.Net.NetworkInformation;
using System.Text.Json;
using TunHotspot.Cli.Commands;
using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Diagnostics;
using TunHotspot.Core.Models;
using TunHotspot.Core.Tethering;
using TunHotspot.Tests.Fakes;
using Xunit;

namespace TunHotspot.Tests;

public sealed class CliDispatcherTests
{
    private static readonly Guid TunGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid PhysicalWifiGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly Guid PrivateHotspotGuid = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task Dispatch_InvalidArgumentsWithJsonFlag_OutputsValidErrorEnvelopeToStdoutAndReturns1()
    {
        var harness = CreateHarness();

        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { "start", "--unknown-opt", "--json" });

        Assert.Equal(ExitCode.GeneralError, exitCode);
        Assert.Equal(string.Empty, harness.Stderr.ToString());

        using var doc = JsonDocument.Parse(harness.Stdout.ToString());
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("start", doc.RootElement.GetProperty("command").GetString());
        Assert.Equal(
            ErrorCodes.InvalidArguments,
            doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Dispatch_InvalidStartMode_ReturnsInvalidArgumentsError()
    {
        var harness = CreateHarness();

        var res = await harness.RunAndResetAsync("start", "--mode", "bogus", "--json");

        Assert.Equal(ExitCode.GeneralError, res.Code);
        using var doc = JsonDocument.Parse(res.Stdout);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.InvalidArguments, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Dispatch_UnknownCommandInHumanMode_WritesErrorToStderrAndReturns1()
    {
        var harness = CreateHarness();

        var exitCode = await harness.Dispatcher.DispatchAsync(new[] { "bogus" });

        Assert.Equal(ExitCode.GeneralError, exitCode);
        Assert.Equal(string.Empty, harness.Stdout.ToString());
        Assert.Contains("INVALID_ARGUMENTS", harness.Stderr.ToString());
    }

    [Fact]
    public async Task Dispatch_StartStatusClientsStopCycle_JsonMode_MatchesEnvelopeContract()
    {
        var harness = CreateHarness();
        harness.Backend.ConnectedClients.Add(new TetheringClientInfo("11:22:33:44:55:66", new[] { "iPad-Air" }));

        // 1. Start
        var startCode = await harness.RunAndResetAsync("start", "--json");
        Assert.Equal(ExitCode.Success, startCode.Code);
        using (var startDoc = JsonDocument.Parse(startCode.Stdout))
        {
            Assert.True(startDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("start", startDoc.RootElement.GetProperty("command").GetString());
            var data = startDoc.RootElement.GetProperty("data");
            Assert.Equal("On", data.GetProperty("state").GetString());
            Assert.Equal("WinRT", data.GetProperty("strategy").GetString());
            Assert.Equal(TunGuid.ToString("D"), data.GetProperty("tunGuid").GetString());
            Assert.Equal("Mihomo", data.GetProperty("tunAdapterName").GetString());
        }

        // 2. Status
        var statusCode = await harness.RunAndResetAsync("status", "--json");
        Assert.Equal(ExitCode.Success, statusCode.Code);
        using (var statusDoc = JsonDocument.Parse(statusCode.Stdout))
        {
            Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("Managed", statusDoc.RootElement.GetProperty("data").GetProperty("ownership").GetString());
            Assert.Equal("WinRT", statusDoc.RootElement.GetProperty("data").GetProperty("strategy").GetString());
        }

        // 3. Clients
        var clientsCode = await harness.RunAndResetAsync("clients", "--json");
        Assert.Equal(ExitCode.Success, clientsCode.Code);
        using (var clientsDoc = JsonDocument.Parse(clientsCode.Stdout))
        {
            Assert.Equal(1, clientsDoc.RootElement.GetProperty("data").GetProperty("clientCount").GetInt32());
        }

        // 4. Stop
        var stopCode = await harness.RunAndResetAsync("stop", "--json");
        Assert.Equal(ExitCode.Success, stopCode.Code);
        using (var stopDoc = JsonDocument.Parse(stopCode.Stdout))
        {
            Assert.Equal("Off", stopDoc.RootElement.GetProperty("data").GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task Dispatch_StartIcsModeAndCheckCommand_SucceedInJsonAndHumanModes()
    {
        var harness = CreateHarness();
        harness.IcsBackend.IsElevated = true;
        harness.IcsBackend.VisibleAdapterGuids.Add(PrivateHotspotGuid);
        harness.Backend.OnStart = _ =>
        {
            harness.Adapters.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            harness.Adapters.Adapters.Add(new NetworkAdapterInfo
            {
                Guid = PrivateHotspotGuid,
                Name = "本地连接* 12",
                Description = "Microsoft Hosted Network Virtual Adapter",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.137.1" }
            });
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.On);
        };
        harness.Backend.OnStop = _ =>
        {
            harness.Adapters.Adapters.RemoveAll(a => a.Guid == PrivateHotspotGuid);
            return new TetheringOperationOutcome(HotspotOperationStatus.Success, null, HotspotOperationalState.Off);
        };

        // 1. Passive check while Off
        var checkOff = await harness.RunAndResetAsync("check", "--json");
        Assert.Equal(ExitCode.Success, checkOff.Code);
        using (var doc = JsonDocument.Parse(checkOff.Stdout))
        {
            Assert.Equal("UnknownWhileHotspotOff", doc.RootElement.GetProperty("data").GetProperty("scenario").GetString());
        }

        // 2. Start in ICS mode explicitly
        var startIcs = await harness.RunAndResetAsync("start", "--mode", "ics", "--json");
        Assert.Equal(ExitCode.Success, startIcs.Code);
        using (var doc = JsonDocument.Parse(startIcs.Stdout))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("ICS", data.GetProperty("strategy").GetString());
            Assert.Equal(PrivateHotspotGuid.ToString("D"), data.GetProperty("privateAdapterGuid").GetString());
        }

        // 3. Passive check while On -> Case1_IcsVisible
        var checkOn = await harness.RunAndResetAsync("check");
        Assert.Equal(ExitCode.Success, checkOn.Code);
        Assert.Contains("Case1_IcsVisible", checkOn.Stdout);

        // 4. Stop ICS session
        var stopIcs = await harness.RunAndResetAsync("stop");
        Assert.Equal(ExitCode.Success, stopIcs.Code);
        Assert.Contains("ICS Sharing     : Disabled", stopIcs.Stdout);
    }

    [Fact]
    public async Task Dispatch_AdaptersDiagnoseAndConfigCommands_SucceedInBothHumanAndJsonModes()
    {
        var harness = CreateHarness();

        var setRes = await harness.RunAndResetAsync("config", "set-tun", "Mihomo", "--json");
        Assert.Equal(ExitCode.Success, setRes.Code);
        using (var doc = JsonDocument.Parse(setRes.Stdout))
        {
            Assert.Equal(TunGuid.ToString("D"), doc.RootElement.GetProperty("data").GetProperty("defaultTunGuid").GetString());
        }

        var showRes = await harness.RunAndResetAsync("config", "show");
        Assert.Equal(ExitCode.Success, showRes.Code);
        Assert.Contains("Mihomo", showRes.Stdout);

        var clearRes = await harness.RunAndResetAsync("config", "clear-tun");
        Assert.Equal(ExitCode.Success, clearRes.Code);
        Assert.Contains("(not configured)", clearRes.Stdout);

        var adaptersRes = await harness.RunAndResetAsync("adapters", "--json");
        Assert.Equal(ExitCode.Success, adaptersRes.Code);
        using (var doc = JsonDocument.Parse(adaptersRes.Stdout))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("data").GetProperty("displayedCount").GetInt32());
        }

        var diagRes = await harness.RunAndResetAsync("diagnose", "--json");
        Assert.Equal(ExitCode.Success, diagRes.Code);
        using (var doc = JsonDocument.Parse(diagRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("diagnose", doc.RootElement.GetProperty("command").GetString());
            Assert.True(doc.RootElement.GetProperty("data").TryGetProperty("compatibility", out _));
        }
    }

    [Fact]
    public async Task Dispatch_HelpAndVersion_ReturnZero()
    {
        var harness = CreateHarness();

        var ver = await harness.RunAndResetAsync("--version");
        Assert.Equal(ExitCode.Success, ver.Code);
        Assert.Contains("tunhotspot 1.0.0", ver.Stdout);

        var help = await harness.RunAndResetAsync("start", "--help");
        Assert.Equal(ExitCode.Success, help.Code);
        Assert.Contains("--mode <auto|winrt|ics>", help.Stdout);

        var checkHelp = await harness.RunAndResetAsync("check", "--help");
        Assert.Equal(ExitCode.Success, checkHelp.Code);
        Assert.Contains("--probe-hotspot", checkHelp.Stdout);
    }

    [Fact]
    public async Task Dispatch_UnmanagedHotspotWithActiveTun_SurfacesConflictWarningInStatusCheckAndDiagnose()
    {
        var harness = CreateHarness();
        harness.Backend.OperationalState = HotspotOperationalState.On;

        // 1. status (human + JSON)
        var statusHuman = await harness.RunAndResetAsync("status");
        Assert.Equal(ExitCode.Success, statusHuman.Code);
        Assert.Contains("Warning           : Unmanaged Mobile Hotspot is ON while TUN adapter 'Mihomo' is Up.", statusHuman.Stdout);
        Assert.Contains("tunhotspot start --force", statusHuman.Stdout);

        // 2. check (human + JSON)
        var checkHuman = await harness.RunAndResetAsync("check");
        Assert.Equal(ExitCode.Success, checkHuman.Code);
        Assert.Contains("Warning               : Unmanaged Mobile Hotspot is ON while TUN adapter 'Mihomo' is Up.", checkHuman.Stdout);
        Assert.Contains("tunhotspot start --force", checkHuman.Stdout);

        var checkJson = await harness.RunAndResetAsync("check", "--json");
        Assert.Equal(ExitCode.Success, checkJson.Code);
        using (var doc = JsonDocument.Parse(checkJson.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("unmanagedHotspotConflict").GetBoolean());
        }

        // 3. diagnose (human + JSON)
        harness.Diagnostics.Report = harness.Diagnostics.Report with
        {
            HotspotState = HotspotOperationalState.On,
            Compatibility = new CompatibilityAssessment
            {
                Scenario = HotspotScenario.Case2_IcsHidden,
                IcsVisibility = HotspotIcsVisibility.IcsHidden,
                HotspotStateObserved = HotspotOperationalState.On,
                UnmanagedHotspotConflict = true,
                WinRtSupported = false,
                IcsOneClickSupported = true,
                RecommendedMode = RecommendedHotspotMode.ICS,
                RecommendedCommand = "tunhotspot start --mode ics",
                Tun = new TunCompatibilityStatus
                {
                    Detected = true,
                    Guid = TunGuid,
                    Name = "Mihomo",
                    Status = "Up"
                }
            }
        };

        var diagHuman = await harness.RunAndResetAsync("diagnose");
        Assert.Equal(ExitCode.Success, diagHuman.Code);
        Assert.Contains("Warning         : Unmanaged Mobile Hotspot is ON while TUN adapter 'Mihomo' is Up.", diagHuman.Stdout);
        Assert.Contains("tunhotspot start --mode ics --force", diagHuman.Stdout);

        var diagJson = await harness.RunAndResetAsync("diagnose", "--json");
        Assert.Equal(ExitCode.Success, diagJson.Code);
        using (var doc = JsonDocument.Parse(diagJson.Stdout))
        {
            Assert.True(doc.RootElement
                .GetProperty("data")
                .GetProperty("compatibility")
                .GetProperty("unmanagedHotspotConflict")
                .GetBoolean());
        }
    }

    private static CliHarness CreateHarness()
    {
        var adapters = new FakeNetworkAdapterProvider(
            new NetworkAdapterInfo
            {
                Guid = PhysicalWifiGuid,
                Name = "WLAN",
                Description = "Qualcomm FastConnect 7800 Wi-Fi 7 HBS",
                InterfaceType = 71,
                NdisPhysicalMedium = 9,
                IsHardwareInterface = true,
                Status = OperationalStatus.Up,
                IPv4Addresses = new[] { "192.168.1.50" }
            },
            new NetworkAdapterInfo
            {
                Guid = TunGuid,
                Name = "Mihomo",
                Description = "Meta Tunnel",
                InterfaceType = 53,
                IsHardwareInterface = false,
                Status = OperationalStatus.Up,
                IsCandidateTun = true,
                IPv4Addresses = new[] { "198.18.0.1" }
            });

        var backend = new FakeTetheringBackend
        {
            InternetProfile = new ConnectionProfileInfo
            {
                ProfileName = "HomeWiFi",
                NetworkAdapterId = PhysicalWifiGuid,
                ConnectivityLevel = "InternetAccess",
                IsWlanConnectionProfile = true,
                TetheringCapability = HotspotCapability.Enabled,
                IsInternetProfile = true
            }
        };
        backend.RegisterAdapterProfile(new ConnectionProfileInfo
        {
            ProfileName = "Mihomo",
            NetworkAdapterId = TunGuid,
            ConnectivityLevel = "InternetAccess",
            TetheringCapability = HotspotCapability.Enabled
        });

        var icsBackend = new FakeIcsSharingBackend { IsElevated = false };
        icsBackend.VisibleAdapterGuids.Add(PhysicalWifiGuid);
        icsBackend.VisibleAdapterGuids.Add(TunGuid);

        var sessionStore = new InMemorySessionStore();
        var configStore = new InMemoryConfigStore();
        var resolver = new TunAdapterResolver();
        var privateDetector = new HotspotPrivateAdapterDetector();
        var controller = new HotspotController(
            adapters,
            resolver,
            backend,
            icsBackend,
            privateDetector,
            sessionStore,
            configStore,
            operationTimeout: TimeSpan.FromSeconds(1),
            transitionWaitTimeout: TimeSpan.FromMilliseconds(30),
            privateAdapterPollTimeout: TimeSpan.FromMilliseconds(50),
            privateAdapterPollInterval: TimeSpan.FromMilliseconds(10));

        var analyzer = new DeviceCompatibilityAnalyzer(
            adapters,
            resolver,
            privateDetector,
            backend,
            icsBackend,
            sessionStore,
            configStore,
            wirelessProber: _ => Task.FromResult(new WirelessCapabilityProbe
            {
                Available = true,
                WiFiDirectGo = "Supported",
                SoftAp = "Supported"
            }),
            operationTimeout: TimeSpan.FromSeconds(1),
            transitionWaitTimeout: TimeSpan.FromMilliseconds(30),
            privateAdapterPollTimeout: TimeSpan.FromMilliseconds(50),
            privateAdapterPollInterval: TimeSpan.FromMilliseconds(10));

        var diagnostics = new FakeDiagnosticsCollector();

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var renderer = new OutputRenderer(stdout, stderr);

        var commands = new ICliCommand[]
        {
            new StartCommand(controller),
            new StopCommand(controller),
            new StatusCommand(controller),
            new ClientsCommand(controller),
            new AdaptersCommand(adapters, backend, configStore),
            new CheckCommand(analyzer),
            new DiagnoseCommand(diagnostics),
            new ConfigCommand(configStore, adapters, resolver)
        };

        var dispatcher = new CommandDispatcher(commands, renderer, "1.0.0");
        return new CliHarness(dispatcher, adapters, backend, icsBackend, diagnostics, stdout, stderr);
    }

    private sealed class CliHarness
    {
        public CommandDispatcher Dispatcher { get; }
        public FakeNetworkAdapterProvider Adapters { get; }
        public FakeTetheringBackend Backend { get; }
        public FakeIcsSharingBackend IcsBackend { get; }
        public FakeDiagnosticsCollector Diagnostics { get; }
        public StringWriter Stdout { get; }
        public StringWriter Stderr { get; }

        public CliHarness(
            CommandDispatcher dispatcher,
            FakeNetworkAdapterProvider adapters,
            FakeTetheringBackend backend,
            FakeIcsSharingBackend icsBackend,
            FakeDiagnosticsCollector diagnostics,
            StringWriter stdout,
            StringWriter stderr)
        {
            Dispatcher = dispatcher;
            Adapters = adapters;
            Backend = backend;
            IcsBackend = icsBackend;
            Diagnostics = diagnostics;
            Stdout = stdout;
            Stderr = stderr;
        }

        public async Task<(ExitCode Code, string Stdout, string Stderr)> RunAndResetAsync(params string[] args)
        {
            Stdout.GetStringBuilder().Clear();
            Stderr.GetStringBuilder().Clear();
            var code = await Dispatcher.DispatchAsync(args);
            return (code, Stdout.ToString(), Stderr.ToString());
        }
    }
}
