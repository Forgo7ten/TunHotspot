# Windows 两代热点架构与 TUN 绑定原理

本文档深入剖析 Windows 两代无线热点驱动架构的演进、四个系统网络枚举平面的集合差异、默认移动热点与三层 TUN 的拓扑冲突机理、WinRT 与传统 ICS 在控制平面和数据平面上的工作原理，以及基于 `InterfaceGuid` 的运行时自动判别与绑定决策模型。

---

## 1. Windows 两代无线热点架构演进

许多资料与旧脚本默认假设“开启 Windows 热点后一定会在 `ncpa.cpl` 中出现 `本地连接*` 并可通过 `HNetCfg` 配置共享”。这一假设在旧时代成立，但在现代 Windows 10/11 无线驱动栈上已不再普遍成立。核心原因在于微软完成了从旧式 SoftAP 到现代 WDI / Wi-Fi Direct 移动热点的架构代际迁移：

### 1.1 第一代：Legacy Native WLAN / NDIS Hosted Network（SoftAP）

```text
物理 Wi-Fi 网卡 (Native 802.11 NDIS 驱动)
        │
        ▼
Microsoft Hosted Network Virtual Adapter (承载网络虚拟适配器)
        │
        ▼
Windows Connections Folder (ncpa.cpl 显示为 "本地连接* N" / "Local Area Connection* N")
        │
        ▼
HNetCfg.HNetShare (传统 Internet Connection Sharing / SharedAccess 服务)
```

- **技术特征**：
  - 基于传统 Native 802.11 NDIS 微端口模型与 `WlanHostedNetwork*` Win32 API（`netsh wlan start hostednetwork`）。
  - `netsh wlan show drivers` / `wirelesscapabilities` 通常报告 `Hosted network supported: Yes` 或 `Soft AP: Supported`。
  - 创建的虚拟适配器作为持久连接对象注册进 Windows 网络连接管理器（Netman），因此在 `ncpa.cpl` 与 `HNetCfg.HNetShare.EnumEveryConnection()` 中均可见，可直接作为 ICS 私有端绑定。

### 1.2 第二代：Modern WDI / WiFiCx + Wi-Fi Direct Group Owner（Mobile Hotspot）

```text
物理 Wi-Fi 网卡 (WDI / WiFiCx 驱动模型)
        │
        ▼
Wi-Fi Direct Group Owner (GO) 动态虚拟端口 (如 "WLAN 5", IPv4 192.168.137.1/24)
        │
        ▼
WinRT NetworkOperatorTetheringManager (Windows Mobile Hotspot 服务 icssvc)
        │
        ▼
Windows 内置 Tethering NAT / DHCP 数据平面 -> 绑定的上游 ConnectionProfile
```

- **技术特征**：
  - 自 Windows 10 版本 1607 起，微软将 `WlanHostedNetwork*` 标记为弃用，引入 **WDI（WLAN Device Driver Interface）** 及后续基于 NetAdapterCx 的 **WiFiCx** 驱动框架，改用 **Wi-Fi Direct Group Owner（GO）** 承载 Windows 移动热点。
  - 在现代网卡（如 Intel AX200/AX210/BE200、Qualcomm FastConnect 7800）上，`Soft AP` 通常报告 `Not supported`，而 `Wi-Fi Direct GO` 报告 `Supported`。
  - 系统按需创建或激活 Wi-Fi Direct 虚拟端口并分配网关地址（通常为 `192.168.137.1/24`），由系统移动热点服务直接纳管，**不一定向传统 Netman 连接文件夹注册该端口**。

---

## 2. 为什么四个系统枚举平面返回不同的接口集合？

在搭载现代 WDI / WiFiCx 驱动的机器上开启移动热点后，使用不同 Windows API 查询同一个活跃热点接口会得到看似矛盾的结果。以搭载 Qualcomm FastConnect 7800（Windows 11，物理口 `WLAN`，热点开启后动态激活 `WLAN 5`）的环境为例：

| 枚举平面 | 代表性 API / 命令 | 对 `WLAN` (STA) | 对 `Mihomo` (Wintun) | 对 `WLAN 5` (Wi-Fi Direct GO 热点口) | 原因剖析 |
|---|---|---|---|---|---|
| **1. NDIS 网卡平面** | WMI `MSFT_NetAdapter` / `Get-NetAdapter` | 可见 (`Up`) | 可见 (`Up`) | **可见 (`Up`, `IfType=71`, `Medium=9`)** | 直接枚举内核 NDIS 微端口驱动实例，所有物理与虚拟数据链路层端口均在此层存在 |
| **2. IP 协议栈平面** | `.NET NetworkInterface` / `Get-NetIPAddress` | 可见 (`192.168.1.x`) | 可见 (`198.18.0.1`) | **可见 (`192.168.137.1/24`)** | 查询 TCP/IP 协议栈（`tcpip.sys`）绑定的单播 IPv4 接口，热点网关地址必须在此层生效以收发 IP 报文 |
| **3. NLA 配置文件平面** | WinRT `NetworkInformation.GetConnectionProfiles()` / `Get-NetConnectionProfile` | 可见 (`IsWlan=true`) | 可见 (`ProfileName=Mihomo`) | **不可见（无 Profile）** | NLA 仅面向作为客户端/上游网络的连接生成网络配置文件；下游 AP/GO 发射端口不生成 NLA Profile |
| **4. Shell / Netman 连接文件夹平面** | `ncpa.cpl` (`shell:::{7007ACC7-...}`) / `HNetCfg.HNetShare.EnumEveryConnection()` | 可见 | 可见 | **不可见（Not Found）** | Microsoft 文档明确定义 `EnumEveryConnection()` 仅枚举“连接文件夹”中的受管连接对象；现代 Wi-Fi Direct 动态端口被标记为不在 Shell 连接文件夹暴露 |

这一四平面差异直接解释了两个核心工程结论：

1. **没有出现 `本地连接*` 绝不等于热点创建失败**：只要平面 1（NDIS）与平面 2（IPv4）存在热点私有口且平面 3 的 WinRT 管理器状态为 `On`，移动热点就已经正常工作。
2. **传统 ICS 受限于平面 4，而 WinRT 工作在平面 3**：`HNetCfg` 只能在平面 4 可见的连接之间建立共享，一旦热点口不在平面 4 出现就彻底无能为力；而 WinRT `NetworkOperatorTetheringManager.CreateFromConnectionProfile(tunProfile)` 只需要**上游 TUN** 出现在平面 3，由操作系统热点服务在内核内部自动完成热点私有端口的创建与关联，完全不依赖平面 4。

---

## 3. 为什么默认移动热点与三层 TUN 并存会导致网络异常（默认拓扑冲突机制）

当用户在开启三层 TUN 隧道（尤其是接管默认路由与开启 Fake-IP 的代理客户端）的同时，直接在 Windows 设置中开启默认移动热点（未将热点上游绑定至 TUN）时，常出现宿主机自身断流或终端无法打开网页的现象。其底层源于两项确定性的网络栈冲突：

1. **物理网卡转发与 TUN 默认路由冲突**：
   系统默认移动热点会将物理上网卡（如 `WLAN` 或 `Ethernet`）设为共享上游并在该接口上开启 IPv4 转发（Forwarding / WeakHost 行为），这可能干扰代理核心发往物理出口的外层连接选路与接口绑定，引发本机断流或路由回环。
2. **两阶段热点 DNS 代理与 Fake-IP 黑洞机制**：
   终端向热点网关（如 `192.168.137.1:53`）发起的 DNS 查询由 Windows 热点内置 DNS 代理截获，并以宿主机本机身份向上游解析；当宿主机 TUN 开启 Fake-IP（如 `198.18.0.0/16`）时，Windows 会将 Fake-IP 地址返回给热点终端。但在默认热点拓扑下，热点 NAT 上游绑定的是物理网卡而非 TUN，终端后续访问 `198.18.0.x` 的 TCP/UDP 报文会被直接转发至物理网卡出口（或因无路由丢弃），无法进入 TUN 隧道，形成黑洞。

将移动热点上游显式绑定至目标 TUN 网卡后，热点终端的数据报文经内核 NAT 后直接进入 TUN 接口，由用户态隧道引擎完成 Fake-IP 域名还原与规则分流，同时物理出口不再承载默认热点转发，上述两类冲突同时消除。为此，当 `TunHotspot` 在 `status`、`check` 或 `diagnose` 中检测到移动热点处于非托管开启态（`Ownership == "Unmanaged"`）且本机 TUN 网卡处于 `Up` 状态时，会主动报告冲突告警（`unmanagedHotspotConflict = true`），提示执行 `tunhotspot start --force`（或 `--mode ics --force`）接管并重绑定热点上游。

---

## 4. WinRT 绑定路径与传统 ICS 绑定路径对比

### 4.1 数据平面流量转发与源 IP 转换（NAT）

无论采用 WinRT 路径还是传统 ICS 路径，数据包转发路径均为：

```text
终端设备 (Wi-Fi STA, 获取如 192.168.137.x 的 DHCP 地址、网关与 DNS)
        │  802.11 无线帧
        ▼
Windows 移动热点私有接口 (Wi-Fi Direct GO "WLAN 5" 或 Hosted Network "本地连接* N")
        │  Windows 内核 NAT (源地址转换为 TUN 侧本地接口地址)
        ▼
绑定的三层 TUN 虚拟网卡 (公共上游接口，如 Mihomo Wintun 198.18.0.1)
        │  三层 IP 数据包读入用户态隧道引擎
        ▼
VPN / 代理分流引擎 (按域名/IP 规则直连或转发至远端节点)
        │
        ▼
外部互联网
```

- **隧道日志源地址说明**：客户端发出的报文经过 Windows Tethering / ICS 内置 NAT 转发进入 TUN 网卡时，源 IPv4 地址会被重写为 TUN 接口自身的本地地址（例如在 Mihomo 日志中所有热点客户端请求源地址均显示为 `198.18.0.1`，而非手机在热点网段内的 `192.168.137.x`）。因此**不能通过 VPN 日志中的源 IP 区分具体连接设备**；获取真实连接客户端列表（MAC 地址与主机名）必须调用 WinRT `NetworkOperatorTetheringManager.GetTetheringClients()`（即 `tunhotspot clients`）。
- **无连接自动关闭机制（`NoConnectionsTimeout`）**：Windows 移动热点默认支持在无任何客户端连接约 5 分钟后自动关闭热点节能。`TunHotspot` 保持系统原有超时配置不变；若系统自动关闭了热点，再次执行 `tunhotspot stop` 会识别到当前已为 `Off` 并安全清理残留 `session.json`。

### 4.2 控制平面全面对比

| 维度 | WinRT `NetworkOperatorTetheringManager` 路径 | 传统 `HNetCfg` ICS 路径 |
|---|---|---|
| **所需运行权限** | **标准用户权限**（无需管理员，无 UAC） | **必须管理员权限**（修改 `SharedAccess` COM 配置） |
| **上游 TUN 前置条件** | TUN 必须生成精确匹配的 `ConnectionProfile` 且 `TetheringCapability == Enabled` | TUN 必须出现在 `HNetCfg.EnumEveryConnection()` 中 |
| **下游热点口前置条件** | 无额外暴露要求（兼容 `ICS_HIDDEN` 与 `ICS_VISIBLE`） | 热点私有接口**必须**出现在 `HNetCfg.EnumEveryConnection()` 中（仅限 `ICS_VISIBLE`） |
| **启动操作原子性** | 单步绑定：`CreateFromConnectionProfile(tunProfile)` -> `StartTetheringAsync()`，热点启动瞬间即绑定在 TUN 上 | 两阶段操作：启动移动热点令私有口上线后执行最小差异 ICS 切换与读回校验；若失败自动回滚快照并关闭热点 |
| **全局冲突模型** | 受单机单移动热点状态机约束 | 受单机唯一一对 `(Public, Private)` ICS 全局排他约束 |
| **多无线网卡扩展性** | 原生支持双参数重载 `CreateFromConnectionProfile(tunProfile, wifiAdapter)`（Build 14393+），可精确指定承载热点的物理无线网卡 | 无原生发射网卡选择接口 |

### 4.3 传统 ICS 最小差异切换、读回校验与快照回滚机制

在 `Case1_IcsVisible` 设备上，当移动热点从 `Off` 切换至 `On` 时，Windows `icssvc` 常自动在传统 ICS 层建立 `物理网卡 = PUBLIC (0)` 与 `热点私有口 = PRIVATE (1)` 的初始绑定。`HNetIcsBackend.EnableSharing` 针对该系统行为采用三项稳健控制机制：

1. **区分系统自动公共端与第三方私有端冲突**：
   - 若存在其他连接占用 `PRIVATE (1)`（如 VMware `VMnet8` 或共享有线局域网），在未传入 `--force` 时严格返回 `HOTSPOT_CONFLICT`（退出码 `4`），绝不破坏用户既有局域网/虚拟机共享；
   - 若仅存在系统刚为移动热点自动开启的旧 `PUBLIC (0)` 物理上游，允许直接将其公共端平滑切换至目标 TUN。
2. **最小差异切换（Minimal-Diff）**：
   - 当目标热点私有接口已处于 `SharingEnabled == true && SharingRole == Private (1)` 时，**保留该私有端状态不变，不调用 `DisableSharing()` 再重新 `EnableSharing(1)`**，避免热点网关接口（`192.168.137.1`）发生不必要的 DHCP/DNS 服务重启抖动，仅停用旧 `PUBLIC (0)` 连接并将目标 TUN 启用为新的 `PUBLIC (0)`。
3. **写入后读回校验（Read-Back Verification）与失败快照回滚（Snapshot Rollback）**：
   - 执行变更前记录全部已启用共享连接的快照；变更后重新获取两端 `INetSharingConfiguration` 对象读回验证 `TUN == Public (0)` 且 `热点私有口 == Private (1)`。一旦启用或读回校验失败，立即按最小差异恢复变更前的 ICS 快照，并由上层控制器将刚启动的移动热点关闭回 `Off`。

---

## 5. 基于 `InterfaceGuid` 的运行时判别流程与决策矩阵

### 5.1 为什么严禁按接口名称或固定 IP 关联？

在自动化工具中，绝对不能硬编码诸如 `"WLAN*"`、`"本地连接*"`、`"Local Area Connection*"` 或固定 IP `"192.168.137.1"` 来建立绑定，原因包括：

1. **多语言系统差异**：简体中文为 `本地连接* 12`，繁体中文为 `區域連線* 12`，英文为 `Local Area Connection* 12`，德文/日文等各不相同；
2. **驱动重枚举序号漂移**：同一台机器重装驱动或插拔 USB 网卡后，接口名称可能从 `WLAN 2` 变为 `WLAN 5`；
3. **注册表修改子网**：Windows 允许通过注册表自定义 SharedAccess 的 `ScopeAddress`（并非永远是 `192.168.137.1`）。

跨上述四个枚举平面唯一恒定不变的主键只有网卡的 **`InterfaceGuid`（即 WinRT 中的 `NetworkAdapter.NetworkAdapterId`）**。

### 5.2 运行时自动判别流程图

```text
                    [记录热点启动前 Up 网卡 GUID 集合]
                                   │
                                   ▼
                     [开启移动热点 (或观测已开启热点)]
                                   │
                                   ▼
        [在 NDIS + IPv4 平面排除 TUN 与上游 STA/Internet Profile GUID]
        [筛选具备无线/热点特征且拥有非 APIPA 私有 IPv4 的唯一新活跃接口]
                                   │
                           得到热点私有口 GUID_priv
                                   │
                                   ▼
           [枚举网络连接文件夹可见集合 (HNetCfg 或 Shell 回退)]
                                   │
                ┌──────────────────┴──────────────────┐
         包含 GUID_priv                        不包含 GUID_priv
                │                                     │
                ▼                                     ▼
     ┌─────────────────────┐               ┌─────────────────────┐
     │  Case1_IcsVisible   │               │  Case2_IcsHidden    │
     │  (暴露 本地连接*)    │               │  (现代隐藏型热点口)   │
     └──────────┬──────────┘               └──────────┬──────────┘
                │                                     │
     检查 TUN WinRT Profile                检查 TUN WinRT Profile
       ┌────────┴────────┐                   ┌────────┴────────┐
    Enabled          不可用                Enabled          不可用
       │                 │                   │                 │
       ▼                 ▼                   ▼                 ▼
  优先走 WinRT     走传统 ICS 回退       直接走 WinRT      明确报告不支持
  (免管理员)       (需管理员提权)        (免管理员)        (UNSUPPORTED)
```

### 5.3 WinRT 为主、ICS 为条件回退的决策矩阵

`TunHotspot` 并非将 WinRT 与 ICS 视为无差别的并列选项，而是严格遵循**“WinRT 优先、ICS 条件回退、绝不猜测回退物理网”**的工程准则：

| 目标 TUN 的 WinRT 状态 | 热点私有口连接文件夹可见性 | `--mode auto` 默认决策 | 决策依据 |
|---|---|---|---|
| `ProfileFound` 且 `Enabled` | `IcsHidden`（Case 2） | **执行 WinRT 绑定** | 现代无线网卡标准路径，免管理员一步完成绑定 |
| `ProfileFound` 且 `Enabled` | `IcsVisible`（Case 1） | **仍优先执行 WinRT 绑定** | 无需 UAC 提权、单步原子绑定无空窗期、不触碰用户 `ncpa.cpl` 共享配置（仅当用户显式传入 `--mode ics` 时才走 ICS） |
| 无 Profile 或非 `Enabled` | `IcsVisible`（且 TUN 可见） | **条件回退至 ICS**（已提权时直接执行；未提权时提示以管理员运行 `--mode ics`） | 在 WinRT 无法使用该虚拟网卡时，利用可见的 `本地连接*` 完成一键共享兜底 |
| 无 Profile 或非 `Enabled` | `IcsHidden`（Case 2） | **拒绝启动并报错退出** | 两套系统机制均不可达；失败关闭（Fail-Closed）防止流量旁路泄漏至物理网络 |
