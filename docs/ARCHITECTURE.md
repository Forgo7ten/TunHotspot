# TunHotspot 架构与技术实现文档

本文档描述 `TunHotspot` 当前代码库的工程结构、核心抽象接口、跨系统枚举关联实现、WinRT 与传统 ICS 双后端内部机制、状态持久化及单元测试架构。外部功能规格与命令行契约参见 [SPECIFICATION.md](./SPECIFICATION.md)。

---

## 1. 技术栈选型与工程结构

### 1.1 原生 C# / .NET 6 WinRT 与 COM 互操作选型

`TunHotspot` 采用 `net6.0-windows10.0.19041.0` 目标框架（Target Framework Moniker），直接在同一原生进程内集成 Windows Runtime（WinRT）、WMI 与 COM 接口：

1. **编译期原生 WinRT 投影**：由 Windows SDK 投影直接访问 `Windows.Networking.Connectivity` 与 `Windows.Networking.NetworkOperators` 命名空间，通过原生 `async/await` 等待 `IAsyncOperation<T>` 异步状态转换，具备完整的编译期类型检查与确定性的异常传播；
2. **进程内 WMI / COM 统一互操作**：在同一托管进程内完成 `MSFT_NetAdapter` WMI 查询、`HNetCfg.HNetShare` COM 互操作以及独立 STA 线程下的 `Shell.Application` 连接文件夹枚举，无需拼装外部脚本或拉起额外宿主子进程；
3. **零外部运行时依赖分发**：CLI 解析与 JSON 序列化全部基于 .NET BCL（`System.Text.Json`）实现，支持发布为独立的 `win-x64` 单文件可执行程序。

### 1.2 解决方案目录与项目边界

解决方案 `TunHotspot.sln` 包含三个项目：

```text
TunHotspot/
├── src/
│   ├── TunHotspot.Core/                 # 核心领域逻辑与操作系统适配层
│   │   ├── Abstractions/                # 外部系统隔离接口
│   │   ├── Adapters/                    # WMI/NetworkInterface 网卡枚举、TUN 解析、热点私有口检测
│   │   ├── Diagnostics/                 # 设备场景兼容性分析器、只读环境诊断采集器
│   │   ├── Models/                      # 领域记录类型、状态/兼容性模型、错误码与异常
│   │   ├── State/                       # 状态目录定位与 JSON 原子读写存储
│   │   └── Tethering/                   # WinRT 后端、HNetCfg ICS 后端与 HotspotController 编排器
│   └── TunHotspot.Cli/                  # 零第三方运行时依赖的 CLI 入口
│       ├── Commands/                    # 严格按子命令拆分的独立命令处理器
│       ├── Parsing/                     # 命令行词法解析与统一命令调度器
│       ├── Properties/PublishProfiles/  # win-x64 自包含单文件发布配置
│       └── Rendering/                   # 人类可读文本渲染与标准 JSON 信封输出器
└── tests/
    └── TunHotspot.Tests/                # 基于内存 Fake 的 xUnit 单元测试集
```

### 1.3 核心隔离接口（Seams）与职责矩阵

| 接口 / 核心类 | 所在命名空间 | 实现类 | 核心职责 |
|---|---|---|---|
| `INetworkAdapterProvider` | `TunHotspot.Core.Abstractions` | `WindowsNetworkAdapterProvider` | 联合 WMI `MSFT_NetAdapter` 与 `.NET NetworkInterface` 枚举本机网卡与单播 IPv4 |
| `ITetheringBackend` / `ITetheringManagerHandle` | `TunHotspot.Core.Abstractions` | `WinRtTetheringBackend` | 封装 WinRT `ConnectionProfile` 精确查找、能力读取、热点启停轮询与已连接设备查询 |
| `IIcsSharingBackend` | `TunHotspot.Core.Abstractions` | `HNetIcsBackend` | 封装管理员权限检测、只读连接文件夹可见性探测（`HNetCfg` + Shell 回退）以及 ICS 启用/解绑 |
| `IDeviceCompatibilityAnalyzer` | `TunHotspot.Core.Abstractions` | `DeviceCompatibilityAnalyzer` | 执行被动或主动（`--probe-hotspot`）热点私有口探测，输出 `Case1_IcsVisible` / `Case2_IcsHidden` 评估 |
| `ISessionStore` / `IConfigStore` | `TunHotspot.Core.Abstractions` | `JsonSessionStore`, `JsonConfigStore` | 提供 `session.json` 与 `config.json` 的 Schema 校验读取、原子替换保存与删除 |
| `IDiagnosticsCollector` | `TunHotspot.Core.Abstractions` | `WindowsDiagnosticsCollector` | 汇总系统信息、网卡/Profile 映射、`netsh wlan` 无线能力与被动兼容性快照 |

CLI 层每个子命令均实现统一的 `ICliCommand` 接口，严格拆分至独立文件：
`StartCommand`、`StopCommand`、`StatusCommand`、`ClientsCommand`、`AdaptersCommand`、`CheckCommand`、`DiagnoseCommand`、`ConfigCommand`。

---

## 2. 网卡枚举、TUN 识别与热点私有口检测实现

### 2.1 WMI 与 `NetworkInterface` 联合枚举（`WindowsNetworkAdapterProvider`）

1. **主路径（WMI 联合关联）**：
   - 通过 `System.Management.ManagementObjectSearcher` 查询命名空间 `\\.\root\StandardCimv2`：
     ```sql
     SELECT Name, InterfaceDescription, InterfaceGuid, InterfaceIndex, InterfaceType, NdisPhysicalMedium, HardwareInterface, Hidden FROM MSFT_NetAdapter
     ```
   - 自动剔除 `Name` 或 `InterfaceDescription` 以 `-0000` 结尾的 NDIS 轻量级筛选器（WFP / Native WiFi Filter / QoS Packet Scheduler）伪接口项。
   - 按解析后的 `Guid` 关联 `System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()`，补充实时 `OperationalStatus` 与非回环 IPv4 单播地址列表（`AddressFamily.InterNetwork`）。
2. **精简系统降级回退（`BuildFallbackAdapters`）**：
   - 当精简版系统缺失 WMI 服务或查询异常时，直接基于 `NetworkInterface.GetAllNetworkInterfaces()` 构造列表，并通过正则 `(?i)(teredo|6to4|ip-https|isatap|wan\s*miniport|kernel\s*debug|-0000$)` 及回环类型过滤伪接口，结合虚拟网卡关键字排除推断 `IsHardwareInterface`。
3. **无线属性判定**：
   - `NetworkAdapterInfo.IsWiFi` 在 `InterfaceType == 71`（IEEE 802.11）或 `NdisPhysicalMedium is 9u or 1u`（`NdisPhysicalMediumNative802_11` / `NdisPhysicalMediumWirelessLan`）时为 `true`。

### 2.2 TUN 启发式匹配（`TunAdapterResolver`）

在未显式指定 `--tun` 且未保存 `defaultTunGuid` 时，针对 `Status == OperationalStatus.Up && !IsHardwareInterface` 的虚拟网卡，对 `"{Name} {Description}"` 执行编译期文化无关正则匹配：

```regex
(?i)(wintun|wireguard|meta\s*tunnel|mihomo|clash|sing.?box|openvpn|(^|[\s_-])tun([\s_-]|$)|tap)
```

### 2.3 热点私有接口结构化检测（`HotspotPrivateAdapterDetector`）

为避免跨语言、跨驱动重枚举时因硬编码接口名（如 `WLAN 5`、`本地连接* 12`）或固定网关 IP（如 `192.168.137.1`）导致误判，`HotspotPrivateAdapterDetector` 纯粹依据 `Guid` 集合排除与结构属性识别活跃热点私有接口：

1. **基础在线与身份排除**：要求 `Guid != Guid.Empty`、`Status == OperationalStatus.Up`、`!IsCandidateTun`，且 `Guid` 不等于目标 `excludedTunGuid`。
2. **上游网卡精确排除**：收集 `internetProfile` 以及所有满足 `IsInternetProfile == true`、`IsWlanConnectionProfile == true` 或 `ConnectivityLevel == "InternetAccess"` 的 `ConnectionProfile` 所关联的 `NetworkAdapterId` 并予以排除。
   - 关键机制：即使三层 TUN 接管默认路由使 TUN 成为当前的 `GetInternetConnectionProfile()`，连接路由器的物理 Wi-Fi STA 接口（如 `WLAN`）在 NLA 中依然保留 `IsWlanConnectionProfile == true` 的 WLAN 配置文件；而 Wi-Fi Direct GO 接口（如 `WLAN 5`）或旧式 Hosted Network 虚拟接口不会持有 WLAN STA Profile，从而能够 100% 区分同一张无线网卡上的上游 STA 口与下游热点 GO 口。
3. **无线/热点媒介特征**：要求 `adapter.IsWiFi == true` 或 `Description` 匹配 `(?i)(Hosted\s*Network|Wi-Fi\s*Direct|Mobile\s*Hotspot|Virtual\s*WiFi)`（兼容将 `InterfaceType` 报告为以太网 `6` 的旧版 `Microsoft Hosted Network Virtual Adapter`）。
4. **有效私有 IPv4 校验**：至少包含一个非空、非 APIPA（`!StartsWith("169.254.")`）、非回环（`!StartsWith("127.")`）且非 `0.0.0.0` 的 IPv4 地址。
5. **启动前后快照差分优选**：当热点由 `Off -> On` 转换且传入启动前已处于 `Up` 状态的网卡集合 `preStartUpAdapterGuids` 时，若存在新变为 `Up` 的候选网卡（`!preStartUpAdapterGuids.Contains(Guid)`），优先收敛至新上线集合；最终仅当唯一命中 `1` 个候选（`FoundUnique`）时允许执行 ICS 绑定，命中多个时返回 `Ambiguous` 拒绝猜测。

---

## 3. WinRT 热点后端内部实现（`WinRtTetheringBackend`）

### 3.1 `ConnectionProfile` 连通性打分与精确发现

同一网卡在 Windows NLA 中可能同时残留历史或局部连接 Profile。`WinRtTetheringBackend` 按连通性等级赋予权重分以选取最优活跃 Profile：

- `InternetAccess`：`40` 分
- `ConstrainedInternetAccess`：`30` 分
- `LocalAccess`：`20` 分
- `None`：`10` 分
- 若同时为当前全局 `GetInternetConnectionProfile()`：额外 `+5` 分。

按目标 `adapterGuid` 查找 `ConnectionProfile` 的三步流程：

1. 检查 `NetworkInformation.GetInternetConnectionProfile()` 的 `NetworkAdapter?.NetworkAdapterId == adapterGuid`；
2. 遍历 `NetworkInformation.GetConnectionProfiles()` 中所有 `NetworkAdapter?.NetworkAdapterId == adapterGuid` 的项，取最高分匹配；
3. **同 GUID 兼容性兜底**：若上述两步均未命中（部分 Windows 版本不会在 `GetConnectionProfiles()` 中列出特定虚拟网卡），遍历 `NetworkInformation.GetHostNames()`，定位 `IPInformation?.NetworkAdapter?.NetworkAdapterId == adapterGuid` 的 `NetworkAdapter` 实例，调用 `await netAdapter.GetConnectedProfileAsync()`，并再次严格校验返回的 `connectedProfile.NetworkAdapter.NetworkAdapterId == adapterGuid`。

在创建适配器专属管理器（`TryCreateManagerForAdapterAsync`）时执行二次 `NetworkAdapterId` 相等断言，从代码层面杜绝任何跨网卡回退。

### 3.2 异步启停与状态轮询参数

- **状态轮询间隔（`PollInterval`）**：`300 ms`
- **启停状态确认超时（`_operationTimeout`）**：默认 `40 s`。`StartAsync` / `StopAsync` 在等待 `StartTetheringAsync()` / `StopTetheringAsync()` 返回 `TetheringOperationStatus.Success` 后，继续以 `300 ms` 轮询 `TetheringOperationalState` 直至确认到达 `On` 或 `Off`（若读取状态时旧 COM 代理失效则自动通过同一 `ConnectionProfile` 重建 `NetworkOperatorTetheringManager` 刷新读取）。
- **过渡态等待超时（`_transitionWaitTimeout`）**：默认 `5 s`。操作前若观测到 `InTransition`，最多等待 `5 s` 让系统落入稳定态。

---

## 4. 传统 ICS 后端与免提权可见性探测实现（`HNetIcsBackend`）

### 4.1 管理员权限下的 `HNetCfg.HNetShare` COM 互操作

在进程具备 `WindowsBuiltInRole.Administrator` 权限时，`HNetIcsBackend` 通过晚期绑定反射调用系统注册的 `HNetCfg.HNetShare` COM 组件：

1. 调用 `EnumEveryConnection()` 遍历连接集合；
2. 对每个连接调用 `NetConnectionProps(conn)` 读取 `Name`、`Guid`（花括号格式 `{GUID}`）与 `DeviceName`；
3. 调用 `INetSharingConfigurationForINetConnection(conn)` 获取共享配置对象，读取 `SharingEnabled` 与 `SharingConnectionType`（`0` = `ICSSHARINGTYPE_PUBLIC`，`1` = `ICSSHARINGTYPE_PRIVATE`）；
4. **启用共享（`EnableSharing`）**：
   - 精确匹配 `publicTunGuid` 与 `privateHotspotGuid`；任一缺失即抛出 `ICS_INTERFACE_NOT_VISIBLE`（退出码 `3`）。
   - 若两者已处于 `(Public=0, Private=1)` 且无其他连接开启共享，直接幂等返回。
   - **精细化冲突判定**：在 `Case1_IcsVisible` 设备上，Windows `icssvc` 将移动热点从 `Off` 切换为 `On` 时，常自动将物理上网卡设为 `PUBLIC (0)`、热点私有口设为 `PRIVATE (1)`。因此 `EnableSharing` 区分两类已有共享：
     - **其他私有端共享（`SharingRole == Private` 且非当前热点口，如 VMware `VMnet8` 或共享以太网）**：未传 `--force` 时始终抛出 `HOTSPOT_CONFLICT`（退出码 `4`），绝不静默覆盖用户的局域网/虚拟机共享；
     - **其他公共端共享（`SharingRole == Public` 且非目标 TUN，如系统刚为热点自动绑定的物理网卡）**：当 `allowReplaceExistingPublic == true`（由 `HotspotController` 在启动热点或幂等重验时传入）或 `forceClearExisting == true` 时允许平滑替换为目标 TUN；否则仍抛出 `HOTSPOT_CONFLICT`。
   - **最小差异切换（Minimal-Diff）**：变更前记录全部已启用共享连接的快照 `(Guid, Config, Role)`。若 `privateHotspotGuid` 当前已处于 `SharingEnabled == true && SharingRole == Private (1)`，**绝不对其调用 `DisableSharing()` 再重新 `EnableSharing(1)`**，从而避免热点接口（`192.168.137.1`）发生不必要的 DHCP/DNS 抖动；仅按需停用待替换的旧公共端（及 `--force` 下冲突的私有端），并对未处于目标角色的端点调用 `EnableSharing(0/1)`。
   - **写入后读回校验（Read-Back Verification）**：变更执行完毕后，重新调用 `INetSharingConfigurationForINetConnection` 获取最新配置对象，实时校验 `publicTunGuid` 为 `(Enabled=true, Role=Public)` 且 `privateHotspotGuid` 为 `(Enabled=true, Role=Private)`；若不一致则立即抛出 `START_FAILED` 触发回滚。
   - **失败快照回滚（Snapshot Rollback）**：若变更或读回校验阶段抛出异常，`catch` 块按最小差异尽力恢复变更前的共享快照（先撤销本次新变更的目标端点状态，再按 `Public -> Private` 顺序恢复原快照连接）。
5. **解除共享（`DisableSharing`）**：按“先 `privateHotspotGuid`、后 `publicTunGuid`”顺序仅对当前会话记录的两个 `Guid` 调用 `DisableSharing()`，不触碰其他连接；所有 COM RCW 包装对象均在 `finally` 块中逆序调用 `Marshal.ReleaseComObject` 释放。

### 4.2 标准用户权限下的“网络连接”Shell 文件夹只读回退探测

在标准用户（非管理员）上下文中，直接调用 `HNetCfg.HNetShare.EnumEveryConnection()` 会因 COM 安全权限限制抛出 `0x80070005 (E_ACCESSDENIED)`。为使标准用户在执行 `tunhotspot check` 与 `tunhotspot diagnose` 时仍能准确判断某个网卡（包括 `TUN` 与活跃热点私有接口 `WLAN 5` / `本地连接*`）是否暴露在 `ncpa.cpl` 中，`HNetIcsBackend.ProbeVisibility` 实现了两级只读回退机制：

1. **优先尝试 `HNetCfg.HNetShare.EnumEveryConnection()`**：管理员下直接返回权威 `{GUID}` 集合与实时共享角色（`Source = HNetCfg`）。
2. **回退至 Windows Shell“网络连接”虚拟文件夹 + 注册表关联（`Source = ShellConnectionsFolder`）**：
   - **注册表只读映射**：标准用户对 `HKLM\SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\<GUID>\Connection` 拥有只读访问权限，其中 `Name` 键值记录了 Windows 网络连接管理器（Netman）为每个网络接口分配的唯一连接显示名（当存在同名历史残留键时，优先绑定当前在线 `adapters` 中存在的 `Guid`）。
   - **独立 STA 线程枚举 Shell 命名空间**：由于 `.NET` 异步控制台延续默认运行在 MTA 线程池线程上，而 `Shell.Application` 属于 STA 外壳组件，代码通过专用短生命周期 STA 线程实例化 `Shell.Application`，打开 `shell:::{7007ACC7-3202-11D1-AAD2-00805FC1270E}`（即 `ncpa.cpl` 对应的“网络连接”Shell 文件夹，该集合与 `HNetCfg.EnumEveryConnection()` 同源）。
   - **注意陷阱**：在该 Shell 文件夹中，`FolderItem.Path` 返回的是连接类别 CLSID（例如 LAN 连接统一返回 `{BA126ADB-2166-11D1-B1D0-00805FC1270E}`，蓝牙连接返回 `{6FE54E0E-009F-4E3D-A830-EDFA71E1F306}`），**并非**网卡的 `InterfaceGuid`。因此实现通过读取每个 `FolderItem.Name`（及第 `2` 列设备描述），与实时 `NetworkAdapterInfo` 列表及上述 `Control\Network` 注册表 `Name -> Guid` 映射精确还原出 `ncpa.cpl` 中实际可见的全部网卡 `Guid` 集合。
   - 由此，在标准用户下同样可以精确识别出：传统 `本地连接* 12` 出现在该集合中（`IcsVisible`），而现代 WDI 驱动创建的 `WLAN 5` 虽然存在于注册表 `Control\Network` 与 `MSFT_NetAdapter` 中，却被 Shell 连接文件夹隐藏（`IcsHidden`）。

### 4.3 `HotspotController` 中的 ICS 启动编排与回滚

在 `HotspotController.StartIcsInternalAsync` 中：

1. 通过 `SelectIcsControlManagerAsync(...)` 优先选取具备 `TetheringCapability == Enabled` 的物理上游 `ConnectionProfile` 作为热点启停控制句柄；
2. 快照启动前处于 `Up` 状态的网卡 `Guid` 集合，启动移动热点并确认状态到达 `On`；
3. 进入 `try / catch` 保护区：以 `300 ms` 间隔、最长 `5 s` 超时轮询 `HotspotPrivateAdapterDetector.Detect(...)` 等待唯一热点私有接口完成 IPv4 地址分配，随后调用 `_icsBackend.EnableSharing(tun.Guid, privateAdapter.Guid, allowReplaceExistingPublic: true, forceClearExisting: request.Force)` 执行最小差异绑定与读回校验；
4. 若保护区内抛出任何异常（包括私有口未找到、私有口隐藏、存在第三方 `Private` ICS 冲突或读回校验失败），`HNetIcsBackend` 先尽力回滚 ICS 快照，`HotspotController` 的 `catch` 块再使用 `CancellationToken.None` 调用 `controlManager.StopAsync(...)` 将移动热点强制关闭回 `Off`，确保失败关闭（Fail-Closed）不变量成立。

---

## 5. 持久化、CLI 解析与单元测试架构

### 5.1 临时文件原子持久化（`JsonSessionStore` / `JsonConfigStore`）

- 写入 `session.json` 或 `config.json` 时，先以无 BOM UTF-8 编码序列化至同目录下的唯一临时文件（`session.<guid>.tmp` / `config.<guid>.tmp`），写入完成后调用 `File.Move(tempPath, FilePath, overwrite: true)` 原子替换目标文件，并在 `finally` 中清理残留临时文件，防止进程中断或断电产生半截 JSON。

### 5.2 零外部依赖 CLI 解析与渲染（`TunHotspot.Cli`）

- `CliArguments` 实现确定性的布尔标志（`--json`, `--help`, `--version`, `--save-default`, `--force`, `--all`, `--probe-hotspot`）与键值选项（`--tun`, `--mode`，兼容 `--opt val` 与 `--opt=val` 两种写法）解析，并通过 `EnsureAllowedOptions` 对每个子命令执行白名单校验。
- `CommandDispatcher` 统一拦截 `TunHotspotException`、`OperationCanceledException` 与未预期异常，委托 `OutputRenderer` 根据 `--json` 标志向 `stdout` 输出 camelCase JSON 信封（枚举序列化为字符串）或向 `stderr` 输出人类可读错误信息。

### 5.3 基于内存 Fake 的快速单元测试（`TunHotspot.Tests`）

测试工程完全隔离真实系统硬件与网络状态变更，提供以下可控测试替身（Fakes）：

- `FakeNetworkAdapterProvider`：模拟任意物理以太网、WLAN STA、Wi-Fi Direct GO（`WLAN 5`）、Hosted Network（`本地连接*`）及多候选 TUN 网卡组合；
- `FakeTetheringBackend`：模拟 `ConnectionProfile` 注册/移除、`TetheringCapability` 枚举、状态过渡以及 `OnStart` / `OnStop` 动态增删虚拟热点网卡回调；
- `FakeIcsSharingBackend`：模拟管理员/标准用户切换、`VisibleAdapterGuids` 可见性集合、现有 ICS 共享冲突、启用失败与解绑记录；
- `InMemorySessionStore` / `InMemoryConfigStore`：模拟正常持久化与损坏文件注入。

通过向 `HotspotController` 与 `DeviceCompatibilityAnalyzer` 注入毫秒级轮询超时参数，全量 70+ 单元测试可在 `< 100 ms` 内离线完成验证。

---

## 6. 外部技术参考资料（References）

- **WinRT Tethering 与连接管理 API**：
  - [NetworkOperatorTetheringManager Class (Microsoft Learn)](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager) — 定义移动热点能力查询、运行状态、客户端计数与启停接口。
  - [NetworkOperatorTetheringManager.CreateFromConnectionProfile](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager.createfromconnectionprofile) — 支持单参数 `CreateFromConnectionProfile(profile)`（指定公共上游 Profile）与双参数 `CreateFromConnectionProfile(profile, networkAdapter)`（同时指定公共 Profile 与私有无线适配器，Windows 10 Build 14393+）。
  - [NetworkOperatorTetheringManager.StartTetheringAsync](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager.starttetheringasync) / [GetTetheringClients](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager.gettetheringclients) — 异步启动结果状态码及已连接客户端 MAC / 主机名枚举。
  - [NetworkInformation Class (Microsoft Learn)](https://learn.microsoft.com/en-us/uwp/api/windows.networking.connectivity.networkinformation) — `GetConnectionProfiles()`、`GetInternetConnectionProfile()` 与 `GetHostNames()` 接口定义。
- **Windows 无线驱动模型与传统 ICS 接口**：
  - [Wi-Fi Direct - Windows Drivers (Microsoft Learn)](https://learn.microsoft.com/en-us/windows-hardware/drivers/partnerapps/wi-fi-direct) — 说明 Windows 10/11 Mobile Hotspot 基于 WDI / Wi-Fi Direct 替代已弃用的 `WlanHostedNetwork*` SoftAP 接口。
  - [INetSharingManager::get_EnumEveryConnection (Microsoft Learn)](https://learn.microsoft.com/en-us/windows/win32/api/netcon/nf-netcon-inetsharingmanager-get_enumeveryconnection) — 明确 `HNetCfg` 枚举对象仅限于连接文件夹（Connections Folder）中的连接项，而非底层全部 NDIS 接口。
  - [netsh wlan commands (Microsoft Learn)](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/netsh-wlan) — `netsh wlan show wirelesscapabilities` 无线能力诊断字段说明。
