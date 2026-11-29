# 设备适用性与两种热点共享场景介绍

在 Windows 10/11 上将 VPN/TUN 虚拟网卡（如 Mihomo、sing-box、WireGuard、OpenVPN 等）的网络流量通过“移动热点”（Mobile Hotspot）共享给手机、平板或游戏主机时，不同无线网卡与驱动在系统中的表现可分为**两种截然不同的现实场景**。

本文档介绍这两种场景的现象特征、硬件与软件前提，以及如何使用 `TunHotspot` 快速判别并一键完成配置。底层架构原理参见 [HOTSPOT_MECHANISMS.md](./HOTSPOT_MECHANISMS.md)。

---

## 1. 两种 Windows 热点共享场景对比

判断一台电脑属于哪种情况，取决于**开启 Windows 移动热点后，热点创建的私有虚拟接口是否出现在“控制面板 -> 网络连接”（`ncpa.cpl`）中**。

### 1.1 第一种情况：显示 `本地连接*`（传统 ICS 可见型，`Case1_IcsVisible`）

- **直观现象**：
  开启 Windows 移动热点后，打开 `Win + R` 输入 `ncpa.cpl`（网络连接），可以看到系统新增了一个已启用的热点虚拟接口（中文系统通常显示为 `本地连接* 12`、`本地连接* 10` 等，英文系统通常显示为 `Local Area Connection* N`）。
- **传统手动配置方式**：
  在 `ncpa.cpl` 中右键点击 VPN/TUN 网卡 -> 选择“属性” -> 切换到“共享”选项卡 -> 勾选“允许其他网络用户通过此计算机的 Internet 连接来连接” -> 在“家庭网络连接”下拉框中手动选中对应的 `本地连接* N` 并点击确定；关闭热点时还需再次进入属性取消勾选，否则下次重启或切换网络时容易残留冲突。
- **使用 `TunHotspot` 一键自动配置**：
  1. **推荐首选（免管理员权限）**：只要当前 TUN 网卡具备有效的 Windows `ConnectionProfile`（主流 Wintun 模式均满足），即使电脑能看到 `本地连接*`，直接以普通用户运行：
     ```powershell
     tunhotspot start
     ```
     程序会自动优先采用更稳健的 **WinRT 原生绑定**，无需管理员提权，也不会修改 `ncpa.cpl` 共享勾选状态。
  2. **传统 ICS 一键绑定（适合无 `ConnectionProfile` 的旧式 TUN/TAP，或显式要求走本地连接共享）**：以**管理员身份**打开终端运行：
     ```powershell
     tunhotspot start --mode ics
     ```
     程序会自动开启移动热点、精确识别新上线的 `本地连接*` 热点接口，并自动完成 TUN（公共端）到热点接口（私有端）的 ICS 共享绑定；结束使用时在管理员终端运行：
     ```powershell
     tunhotspot stop
     ```
     即可一键解除 ICS 共享并关闭移动热点。

### 1.2 第二种情况：不显示 `本地连接*`（现代 Wi-Fi Direct 隐藏型，`Case2_IcsHidden`）

- **直观现象**：
  在 Windows 设置中开启移动热点后，热点本身完全正常，手机可以正常搜到 Wi-Fi 并连接；用 `Get-NetAdapter` 或 `ipconfig` 查看底层网络栈时，也能看到一个状态为 `Up`、配有私有网关 IPv4（如 `192.168.137.1`）的虚拟无线接口（例如 `WLAN 5`）。**但是打开 `ncpa.cpl`（网络连接）或打开 TUN 网卡属性的“共享”下拉框时，列表里根本找不到这个热点接口**。
- **为什么会出现这种现象**：
  这**不是**无线网卡故障，也不是电脑不支持热点。现代采用 WDI / WiFiCx 架构的无线网卡驱动（如 Intel AX200/AX210/BE200、Qualcomm FastConnect 7800 等）通过 Wi-Fi Direct Group Owner（GO）动态创建移动热点接口，Windows 默认不会将该动态端口注册进传统的“网络连接”文件夹（`HNetCfg`），因此传统的“右键属性 -> 设置本地连接共享”方法在这类电脑上**彻底失效**。
- **使用 `TunHotspot` 一键解决**：
  这正是 `TunHotspot` 默认主路径直接解决的核心场景。无需管理员权限，直接在普通终端运行：
  ```powershell
  tunhotspot start
  ```
  程序直接调用 Windows Runtime `NetworkOperatorTetheringManager` 将移动热点上游绑定至目标 TUN 网卡的 `ConnectionProfile`，完全绕过传统 `ncpa.cpl` 共享列表限制；结束时运行：
  ```powershell
  tunhotspot stop
  ```
  即可干净关闭热点。

### 1.3 两种场景速查对照表

| 对比维度 | 第一种情况：`Case1_IcsVisible`（显示 `本地连接*`） | 第二种情况：`Case2_IcsHidden`（不显示 `本地连接*`） |
|---|---|---|
| `ncpa.cpl` 是否显示热点虚拟口 | **显示**（如 `本地连接* 12`） | **不显示**（底层如 `WLAN 5` 仅存在于 NDIS/IP 层） |
| 传统右键“属性 -> 共享”能否操作 | 可以手动选择，但步骤繁琐且易残留冲突 | **无法操作**（下拉列表中无热点接口可选） |
| `tunhotspot start`（默认 `auto`） | 支持（若 TUN 支持 WinRT 则免提权走 WinRT；否则管理员下自动回退 ICS） | **支持**（免管理员直接走 WinRT 原生绑定） |
| `tunhotspot start --mode ics` | **支持**（管理员下一键开启热点并绑定 ICS） | 不适用（识别到隐藏后会自动安全关闭热点并提示改用 WinRT） |

---

## 2. 代表性无线网卡型号与驱动特征参考

下表列出常见无线网卡的热点驱动技术特征供参考：

| 无线网卡型号 | 驱动模型特征 | 典型热点实现机制 | 常见表现说明 |
|---|---|---|---|
| Intel Dual Band Wireless 7260 | 旧式 Native WLAN / NDIS 驱动 | Hosted Network (SoftAP) | 通常创建 `Microsoft Hosted Network Virtual Adapter`，暴露 `本地连接*`（常见于第一种情况） |
| Intel Wireless-AC 8265 | WDI | Wi-Fi Direct (Mobile Hotspot) | 虽为 Wi-Fi 5（802.11ac），已迁移至 WDI 架构 |
| Intel Wireless-AC 9560 | WDI | Wi-Fi Direct (Mobile Hotspot) | 不再支持旧式 Hosted Network，走现代移动热点路径 |
| Intel Wi-Fi 6 AX200 / AX201 | WDI | Wi-Fi Direct (Mobile Hotspot) | 官方明确停用旧式 SoftAP，仅支持 Windows Mobile Hotspot |
| Intel Wi-Fi 6E AX210 / Wi-Fi 7 BE200 | WDI / 新式驱动 | Wi-Fi Direct (Mobile Hotspot) | 动态创建 Wi-Fi Direct 虚拟端口，常表现为第二种情况 |
| Qualcomm FastConnect 7800 (Wi-Fi 7) | WDI 1.2 / WiFiCx 1.0 | Wi-Fi Direct GO | 动态生成 Wi-Fi Direct 热点虚拟口（`192.168.137.1/24`），`ncpa.cpl` 与 `HNetCfg` 均不可见，属典型第二种情况 |

> **重要说明**：
> 1. **不能单纯依靠“Wi-Fi 5 / Wi-Fi 6 / Wi-Fi 7”或网卡代际做绝对划分**。如上表所示，早在 802.11ac（Wi-Fi 5）时代的 Intel AC 8265 / 9560 就已采用 WDI 驱动；同时不同 OEM 驱动版本与 Windows 版本在连接文件夹暴露策略上也可能存在差异。
> 2. 微软官方并未发布“网卡型号 -> 传统 ICS 可见性”静态对照表。因此最可靠的方式是运行下文的 `tunhotspot check` 命令在当前机器上实测判定。

---

## 3. 硬件并发与 VPN/TUN 模式前提条件

### 3.1 无线硬件与上网拓扑要求

1. **有线网（Ethernet）上网 + Wi-Fi 发射热点**：
   电脑通过网线连接路由器，无线网卡仅负责发射移动热点。此拓扑对无线网卡要求最低，只要网卡与驱动支持 Windows 移动热点即可稳定工作。
2. **单张无线网卡同时连接路由器（STA）并发射热点（GO）**：
   电脑用 Wi-Fi 连路由器的同时用同一张无线网卡开热点，要求硬件与驱动支持 **STA + Wi-Fi Direct GO 并发**。
   - 部分网卡仅支持**同信道并发**（热点频段/信道跟随上游路由器信道）；
   - 注意：`netsh wlan show wirelesscapabilities` 中若“支持的并发信道数”报告为 `0`，并不代表无法同信道同时连 Wi-Fi 与开热点，应以实际开启热点测试为准；
   - 若某款老旧或低规格 USB 无线网卡硬件本身不支持 STA + GO 同时工作，开启热点时会导致原 Wi-Fi 断开，此时需改插网线或增配第二张无线网卡。

### 3.2 VPN / 隧道软件模式要求

1. **必须启用三层数据包级 TUN / TAP 虚拟网卡模式**：
   - 支持基于 Wintun 等驱动创建虚拟网卡的客户端（例如 Mihomo / Clash Meta 的 `tun.enable: true`、sing-box `tun` 入站、WireGuard 官方客户端、OpenVPN TAP/Wintun 等）。
   - **不支持纯系统代理模式**：仅开启 HTTP / SOCKS5 端口监听或设置 Windows 系统代理（System Proxy / PAC）而未创建 TUN 虚拟网卡时，操作系统三层路由与移动热点无法转发局域网设备流量。
2. **WinRT 主路径的额外条件**：
   - 目标 TUN 网卡处于 `Up` 状态后，Windows 网络位置感知（NLA）服务已为其生成匹配的 `ConnectionProfile`，且 `TetheringCapability` 返回 `Enabled`（例如 Mihomo 开启 `tun` 与 `auto-route` 后通常自动满足）。
3. **防火墙与入站放行**：
   - 若手机能连上热点获取 IP 但无法上网，需检查 Windows 防火墙或第三方安全软件是否拦截了来自热点子网（如 `192.168.137.0/24`）进入 TUN 接口及本地 DNS 的转发报文。

---

## 4. 如何用命令行检查当前电脑属于哪种情况

先启动并连接 VPN/TUN 客户端（确保 TUN 网卡已建立连接），然后按以下步骤执行检测：

### 步骤 1：运行只读快速检查（`tunhotspot check`）

```powershell
tunhotspot check
```

- **如果当前电脑的移动热点已经处于开启状态**：该命令会直接在不中断热点的前提下检测热点私有接口，立即在 `Scenario` 字段给出明确结论：
  - `Case1_IcsVisible`：属于**第一种情况**（显示 `本地连接*`）；
  - `Case2_IcsHidden`：属于**第二种情况**（不显示 `本地连接*`）。
- **如果当前移动热点处于关闭状态**：`tunhotspot check` 默认保持严格只读，不会擅自开关热点，此时 `Scenario` 会显示 `UnknownWhileHotspotOff`，但仍会直接告诉你当前 TUN 是否支持免管理员的 `WinRT` 模式（若 `WinRT Supported : Yes`，其实无需关心是否有 `本地连接*`，直接运行 `tunhotspot start` 即可）。

### 步骤 2：在热点关闭时主动探测 `本地连接*` 可见性（`--probe-hotspot`）

如果当前热点处于关闭状态，且希望明确验证本机无线网卡驱动到底会不会暴露 `本地连接*`，可运行：

```powershell
tunhotspot check --probe-hotspot
```

该命令会自动完成以下操作：
1. 记录当前在线网卡快照；
2. 临时开启一次 Windows 移动热点（耗时约数秒）；
3. 精确检测新出现的热点私有接口并验证其是否出现在“网络连接”（`ncpa.cpl`）中，得出 `Case1_IcsVisible` 或 `Case2_IcsHidden`；
4. **检测完成后自动将移动热点关闭回 `Off` 状态**，并打印最终推荐命令（`Recommended Command`）。

### 步骤 3：导出完整环境排错快照（`tunhotspot diagnose`）

若遇到热点无法启动、`TetheringCapability` 不为 `Enabled` 或多张虚拟网卡冲突，可运行只读全量诊断：

```powershell
tunhotspot diagnose
# 或导出结构化 JSON 供分析：
tunhotspot diagnose --json
```

该报告会一次性输出操作系统版本、当前权限、所有可见与隐藏网卡、每个 `ConnectionProfile` 的热点能力、`netsh wlan` 无线硬件能力以及 `ncpa.cpl` 连接枚举结果，且不包含任何 Wi-Fi 密码或敏感凭据。
