using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using TunHotspot.Core.Abstractions;
using TunHotspot.Core.Models;

namespace TunHotspot.Core.Adapters;

public sealed class WindowsNetworkAdapterProvider : INetworkAdapterProvider
{
    private static readonly Regex FallbackPseudoFilterRegex = new(
        @"(?i)(teredo|6to4|ip-https|isatap|wan\s*miniport|kernel\s*debug|-0000$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VirtualHardwareExclusionRegex = new(
        @"(?i)(virtual|hyper-v|vmware|virtualbox|wintun|wireguard|tap|tun|meta\s*tunnel|mihomo|clash|sing.?box|openvpn|wi-fi\s*direct\s*virtual|loopback)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public IReadOnlyList<NetworkAdapterInfo> GetAdapters()
    {
        var netInterfacesByGuid = LoadNetworkInterfacesByGuid();

        try
        {
            var wmiAdapters = QueryWmiAdapters(netInterfacesByGuid);
            if (wmiAdapters.Count > 0)
            {
                return wmiAdapters;
            }
        }
        catch
        {
            // Fall back cleanly if WMI root\StandardCimv2 is unavailable on a stripped OS.
        }

        return BuildFallbackAdapters(netInterfacesByGuid.Values);
    }

    private static Dictionary<Guid, NetworkInterface> LoadNetworkInterfacesByGuid()
    {
        var map = new Dictionary<Guid, NetworkInterface>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (Guid.TryParse(ni.Id, out var guid) && !map.ContainsKey(guid))
                {
                    map[guid] = ni;
                }
            }
        }
        catch
        {
            // Ignore transient enumeration errors; map may remain partial or empty.
        }

        return map;
    }

    private static IReadOnlyList<NetworkAdapterInfo> QueryWmiAdapters(
        IReadOnlyDictionary<Guid, NetworkInterface> netInterfacesByGuid)
    {
        var results = new List<NetworkAdapterInfo>();
        var seen = new HashSet<Guid>();

        using var searcher = new ManagementObjectSearcher(
            @"\\.\root\StandardCimv2",
            "SELECT Name, InterfaceDescription, InterfaceGuid, InterfaceIndex, InterfaceType, NdisPhysicalMedium, HardwareInterface, Hidden FROM MSFT_NetAdapter");

        using var collection = searcher.Get();
        foreach (var item in collection)
        {
            if (item is not ManagementBaseObject mo)
            {
                continue;
            }

            using (mo)
            {
                var guidText = Convert.ToString(mo["InterfaceGuid"]);
                if (!Guid.TryParse(guidText, out var guid) || guid == Guid.Empty || !seen.Add(guid))
                {
                    continue;
                }

                var wmiName = Convert.ToString(mo["Name"]) ?? string.Empty;
                var wmiDesc = Convert.ToString(mo["InterfaceDescription"]) ?? string.Empty;

                if (wmiName.EndsWith("-0000", StringComparison.OrdinalIgnoreCase) ||
                    wmiDesc.EndsWith("-0000", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int? ifIndex = mo["InterfaceIndex"] is not null
                    ? Convert.ToInt32(mo["InterfaceIndex"])
                    : null;
                int ifType = mo["InterfaceType"] is not null
                    ? Convert.ToInt32(mo["InterfaceType"])
                    : 0;
                uint? physicalMedium = mo["NdisPhysicalMedium"] is not null
                    ? Convert.ToUInt32(mo["NdisPhysicalMedium"])
                    : null;
                bool isHardware = mo["HardwareInterface"] is bool hw && hw;
                bool isHidden = mo["Hidden"] is bool hidden && hidden;

                var status = OperationalStatus.NotPresent;
                IReadOnlyList<string> ipv4 = Array.Empty<string>();
                var name = wmiName;
                var description = wmiDesc;

                if (netInterfacesByGuid.TryGetValue(guid, out var ni))
                {
                    status = ni.OperationalStatus;
                    ipv4 = ExtractIPv4Addresses(ni);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = ni.Name;
                    }
                    if (string.IsNullOrWhiteSpace(description))
                    {
                        description = ni.Description;
                    }
                    if (ifType == 0)
                    {
                        ifType = (int)ni.NetworkInterfaceType;
                    }
                }

                results.Add(new NetworkAdapterInfo
                {
                    Guid = guid,
                    Name = name,
                    Description = description,
                    InterfaceIndex = ifIndex,
                    InterfaceType = ifType,
                    NdisPhysicalMedium = physicalMedium,
                    IsHardwareInterface = isHardware,
                    IsHidden = isHidden,
                    Status = status,
                    IPv4Addresses = ipv4,
                    IsCandidateTun = !isHardware && TunAdapterResolver.IsTunHeuristicMatch(name, description)
                });
            }
        }

        return results
            .OrderByDescending(a => a.Status == OperationalStatus.Up)
            .ThenByDescending(a => a.IsCandidateTun)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static IReadOnlyList<NetworkAdapterInfo> BuildFallbackAdapters(
        IEnumerable<NetworkInterface> interfaces)
    {
        var results = new List<NetworkAdapterInfo>();

        foreach (var ni in interfaces)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            if (!Guid.TryParse(ni.Id, out var guid) || guid == Guid.Empty)
            {
                continue;
            }

            var name = ni.Name ?? string.Empty;
            var description = ni.Description ?? string.Empty;

            if (FallbackPseudoFilterRegex.IsMatch(name) || FallbackPseudoFilterRegex.IsMatch(description))
            {
                continue;
            }

            int? ifIndex = null;
            IReadOnlyList<string> ipv4 = Array.Empty<string>();
            try
            {
                var ipProps = ni.GetIPProperties();
                ipv4 = ExtractIPv4Addresses(ipProps);
                var v4Props = ipProps.GetIPv4Properties();
                if (v4Props is not null)
                {
                    ifIndex = v4Props.Index;
                }
            }
            catch
            {
                // Ignore per-interface IP property query errors.
            }

            var isPhysicalType = ni.NetworkInterfaceType is
                NetworkInterfaceType.Ethernet or
                NetworkInterfaceType.Wireless80211 or
                NetworkInterfaceType.GigabitEthernet or
                NetworkInterfaceType.FastEthernetT or
                NetworkInterfaceType.FastEthernetFx;

            bool isHardware = isPhysicalType &&
                !VirtualHardwareExclusionRegex.IsMatch($"{name} {description}");

            uint? medium = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 9u : null;

            results.Add(new NetworkAdapterInfo
            {
                Guid = guid,
                Name = name,
                Description = description,
                InterfaceIndex = ifIndex,
                InterfaceType = (int)ni.NetworkInterfaceType,
                NdisPhysicalMedium = medium,
                IsHardwareInterface = isHardware,
                IsHidden = false,
                Status = ni.OperationalStatus,
                IPv4Addresses = ipv4,
                IsCandidateTun = !isHardware && TunAdapterResolver.IsTunHeuristicMatch(name, description)
            });
        }

        return results
            .OrderByDescending(a => a.Status == OperationalStatus.Up)
            .ThenByDescending(a => a.IsCandidateTun)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> ExtractIPv4Addresses(NetworkInterface ni)
    {
        try
        {
            return ExtractIPv4Addresses(ni.GetIPProperties());
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> ExtractIPv4Addresses(IPInterfaceProperties ipProperties)
    {
        var list = new List<string>();
        foreach (var unicast in ipProperties.UnicastAddresses)
        {
            if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(unicast.Address))
            {
                list.Add(unicast.Address.ToString());
            }
        }

        return list;
    }
}
