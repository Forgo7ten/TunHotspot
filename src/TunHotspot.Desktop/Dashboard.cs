using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;

namespace TunHotspot.Desktop;

internal enum PowerAction { None, Start, Stop, TakeOver, CleanUp }

internal sealed record Dashboard(HotspotStatusResult Status, IReadOnlyList<NetworkAdapterInfo> Adapters,
    IReadOnlyList<TetheringClientInfo> Clients, Preferences Preferences, bool SettingsInvalid = false,
    bool CliConfigInvalid = false)
{
    public static Dashboard Empty { get; } = new(new(), Array.Empty<NetworkAdapterInfo>(),
        Array.Empty<TetheringClientInfo>(), new());

    public bool On => Status.State == HotspotOperationalState.On;
    public bool Managed => On && Status.Ownership == "Managed";
    public bool Foreign => On && Status.Ownership == "Unmanaged";
    public bool Stale => Status.Ownership == "SessionStale";
    public bool Corrupt => Status.Ownership == "SessionCorrupted";
    public bool Moving => Status.State == HotspotOperationalState.InTransition;
    public bool Unknown => Status.State == HotspotOperationalState.Unknown;
    public bool BadConfig => !Managed && !Stale && !Preferences.TunId.HasValue && CliConfigInvalid;

    // A new preference must never relabel an active CLI/desktop session.
    public Guid? TargetId => Managed || Stale ? Status.TunGuid :
        Preferences.TunId ?? Status.DefaultTunGuid ?? Status.TunGuid;
    public NetworkAdapterInfo? Tun => Adapters.FirstOrDefault(a => a.Guid == TargetId);
    public bool Online => Tun is { Status: OperationalStatus.Up, IsHardwareInterface: false };
    public bool Ambiguous => TargetId == null && Adapters.Count(a =>
        a.Status == OperationalStatus.Up && TunAdapterResolver.IsTunHeuristicMatch(a)) > 1;
    public string AdapterName => Tun?.Name ?? (TargetId == Status.TunGuid ? Status.TunAdapterName : null)
        ?? (TargetId is Guid id ? $"未找到 · {id.ToString("D")[..8]}" : Ambiguous ? "请选择网卡" : "未检测到");
    public string Address => Tun?.IPv4Addresses.FirstOrDefault() ?? "—";
    public string Strategy => Foreign ? "未知" : Managed || Stale
        ? Status.Strategy ?? "未知" : Preferences.Label(Preferences.Mode);
    public string Ownership => Managed ? "TunHotspot" : Foreign ? "未托管" :
        Corrupt ? "会话损坏" : Stale ? "待清理" : "无活动会话";
    public string AdapterState => Tun == null ? "未找到" : Online ? "在线" : "不可用";
    public string Count => Unknown ? "—" : (On ? Math.Max(Status.ClientCount ?? 0, Clients.Count) : 0).ToString();
    public IEnumerable<ClientRow> DeviceRows => Clients.Select(client => new ClientRow(
        client.HostNames.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "未知设备", client.MacAddress));
    public string Capacity => Status.MaxClientCount > 0 ? $"{Count} / {Status.MaxClientCount}" : Count;
    public string EmptyClients => Unknown ? "暂时无法获取设备" : !On ? "开启热点后可查看接入设备" :
        Status.ClientCount > 0 ? "未能读取设备详情" : "暂无设备连接";

    public PowerAction Action => (Status.State, Status.Ownership) switch
    {
        (HotspotOperationalState.On, "Managed") => PowerAction.Stop,
        (HotspotOperationalState.Off, "SessionStale") => PowerAction.CleanUp,
        _ when !Online || BadConfig || SettingsInvalid => PowerAction.None,
        (HotspotOperationalState.On, "Unmanaged") => PowerAction.TakeOver,
        (HotspotOperationalState.Off, "None") => PowerAction.Start,
        _ => PowerAction.None
    };

    public string ActionText => Action switch
    {
        PowerAction.Stop => "关闭热点",
        PowerAction.CleanUp => "清理会话",
        PowerAction.TakeOver => "接管热点",
        PowerAction.Start => "开启热点",
        _ => Foreign ? "接管热点" : Unknown || Moving || Corrupt ? "等待状态" : "开启热点"
    };

    public string Title => Corrupt ? "会话记录损坏" : Unknown ? "热点状态未知" :
        Moving ? "热点正在切换" : Foreign ? "热点未托管" : Managed && !Online ? "TUN 已离线" :
        On ? "移动热点已开启" : "移动热点已关闭";
    public bool Warning => Corrupt || Unknown || Foreign || Stale || !Online || BadConfig || SettingsInvalid;
    public string Summary(DateTimeOffset now)
    {
        if (Corrupt) return "请检查 session.json，暂不允许操作";
        if (Unknown) return "请检查 Windows 移动热点和无线网卡";
        if (Moving) return "正在等待 Windows 确认";
        if (Stale) return "仍有上次共享的记录，清理后可重新开启";
        if (Managed && !Online) return "热点仍在运行，请先关闭热点";
        if (Managed)
        {
            var age = now - Status.StartedAtUtc;
            return age is TimeSpan span && span >= TimeSpan.Zero
                ? $"已运行  {(long)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}    |    本应用托管"
                : "本应用托管";
        }
        if (SettingsInvalid) return "界面设置损坏，请重新保存设置";
        if (BadConfig) return "CLI 配置损坏，请在设置中指定网卡";
        if (Ambiguous) return "有多张在线 TUN 网卡，请在设置中指定";
        if (!Online) return TargetId.HasValue ? "所选网卡不可用，请检查设置或 VPN" : "未检测到 TUN，请先开启 VPN 的 TUN 模式";
        if (Foreign) return "热点已开启，接管会断开现有设备";
        return $"{AdapterName} 已就绪    |    {Strategy}模式";
    }

    public bool RequiresIcs => Action is PowerAction.Stop or PowerAction.CleanUp
        ? string.Equals(Status.Strategy, SessionRecord.IcsStrategy, StringComparison.OrdinalIgnoreCase)
        : Preferences.Mode == HotspotStartMode.Ics;
}

internal sealed record ClientRow(string Name, string MacAddress)
{
    public string Glyph => Name.Contains("phone", StringComparison.OrdinalIgnoreCase) ||
        Name.Contains("android", StringComparison.OrdinalIgnoreCase) ? "\uE8EA" :
        Name.Contains("pad", StringComparison.OrdinalIgnoreCase) ? "\uE70A" : "\uE772";
}
