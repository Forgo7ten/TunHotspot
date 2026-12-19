# TunHotspot

**一键将 Windows 10/11 移动热点（Mobile Hotspot）绑定至 VPN / TUN 虚拟网卡，支持桌面界面与命令行。**

无需在手机、平板、Switch / PlayStation / Apple TV 或其他接入设备上配置代理，连接 Windows 移动热点即可透明通过本机三层 TUN 隧道（如 Mihomo / Clash.Meta、sing-box、WireGuard、OpenVPN 等）转发流量。

---

## 为什么需要 TunHotspot？

在 Windows 上将 TUN 虚拟网卡共享给移动热点时，不同无线网卡驱动会呈现两种截然不同的表现：

| 场景 | 现象特征 | 传统“右键网卡 -> 属性 -> 共享”能否使用？ | TunHotspot 解决方案 |
|---|---|---|---|
| **情况一：显示 `本地连接*`**<br>(`Case1_IcsVisible`) | 开启热点后，`ncpa.cpl`（网络连接）中会出现 `本地连接* 12`（`Local Area Connection* N`）虚拟接口 | 可以手动勾选，但每次开关热点或重启后容易失效、残留冲突 | **支持免提权 WinRT 一键绑定**；也支持在管理员下通过 `--mode ics` 一键自动启动热点并完成 `本地连接*` ICS 绑定与解绑 |
| **情况二：不显示 `本地连接*`**<br>(`Case2_IcsHidden`) | 开启热点后热点工作正常、底层存在带 `192.168.137.1` 的虚拟无线口（如 `WLAN 5`），但 **`ncpa.cpl` 与共享下拉列表里完全找不到该接口** | **彻底失效**（现代 WDI / WiFiCx 驱动如 Intel AX200/AX210/BE200、Qualcomm FastConnect 7800 等普遍属于此类） | **默认主路径（WinRT）直接解决**：无需管理员权限，直接通过 Windows Runtime `NetworkOperatorTetheringManager` 将热点上游绑定到 TUN 的 `ConnectionProfile` |

---

## 核心特性

- **双引擎架构（WinRT 优先 + 传统 ICS 一键回退）**：
  - **WinRT 原生模式（默认首选）**：标准用户权限即可运行（无需 UAC 提权），单步将移动热点直接绑定至 TUN `ConnectionProfile`，原生支持现代隐藏型 Wi-Fi Direct 热点接口。
  - **传统 ICS 模式（`--mode ics` 或条件回退）**：针对无 `ConnectionProfile` 的旧式 TUN/TAP 网卡或显式指定场景，在管理员权限下一键启动热点、按 `InterfaceGuid` 精确识别新上线的 `本地连接*` 接口并绑定 ICS，停止时一键解绑恢复。
- **设备场景自动判别（`tunhotspot check`）**：无需管理员权限即可识别当前电脑属于 `Case1_IcsVisible` 还是 `Case2_IcsHidden`、评估 TUN 兼容性并给出推荐命令；热点关闭时支持 `--probe-hotspot` 临时开启热点实测并在数秒内自动恢复关闭。
- **严格安全边界（Fail-Closed）**：
  - **绝不静默回退物理网络**：当目标 TUN 缺失、离线或绑定失败时立即报错退出；ICS 模式下若私有口隐藏或共享启用失败，自动回滚将刚启动的热点关闭回 `Off`，杜绝热点裸奔直连物理网卡。
  - **TUN 异常退出恢复关闭**：即使 VPN/TUN 客户端先崩溃或退出导致 TUN 网卡消失，`tunhotspot stop` 仍能基于有效会话记录通过系统全局 Profile 安全关闭移动热点。
  - **非托管冲突保护**：默认拒绝篡改或关闭用户手动开启的热点或已有 ICS 共享（可通过 `--force` 显式接管）。
- **人类可读 + `--json` 双输出**：所有子命令默认输出清晰的英文摘要/表格，附加 `--json` 即输出单一结构化 JSON 信封与标准退出码（`0..5`），方便接入脚本或自动化工作流。

---

## 运行前提

1. **操作系统**：Windows 10 版本 2004（Build `19041`）及以上，或 Windows 11。
2. **移动热点基础配置**：物理无线网卡支持 Windows 移动热点（Wi-Fi Direct GO 或 SoftAP），且已在 **Windows 设置 -> 网络和 Internet -> 移动热点** 中配置好热点名称（SSID）与密码。
   > 若使用同一张无线网卡同时连接路由器（STA）并发射热点（GO），需要网卡硬件与驱动支持 STA + GO 并发；使用有线网（Ethernet）上网 + Wi-Fi 发射热点则无单卡并发要求。
3. **三层 VPN / TUN 模式**：VPN 或代理客户端已开启三层数据包级虚拟网卡（如 Mihomo `tun.enable: true`、sing-box `tun` 入站、WireGuard 等），且网卡处于 `Up` 状态。
   > 注：仅开启 HTTP / SOCKS5 端口或 Windows 系统代理（System Proxy）而未创建 TUN 虚拟网卡时，操作系统三层路由无法透明转发热点设备流量。

---

## 桌面版

运行 `TunHotspot.Desktop.exe` 打开中文快捷面板。独立版内置 .NET 桌面运行时，不需要安装 CLI。打开程序只会查询状态，不会自动开启、关闭或接管热点。

- **快捷面板**显示热点状态、运行时长、TUN 网卡、IPv4、绑定方式和接入设备。点主按钮开启或关闭热点。若 Windows 已经手动开启热点，接管前会提示断开设备。TUN 掉线后仍可尝试关闭已托管热点。
- **清理会话**只在热点已关闭但仍有上次共享记录时出现。点击后通过与 `tunhotspot stop` 相同的流程清理。ICS 会话还会解除关联的共享。
- **托盘**左键点击图标可快速开关热点，点击弹窗标题返回主窗口。右键可进入设置或退出。最小化和关闭窗口都会保留托盘图标，退出程序也不会主动关闭热点。要停止共享，请先点击「关闭热点」。
- **设置**可选择 TUN 网卡和启动模式，下次启动热点时生效。默认沿用 CLI 保存的网卡，无默认时识别唯一在线 TUN。桌面偏好单独保存在 `%LOCALAPPDATA%\TunHotspot\desktop.json`，不会修改 CLI 的 `config.json`。
- **诊断**显示网卡、热点和设备之间的连接关系。点击各节点查看详情。兼容性检查只读，主动探测仍可使用 `tunhotspot check --probe-hotspot`。
- **命令行**列出对应命令并支持复制。桌面版和 CLI 共用会话记录，可用其中一个启动、另一个关闭。建议避免同时操作。按 `F5` 刷新，按 `Esc` 返回主界面。

默认以普通权限运行，优先使用 WinRT。如果设备需要传统共享，请在设置中选择 ICS，开关时按提示使用当前帐户授权。界面显示网卡和热点的状态，不检测接入设备的实际外网连通性。

## 命令行快速上手（Quick Start）

### 1. 检查当前设备场景与兼容性

确保 VPN/TUN 客户端已连接，在终端运行：

```powershell
# 默认纯只读检查（若热点已开启，直接输出属于 Case1_IcsVisible 还是 Case2_IcsHidden）
tunhotspot check

# 若热点当前处于关闭状态，可临时开启热点实测 本地连接* 可见性（测完自动关闭复原）
tunhotspot check --probe-hotspot
```

### 2. 一键启动热点并绑定 TUN

```powershell
# 自动识别唯一活跃的 TUN 网卡并启动热点（推荐：优先走免管理员的 WinRT 模式）
tunhotspot start

# 指定特定 TUN 网卡（支持名称、描述或 GUID）并保存为以后默认使用的 TUN
tunhotspot start --tun Mihomo --save-default

# 如果系统热点已被手动开启，使用 --force 先关闭再重新绑定到 TUN 启动
tunhotspot start --force
```

> **针对情况一（显示 `本地连接*`）需要使用传统 ICS 共享时**：
> 以**管理员身份**打开终端运行：
> ```powershell
> tunhotspot start --mode ics
> ```

### 3. 查看热点状态与已连接设备

```powershell
# 查看当前热点开关状态、绑定策略（WinRT / ICS）、绑定的 TUN 与连接人数
tunhotspot status

# 查看当前已连接热点设备的 MAC 地址与主机名
tunhotspot clients
```

### 4. 安全停止热点

> **推荐关停顺序**：结束使用时，请**先运行 `tunhotspot stop` 关闭热点**，再退出 VPN/TUN 客户端。

```powershell
# 停止由 TunHotspot 启动的热点（若为 ICS 会话会自动解除 ICS 共享）并清理会话记录
tunhotspot stop

# 强制关闭当前正在运行的非托管移动热点
tunhotspot stop --force
```

---

## 命令与参数速查

```text
tunhotspot <command> [options]
```

| 子命令 | 常用参数 | 权限要求 | 说明 |
|---|---|---|---|
| `start` | `[--tun <Name\|Desc\|GUID>]`<br>`[--mode <auto\|winrt\|ics>]`<br>`[--save-default]` `[--force]` `[--json]` | `winrt` 免提权<br>`ics` 需管理员 | 绑定目标 TUN 并启动移动热点（默认 `--mode auto`：WinRT 优先，条件回退 ICS） |
| `stop` | `[--force]` `[--json]` | `WinRT` 免提权<br>`ICS` 需管理员 | 停止移动热点、解除 ICS 共享（仅 ICS 会话）并清理 `session.json` |
| `status` | `[--tun <Name\|Desc\|GUID>]` `[--json]` | 标准用户 | 只读查看当前热点状态、会话归属、TUN 在线状态与连接数 |
| `clients` | `[--json]` | 标准用户 | 只读列出已连接到移动热点的客户端设备（MAC 地址与主机名） |
| `adapters` | `[--all]` `[--json]` | 标准用户 | 只读列出候选 TUN 与 Wi-Fi 网卡、IPv4、`ConnectionProfile` 与热点能力 |
| `check` | `[--tun <Name\|Desc\|GUID>]`<br>`[--probe-hotspot]` `[--json]` | 标准用户 | 检测设备属于 `Case1_IcsVisible` 还是 `Case2_IcsHidden` 并给出推荐命令 |
| `diagnose` | `[--json]` | 标准用户 | 导出完整只读诊断快照（系统信息、兼容性评估、Profile、无线能力、`ncpa.cpl` 枚举） |
| `config` | `show`<br>`set-tun <Name\|Desc\|GUID>`<br>`clear-tun` `[--json]` | 标准用户 | 查看、设置或清除默认 TUN 网卡偏好（保存在 `%LOCALAPPDATA%\TunHotspot\config.json`） |

全局参数：`--json`（输出结构化 JSON 到 `stdout`）、`-h` / `--help`、`--version`。

### 标准退出码（Exit Codes）

| 退出码 | 名称 | 含义 |
|---|---|---|
| `0` | `Success` | 执行成功 |
| `1` | `GeneralError` | 命令行参数错误、状态文件损坏或未预期异常 |
| `2` | `AdapterError` | TUN 网卡未找到、状态非 `Up`、存在多候选歧义或已保存的默认 TUN 不可用 |
| `3` | `CapabilityError` | 无匹配 `ConnectionProfile`、`TetheringCapability != Enabled`、ICS 模式未提权或接口对 ICS 隐藏 |
| `4` | `HotspotConflict` | 热点或 ICS 共享冲突（未传 `--force` 时遇到非托管热点、异源会话或已有 ICS 共享） |
| `5` | `OperationFailed` | 系统热点启停失败、状态确认超时、热点私有口未就绪或恢复关闭失败 |

---

## 构建、测试与单文件发布

项目基于 **.NET 6 SDK**（`net6.0-windows10.0.19041.0`）构建：

```powershell
# 1. 编译 Release 版本（开启零警告检查）
dotnet build TunHotspot.sln -c Release --warnaserror

# 2. 运行全量单元测试（基于内存 Fake，不触碰真实系统热点或网络配置）
dotnet test TunHotspot.sln -c Release

# 启动桌面版
dotnet run --project src/TunHotspot.Desktop -c Release

# 发布桌面版（win-x64，独立单文件）
dotnet publish src/TunHotspot.Desktop/TunHotspot.Desktop.csproj -c Release -p:PublishProfile=win-x64-singlefile

# 3. 发布 win-x64 单文件可执行程序
# (a) 自包含单文件版（内置运行时，无需目标机器安装 .NET Runtime）
dotnet publish src/TunHotspot.Cli/TunHotspot.Cli.csproj -p:PublishProfile=win-x64-singlefile
# (b) 框架依赖单文件版（轻量小体积，依赖目标机器安装 .NET 6 Runtime）
dotnet publish src/TunHotspot.Cli/TunHotspot.Cli.csproj -p:PublishProfile=win-x64-fxdependent
```

构建产物路径：
- **桌面版（独立单文件）**：
  `src/TunHotspot.Desktop/bin/Release/net6.0-windows10.0.19041.0/win-x64/publish/TunHotspot.Desktop.exe`
- **框架依赖单文件版（约 250 KB，需本机已装 .NET 6 Runtime）**：
  `src/TunHotspot.Cli/bin/Release/net6.0-windows10.0.19041.0/win-x64/publish-fxdependent/tunhotspot.exe`
- **自包含单文件版（零依赖单文件）**：
  `src/TunHotspot.Cli/bin/Release/net6.0-windows10.0.19041.0/win-x64/publish/tunhotspot.exe`

---

## 常见问题（FAQ）

1. **为什么在 Mihomo / sing-box 日志里看到热点设备的源 IP 都是 `198.18.0.1`（TUN 本地地址），而不是手机的 `192.168.137.x`？**
   - 这是正常现象。客户端流量经 Windows 移动热点内置 NAT 转发进入 TUN 网卡时，源 IPv4 地址会被 Windows 重写为 TUN 接口自身的本地地址。若需查看当前连接了哪些客户端设备，请运行 `tunhotspot clients`。
2. **手机能连上热点并获取到 IP，但无法打开网页怎么办？**
   - 请确认 VPN/TUN 客户端已开启 `auto-route` / `auto-detect-interface` 且未开启仅允许本机环回的严格入站限制；
   - 检查 Windows 防火墙或第三方安全软件是否拦截了热点子网（通常为 `192.168.137.0/24`）进入 TUN 网卡的转发流量及 UDP 53（DNS）请求。
3. **本机同时装有 VMware / ZeroTier / 多个 TAP 虚拟网卡时提示 `TUN_AMBIGUOUS` 或找不到唯一网卡？**
   - 先运行 `tunhotspot adapters` 查看网卡名称，再通过 `tunhotspot start --tun <网卡名> --save-default` 绑定并保存为默认即可。
4. **如何让连接热点的设备在 Mihomo 中保持直连（不走代理节点）或单独指定分流规则？**
   - 热点终端的数据包经 Windows 内核 NAT 转发进入 TUN 虚拟网卡时，不属于本机任何用户态进程（进程名为空字符串）。在 Mihomo 配置中开启 `find-process-mode: always` 后，可通过以下复合规则精确匹配来自移动热点的全部流量（将 `DIRECT` 替换为指定策略组即可单独分流）：
     ```yaml
     - AND,((IN-TYPE,TUN),(PROCESS-NAME-REGEX,^$)),DIRECT
     ```

---

## 深入文档导航（`docs/`）

日常使用只需阅读本 `README.md` 即可；如需深入了解底层原理、兼容性细节或代码架构，请参阅：

- **[docs/COMPATIBILITY_GUIDE.md](./docs/COMPATIBILITY_GUIDE.md)** — **设备适用性与两种热点共享场景介绍**：详细对比显示/不显示 `本地连接*` 的两种场景、常见无线网卡型号参考表、硬件并发及 TUN 前提。
- **[docs/HOTSPOT_MECHANISMS.md](./docs/HOTSPOT_MECHANISMS.md)** — **Windows 两代热点架构与 TUN 绑定原理**：剖析 SoftAP 与 Wi-Fi Direct GO 驱动模型、Windows 四个网络枚举平面的集合差异、WinRT 与 `HNetCfg` 控制/数据平面及 `InterfaceGuid` 判别矩阵。
- **[docs/SPECIFICATION.md](./docs/SPECIFICATION.md)** — **功能与约束规格说明书**：定义外部功能约束、CLI 与 `--json` 契约、状态文件 Schema、错误码映射、安全不变量与验收测试准则。
- **[docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md)** — **架构与技术实现文档**：记录模块分层、核心隔离接口、WMI/WinRT/`HNetCfg`/Shell 连接文件夹免提权回退探测细节与单元测试架构。
