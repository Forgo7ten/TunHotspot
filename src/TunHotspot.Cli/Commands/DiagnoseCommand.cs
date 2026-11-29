using TunHotspot.Cli.Parsing;
using TunHotspot.Cli.Rendering;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Commands;

public sealed class DiagnoseCommand : ICliCommand
{
    private readonly IDiagnosticsCollector _diagnosticsCollector;

    public string Name => "diagnose";
    public string Summary => "Collect a read-only diagnostic snapshot of adapters, WinRT profiles, and ICS visibility";

    public DiagnoseCommand(IDiagnosticsCollector diagnosticsCollector)
    {
        _diagnosticsCollector = diagnosticsCollector ?? throw new ArgumentNullException(nameof(diagnosticsCollector));
    }

    public string GetHelpText() =>
@"Usage:
  tunhotspot diagnose [options]

Description:
  Collects a comprehensive read-only diagnostic snapshot including OS state,
  state file integrity, passive scenario compatibility assessment, Windows
  ConnectionProfiles, TetheringCapability per profile, Wi-Fi Direct / SoftAP
  wireless capabilities, and Network Connections / HNetCfg visibility.

Options:
  --json       Output structured JSON to stdout
  -h, --help   Show help for this command" + Environment.NewLine;

    public async Task<ExitCode> ExecuteAsync(
        CliArguments args,
        IOutputRenderer renderer,
        CancellationToken cancellationToken = default)
    {
        args.EnsureAllowedOptions(Name, allowedFlags: null, allowedValueOptions: null, maxPositionalArgs: 0);

        var report = await _diagnosticsCollector.CollectAsync(cancellationToken).ConfigureAwait(false);

        renderer.WriteSuccess(Name, report, args.Json, static (w, r) =>
        {
            w.WriteLine("=== TunHotspot Read-Only Diagnostics ===");
            w.WriteLine($"Timestamp (UTC)   : {r.TimestampUtc:O}");
            w.WriteLine($"OS                : {r.OsVersion} ({r.Architecture})");
            w.WriteLine($"Elevated (Admin)  : {(r.IsElevated ? "Yes" : "No (Standard User)")}");
            w.WriteLine($"State Directory   : {r.StateDirectory}");
            w.WriteLine();

            w.WriteLine("[State & Hotspot]");
            w.WriteLine($"  Hotspot State   : {r.HotspotState} (Clients: {r.HotspotClientCount?.ToString() ?? "-"} / {r.HotspotMaxClientCount?.ToString() ?? "-"})");
            w.WriteLine($"  Session File    : {r.SessionStatus}" +
                        (r.ActiveSession is not null ? $" (Strategy={r.ActiveSession.Strategy}, TUN={r.ActiveSession.TunAdapterNameAtStart}, GUID={r.ActiveSession.TunGuid:D})" : string.Empty) +
                        (r.SessionError is not null ? $" [{r.SessionError}]" : string.Empty));
            w.WriteLine($"  Config File     : {r.ConfigStatus}" +
                        (r.Config?.DefaultTunGuid is Guid g ? $" (Default={r.Config.DefaultTunDisplayName ?? g.ToString("D")}, GUID={g:D})" : string.Empty) +
                        (r.ConfigError is not null ? $" [{r.ConfigError}]" : string.Empty));
            w.WriteLine($"  Internet Profile: {(r.InternetProfile is not null ? $"{r.InternetProfile.ProfileName} ({r.InternetProfile.NetworkAdapterId})" : "(none)")}");
            w.WriteLine();

            w.WriteLine("[Compatibility & Scenario Classification]");
            w.WriteLine($"  Scenario        : {r.Compatibility.Scenario}");
            w.WriteLine($"  ICS Visibility  : {r.Compatibility.IcsVisibility} (Source: {r.Compatibility.VisibilityProbeSource})");
            w.WriteLine($"  WinRT Supported : {(r.Compatibility.WinRtSupported ? "Yes" : "No")} - {r.Compatibility.WinRtReason}");
            w.WriteLine($"  ICS One-Click   : {(r.Compatibility.IcsOneClickSupported ? "Yes" : "No")} - {r.Compatibility.IcsReason}");
            w.WriteLine($"  Recommended     : {r.Compatibility.RecommendedMode} ({r.Compatibility.RecommendedCommand})");
            if (r.Compatibility.GetUnmanagedConflictWarning() is { } conflictWarning)
            {
                w.WriteLine($"  Warning         : {conflictWarning}");
            }
            if (!string.IsNullOrWhiteSpace(r.Compatibility.Hint))
            {
                w.WriteLine($"  Hint            : {r.Compatibility.Hint}");
            }
            w.WriteLine();

            w.WriteLine("[Wireless Capabilities]");
            if (r.WirelessCapabilities.Available)
            {
                w.WriteLine($"  Soft AP               : {r.WirelessCapabilities.SoftAp ?? "(not reported)"}");
                w.WriteLine($"  Wi-Fi Direct Device   : {r.WirelessCapabilities.WiFiDirectDevice ?? "(not reported)"}");
                w.WriteLine($"  Wi-Fi Direct GO       : {r.WirelessCapabilities.WiFiDirectGo ?? "(not reported)"}");
                w.WriteLine($"  Concurrent STA and GO : {r.WirelessCapabilities.ConcurrentStaAndGo ?? "(not reported)"}");
            }
            else
            {
                w.WriteLine($"  Unavailable           : {r.WirelessCapabilities.Error}");
            }
            w.WriteLine();

            w.WriteLine($"[Connection Profiles ({r.Profiles.Count})]");
            foreach (var p in r.Profiles)
            {
                var internetTag = p.IsInternetProfile ? " [Internet]" : string.Empty;
                w.WriteLine($"  - {p.ProfileName}{internetTag} | AdapterId={p.NetworkAdapterId?.ToString("D") ?? "none"} | Connectivity={p.ConnectivityLevel} | Capability={p.TetheringCapability}");
            }
            w.WriteLine();

            var notableAdapters = r.Adapters.Where(a => !a.IsHidden || a.IsCandidateTun || a.IsWiFi).ToList();
            w.WriteLine($"[Network Adapters ({notableAdapters.Count} visible / {r.Adapters.Count} total)]");
            foreach (var a in notableAdapters)
            {
                var tags = new List<string>();
                if (a.IsCandidateTun) tags.Add("TUN");
                if (a.IsWiFi) tags.Add("Wi-Fi");
                if (a.IsHardwareInterface) tags.Add("HW");
                var tagStr = tags.Count > 0 ? $" [{string.Join(",", tags)}]" : string.Empty;
                var ipv4Str = a.IPv4Addresses.Count > 0 ? string.Join(",", a.IPv4Addresses) : "-";
                w.WriteLine($"  - {a.Name}{tagStr} ({a.Description}) | Status={a.Status} | IPv4={ipv4Str} | Profile={a.MatchedProfileName ?? "-"} | Cap={a.TetheringCapability?.ToString() ?? "-"} | GUID={a.Guid:D}");
            }
            w.WriteLine();

            w.WriteLine($"[Legacy ICS / Network Connections Probe (Source: {r.HNetCfg.Source})]");
            if (r.HNetCfg.Available)
            {
                if (!string.IsNullOrWhiteSpace(r.HNetCfg.HNetError))
                {
                    w.WriteLine($"  Note: Direct HNetCfg COM required elevation ({r.HNetCfg.HNetError}); used read-only Shell Connections Folder fallback.");
                }

                w.WriteLine($"  Enumerated {r.HNetCfg.Connections.Count} connection(s) in Network Connections (ncpa.cpl):");
                foreach (var c in r.HNetCfg.Connections)
                {
                    var shareText = c.SharingEnabled.HasValue
                        ? (c.SharingEnabled.Value ? $"Enabled ({c.SharingConnectionType})" : "Disabled")
                        : "Unreadable (standard user)";
                    var guidLabel = string.IsNullOrWhiteSpace(c.Guid) ? "(unmapped)" : c.Guid;
                    w.WriteLine($"  - {c.Name} ({c.DeviceName}) | GUID={guidLabel} | Sharing={shareText}");
                }
            }
            else
            {
                w.WriteLine($"  Degraded / Unavailable: {r.HNetCfg.Error}");
            }
        });

        return ExitCode.Success;
    }
}
