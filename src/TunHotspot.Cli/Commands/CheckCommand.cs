using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Commands;

public sealed class CheckCommand : ICliCommand
{
    private static readonly string[] AllowedFlags = { "--probe-hotspot" };
    private static readonly string[] AllowedValueOptions = { "--tun" };

    private readonly IDeviceCompatibilityAnalyzer _compatibilityAnalyzer;

    public string Name => "check";
    public string Summary => "Check device scenario (ICS_VISIBLE vs ICS_HIDDEN) and TUN sharing compatibility";

    public CheckCommand(IDeviceCompatibilityAnalyzer compatibilityAnalyzer)
    {
        _compatibilityAnalyzer = compatibilityAnalyzer ?? throw new ArgumentNullException(nameof(compatibilityAnalyzer));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot check [options]

Description:
  Evaluates TUN WinRT ConnectionProfile compatibility, Wi-Fi capabilities, and
  classifies whether this PC exposes a legacy 'Local Area Connection*' interface
  (Case1_IcsVisible) or hides its Wi-Fi Direct hotspot interface (Case2_IcsHidden).

  By default, this command is strictly read-only. If Mobile Hotspot is currently Off,
  pass '--probe-hotspot' to temporarily start Mobile Hotspot, inspect Network
  Connections visibility, and immediately turn Mobile Hotspot back Off.

Options:
  --tun <Name|Desc|GUID>   Evaluate a specific TUN adapter by name, description, or GUID
  --probe-hotspot          Temporarily start Mobile Hotspot (when Off) to verify ICS visibility
  --json                   Output structured JSON to stdout
  -h, --help               Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, AllowedFlags, AllowedValueOptions, maxPositionalArgs: 0);

        var tunSelector = args.GetOptionValue("--tun");
        var probeHotspot = args.HasFlag("--probe-hotspot");

        var assessment = await _compatibilityAnalyzer
            .AnalyzeAsync(tunSelector, probeHotspot, cancellationToken)
            .ConfigureAwait(false);

        renderer.WriteSuccess(Name, assessment, args.Json, static (w, a) =>
        {
            w.WriteLine("=== TunHotspot Compatibility & Scenario Check ===");
            w.WriteLine($"Scenario              : {a.Scenario}");
            w.WriteLine($"ICS Visibility        : {a.IcsVisibility} (Source: {a.VisibilityProbeSource})");
            w.WriteLine($"Hotspot Observed      : {a.HotspotStateObserved}" +
                        (a.UsedActiveHotspotProbe ? " (probed temporarily and restored to Off)" : " (passive read-only)"));
            w.WriteLine($"Elevated (Admin)      : {(a.IsElevated ? "Yes" : "No (Standard User)")}");
            if (a.GetUnmanagedConflictWarning() is { } conflictWarning)
            {
                w.WriteLine($"Warning               : {conflictWarning}");
            }
            w.WriteLine();

            w.WriteLine("[Binding Support]");
            w.WriteLine($"  WinRT Supported     : {(a.WinRtSupported ? "Yes (No Admin required)" : "No")}");
            w.WriteLine($"    Detail            : {a.WinRtReason}");
            var icsSupportText = a.IcsOneClickSupported
                ? (a.IsElevated ? "Yes (Admin active)" : "Yes (Requires Administrator)")
                : "No";
            w.WriteLine($"  ICS One-Click       : {icsSupportText}");
            w.WriteLine($"    Detail            : {a.IcsReason}");
            w.WriteLine($"  Recommended Mode    : {a.RecommendedMode}");
            w.WriteLine($"  Recommended Command : {a.RecommendedCommand}");
            w.WriteLine();

            w.WriteLine("[TUN Adapter]");
            if (a.Tun.Detected)
            {
                w.WriteLine($"  Adapter             : {a.Tun.Name} ({a.Tun.Description})");
                w.WriteLine($"  GUID                : {a.Tun.Guid:D}");
                w.WriteLine($"  Status              : {a.Tun.Status} ({a.Tun.ResolutionSource})");
                w.WriteLine($"  WinRT Profile       : {(a.Tun.ProfileFound ? $"{a.Tun.ProfileName} (Capability={a.Tun.TetheringCapability})" : "(none)")}");
                w.WriteLine($"  Visible in ncpa.cpl : {(a.Tun.IcsVisible.HasValue ? (a.Tun.IcsVisible.Value ? "Yes" : "No") : "Unknown")}");
            }
            else
            {
                w.WriteLine("  Detected            : No");
            }
            w.WriteLine();

            w.WriteLine("[Hotspot Private Interface]");
            if (a.HotspotPrivateInterface.Detected)
            {
                var ips = a.HotspotPrivateInterface.IPv4Addresses.Count > 0
                    ? string.Join(", ", a.HotspotPrivateInterface.IPv4Addresses)
                    : "-";
                w.WriteLine($"  Adapter             : {a.HotspotPrivateInterface.Name} ({a.HotspotPrivateInterface.Description})");
                w.WriteLine($"  GUID                : {a.HotspotPrivateInterface.Guid:D}");
                w.WriteLine($"  IPv4                : {ips}");
            }
            else if (a.HotspotPrivateInterface.Ambiguous)
            {
                w.WriteLine($"  Detected            : Ambiguous ({a.HotspotPrivateInterface.CandidateCount} wireless candidates)");
            }
            else
            {
                w.WriteLine("  Detected            : None (Hotspot Off or not active)");
            }
            w.WriteLine();

            w.WriteLine("[Wireless Capabilities]");
            if (a.WirelessCapabilities.Available)
            {
                w.WriteLine($"  Wi-Fi Direct GO     : {a.WirelessCapabilities.WiFiDirectGo ?? "(not reported)"}");
                w.WriteLine($"  Soft AP             : {a.WirelessCapabilities.SoftAp ?? "(not reported)"}");
                w.WriteLine($"  Concurrent STA + GO : {a.WirelessCapabilities.ConcurrentStaAndGo ?? "(not reported)"}");
            }
            else
            {
                w.WriteLine($"  Unavailable         : {a.WirelessCapabilities.Error}");
            }

            if (!string.IsNullOrWhiteSpace(a.Hint))
            {
                w.WriteLine();
                w.WriteLine($"Hint: {a.Hint}");
            }
        });

        return ExitCode.Success;
    }
}
