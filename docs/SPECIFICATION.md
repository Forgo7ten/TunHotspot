# TunHotspot 功能与约束规格说明书

本文档仅定义 `TunHotspot` 的外部功能行为、经确认的技术约束、命令行契约、持久化文件格式、错误码/退出码映射、明确非目标、安全不变量与验收测试准则。内部模块划分与底层实现细节参见 [ARCHITECTURE.md](./ARCHITECTURE.md)；设备场景判别参见 [COMPATIBILITY_GUIDE.md](./COMPATIBILITY_GUIDE.md)；底层热点机制原理参见 [HOTSPOT_MECHANISMS.md](./HOTSPOT_MECHANISMS.md)。

---

## 1. 功能定位与能力边界

### 1.1 核心功能

`TunHotspot` 是面向 Windows 10/11 的命令行工具（`tunhotspot.exe`），用于将选定的三层 VPN/TUN 虚拟网卡绑定为 Windows 移动热点（Mobile Hotspot）的上游公共接口，使连接热点的终端设备无需配置代理即可透明通过该 TUN 接口转发 IP 流量。

系统支持双路径绑定与场景自动判别：

1. **WinRT 原生绑定路径（主路径）**：针对具备匹配 Windows `ConnectionProfile` 且热点能力为 `Enabled` 的 TUN 网卡，直接将移动热点上游绑定至该 `ConnectionProfile`。无论无线网卡属于传统暴露 `本地连接*` 型（`Case1_IcsVisible`）还是现代隐藏型（`Case2_IcsHidden`），均可在标准用户权限下直接完成启动与停止。
2. **传统 ICS 共享路径（条件回退与显式一键配置路径）**：针对热点开启后在 Windows“网络连接”中暴露热点私有接口（如 `本地连接*`）的设备（`Case1_IcsVisible`），支持在管理员权限下一键启动移动热点、自动识别唯一热点私有接口并建立 TUN（公共端）至热点私有口（私有端）的传统 Internet 连接共享（ICS）绑定，以及在停止时一键解除共享并关闭热点。
3. **场景兼容性检测（`check`）与只读诊断（`diagnose`）**：自动识别当前设备的无线热点能力、TUN 绑定就绪状态，以及热点私有接口属于 `Case1_IcsVisible` 还是 `Case2_IcsHidden`，给出明确的推荐模式与执行命令。

### 1.2 明确非目标（Out of Scope）

以下内容不在本工具范围内：

- 不包含系统托盘、桌面图形界面（GUI）、Windows 服务、计划任务、开机自启或常驻后台守护进程。
- 不读取、不修改、不持久化 Windows 移动热点的 SSID、Wi-Fi 密码、加密方式、频段（2.4 GHz / 5 GHz / 6 GHz）或“无客户端连接自动关闭”空闲超时设置（复用用户在 Windows“设置 -> 移动热点”中已保存的配置）。
- 不内置后台常驻的 TUN 掉线监控或自动断网 Kill-Switch 守护进程。
- 不提供多张物理无线网卡的手动发射端指定（由 Windows 自动选择承载移动热点的无线网卡）。
- 不将纯应用层代理（HTTP / SOCKS5 / PAC 系统代理模式）转换为三层透明网关；不修改任何 VPN 客户端配置文件、路由表、DNS 设置、Windows 防火墙规则或 `NetNat` 对象；不自建独立 DHCP/NAT 服务。

---

## 2. 经确认的系统与技术约束

1. **开发语言与目标框架**：
   - 语言与运行时：C# / .NET 6
   - Target Framework：`net6.0-windows10.0.19041.0`
   - 最低支持操作系统：Windows 10 版本 2004（Build `19041`）及以上版本，以及所有 Windows 11 版本。
2. **构建与分发形态**：
   - 默认构建采用框架依赖（Framework-Dependent）配置，依赖本机 .NET 6 Runtime。
   - 提供 `win-x64` 自包含单文件发布配置（Publish Profile：`win-x64-singlefile`），输出独立零依赖的 `tunhotspot.exe`。
3. **权限模型**：
   - 程序不包含 `requireAdministrator` 应用清单，默认以**标准用户权限**运行，不触发 UAC 弹窗。
   - WinRT 模式下的 `start`、`stop` 以及全部查询与诊断命令（`status`、`clients`、`adapters`、`check`、`check --probe-hotspot`、`diagnose`、`config`）均支持在标准用户权限下运行。
   - **仅当执行传统 ICS 配置变更时要求管理员权限**：包括显式执行 `tunhotspot start --mode ics`、`--mode auto` 在 WinRT 不可用时触发 ICS 条件回退，以及对 `strategy == "ICS"` 的活跃会话执行 `tunhotspot stop`。权限不足时立即返回 `ELEVATION_REQUIRED`（退出码 `3`）。
4. **输出语言与格式约束**：
   - CLI 终端标准输出与错误输出统一使用简洁英文；设计、规格与使用文档统一使用客观中文。
   - 所有命令均支持全局 `--json` 标志，开启后仅向 `stdout` 输出单个结构化 JSON 信封对象，`stderr` 保持为空。
5. **状态存储位置**：
   - 默认目录：`%LOCALAPPDATA%\TunHotspot\`
   - 环境变量覆盖：当设置了非空环境变量 `TUNHOTSPOT_STATE_DIR` 时，以该路径作为状态目录。

---

## 3. 核心业务行为规范

### 3.1 TUN 网卡三级解析优先级

在需要确定目标 TUN 网卡时，严格按以下三级优先级执行，且全程以网卡 `Guid` 作为唯一身份标识：

1. **优先级 1 — 命令行显式指定 `--tun <Name|Description|GUID>`**：
   - 按不区分大小写的完整网卡名称、完整描述或 `Guid`（兼容连字符格式与花括号格式）匹配。
   - 匹配数量为 `0`（`TUN_NOT_FOUND`）、大于 `1`（`TUN_AMBIGUOUS`），或在要求在线时状态不为 `Up`（`TUN_NOT_UP`），立即返回退出码 `2`。
2. **优先级 2 — 用户默认配置（`config.json` 中的 `defaultTunGuid`）**：
   - 未传入 `--tun` 且 `config.json` 中保存了 `defaultTunGuid` 时，仅按该 `Guid` 查找网卡。
   - 若该网卡不存在或状态不为 `Up`，立即返回 `DEFAULT_TUN_UNAVAILABLE`（退出码 `2`），**禁止静默切换到其他在线虚拟网卡或物理网卡**。
3. **优先级 3 — 在线虚拟 TUN 启发式唯一识别**：
   - 未传入 `--tun` 且未配置默认 TUN 时，在状态为 `Up` 的非硬件虚拟网卡中筛选匹配常见 TUN/TAP 命名特征的候选。
   - 恰好存在 `1` 个候选时选中该网卡；存在 `0` 个（`TUN_NOT_FOUND`）或多个（`TUN_AMBIGUOUS`）时返回退出码 `2`，并在提示中列出当前在线虚拟网卡供显式指定。

### 3.2 `start` 行为与模式决策规则

`tunhotspot start` 支持 `--mode <auto|winrt|ics>`（默认 `auto`）：

1. **前置状态校验**：若 `session.json` 损坏或 `schemaVersion` 不受支持（或依赖/写入 `config.json` 时发现其损坏），立即返回 `STATE_FILE_CORRUPTED`（退出码 `1`），保留原文件不覆盖。
2. **模式分派**：
   - **`auto`（默认模式 — WinRT 优先 + 条件 ICS 回退）**：
     1. 解析目标在线 TUN 网卡。
     2. 检查该 TUN `Guid` 是否存在精确匹配的 Windows `ConnectionProfile` 且 `TetheringCapability == Enabled`。
     3. 若满足 WinRT 条件：始终优先执行 **WinRT 绑定流程**（即使设备属于暴露 `本地连接*` 的 `Case1_IcsVisible` 机型，也优先采用免管理员提权的 WinRT 路径）。
     4. 若不满足 WinRT 条件：
        - 当前进程未处于管理员权限时，返回退出码 `3`（`PROFILE_NOT_FOUND` 或 `TETHERING_NOT_CAPABLE`），说明 WinRT 不可用的具体原因，并提示若设备支持传统 ICS 可在管理员终端执行 `tunhotspot start --mode ics`。
        - 当前进程已具备管理员权限时，自动转入下述 **ICS 绑定流程**。
   - **`winrt`（强制 WinRT 模式）**：
     - 严格要求目标 TUN 具备精确匹配的 `ConnectionProfile` 且 `TetheringCapability == Enabled`；不满足时直接返回退出码 `3`，绝不回退至传统 ICS 或物理网卡。
   - **`ics`（强制传统 ICS 一键配置模式）**：
     - 要求管理员权限（未提权时立即返回 `ELEVATION_REQUIRED`，退出码 `3`）。
     - 执行 **ICS 绑定流程**：
       1. 检查当前移动热点状态：
          - 若已处于 `On` 且存在匹配同一 `tunGuid` 且 `strategy == "ICS"` 的有效 `session.json`：幂等确认 ICS 共享状态并返回成功（`alreadyRunning = true`）。
          - 若已处于 `On` 但无有效会话、绑定不同 TUN 或原策略为 `"WinRT"`：未指定 `--force` 时返回 `HOTSPOT_CONFLICT`（退出码 `4`）；指定 `--force` 时先清理旧 ICS 绑定（若有）、关闭现有热点并确认到达 `Off`，再继续执行全新开启。
       2. 记录启动前在线网卡集合，启动移动热点并确认状态到达 `On`。
       3. **最小差异切换、读回校验与失败关闭（Fail-Closed）回滚保证**：在确认热点 `On` 后，检测新激活且具备有效非 APIPA IPv4 地址的唯一热点私有接口，并在传统网络连接集合中将目标 TUN 设为公共共享端（Public）、将热点私有口设为私有共享端（Private）：
          - 对移动热点开启时系统自动建立的旧公共端（Public）允许平滑替换为目标 TUN（保留已处于 Private 的热点接口不重复启停）；但若存在其他无关连接占用私有端（Private，如虚拟机或局域网共享）且未指定 `--force`，仍返回 `HOTSPOT_CONFLICT`（退出码 `4`）。
          - 写入共享配置后必须重新读取两端配置完成读回校验（Read-Back Verification）。
          - 若未检测到唯一热点私有接口、热点私有口对传统 ICS 隐藏（`Case2_IcsHidden` -> `ICS_INTERFACE_NOT_VISIBLE`）、存在第三方 `Private` 冲突（未传 `--force` -> `HOTSPOT_CONFLICT`）、启用共享失败或读回校验失败，**必须尽力恢复变更前的 ICS 共享快照并将刚刚开启的移动热点重新关闭至 `Off`**，然后返回对应错误，绝不允许热点在未完成 TUN 绑定的状态下裸奔运行。
       4. 确认热点 `On` 且绑定完成后原子写入 `session.json`（`strategy = "ICS"`，记录 `privateAdapterGuid`）；若传入 `--save-default` 则同步更新 `config.json`。

### 3.3 `stop` 行为与恢复规则

1. 若 `session.json` 损坏：返回 `STATE_FILE_CORRUPTED`（退出码 `1`），保留文件不删。
2. 若不存在 `session.json`：
   - 未指定 `--force`：拒绝关闭未知归属的热点，返回 `HOTSPOT_CONFLICT`（退出码 `4`）。
   - 指定 `--force`：通过系统当前可用连接 Profile 强制关闭活跃移动热点并确认 `Off`。
3. 若存在有效 `session.json`：
   - **当 `session.strategy == "WinRT"`**：
     - 优先使用 `session.tunGuid` 对应的 `ConnectionProfile` 关闭热点；若 VPN/TUN 客户端已提前退出导致原 TUN Profile 消失，自动通过系统全局 `GetInternetConnectionProfile()` 执行恢复关闭。
     - 仅在确认移动热点状态到达 `Off` 后删除 `session.json`；若未能确认 `Off`，保留 `session.json` 并返回 `STOP_FAILED`（退出码 `5`）。
   - **当 `session.strategy == "ICS"`**：
     - 要求管理员权限；若未以管理员运行，返回 `ELEVATION_REQUIRED`（退出码 `3`）并保留 `session.json`。
     - 先解除 `session.tunGuid` 与 `session.privateAdapterGuid` 上的传统 ICS 共享配置，再关闭移动热点并确认状态到达 `Off`，最后删除 `session.json`。任一步骤未能确认完成时保留 `session.json`。

### 3.4 `check` 场景兼容性检测规则

`tunhotspot check` 用于判别当前电脑属于哪种热点共享场景及可用绑定方案：

1. **移动热点当前已处于 `On`（纯被动只读）**：
   - 不重启、不中断现有热点。直接识别活跃热点私有接口，并检测该接口是否出现在系统“网络连接”（`ncpa.cpl` / `HNetCfg`）集合中（标准用户权限下同样支持只读可见性判别）：
     - 若可见：判定为 `Case1_IcsVisible`（`icsVisibility = "IcsVisible"`）；
     - 若在底层网卡与 IPv4 层存在但未出现在“网络连接”中：判定为 `Case2_IcsHidden`（`icsVisibility = "IcsHidden"`）。
   - **非托管热点 + 在线 TUN 冲突提示**：若当前移动热点并非由有效 `session.json` 托管（`Ownership == "Unmanaged"`），且同时检测到目标/候选 TUN 网卡处于 `Up` 状态，评估结果将 `unmanagedHotspotConflict` 置为 `true`（`status`、`check`、`diagnose` 均输出告警，提示默认热点拓扑可能与 TUN 路由或 Fake-IP 冲突，建议执行 `tunhotspot start --force` 或 `tunhotspot start --mode ics --force` 重绑定至 TUN）。
2. **移动热点当前处于 `Off` 且未传 `--probe-hotspot`（纯被动只读）**：
   - 绝不自动开启热点。报告 `scenario = "UnknownWhileHotspotOff"`、`icsVisibility = "UnknownWhileHotspotOff"`，同时输出当前 TUN 的 WinRT 就绪状态，并在 `hint` 中提示运行 `tunhotspot check --probe-hotspot` 或手动开启热点以验证是否暴露 `本地连接*`。
3. **移动热点当前处于 `Off` 且显式传入 `--probe-hotspot`（临时探测并自动复原）**：
   - 记录启动前在线网卡快照，临时开启移动热点，等待热点私有接口就绪并完成 `Case1_IcsVisible` / `Case2_IcsHidden` 可见性判定后，**无条件将移动热点关闭回 `Off`**（即使探测中途发生异常也保证执行回滚关停）。
4. **推荐策略准则**：
   - 只要目标 TUN 满足 WinRT 条件（`winRtSupported == true`），无论设备属于 `Case1_IcsVisible` 还是 `Case2_IcsHidden`，`recommendedMode` 均优先给出 `WinRT`（`tunhotspot start`）。
   - 仅当 WinRT 不可用且设备确认为 `Case1_IcsVisible`（且 TUN 在网络连接中可见）时，`recommendedMode` 给出 `ICS`（`tunhotspot start --mode ics`）。
   - 两者均不满足时给出 `Unsupported`。

---

## 4. CLI 命令与参数契约

| 命令 | 参数与子选项 | 权限要求 | 读写属性 |
|---|---|---|---|
| `tunhotspot start` | `[--tun <Name\|Desc\|GUID>] [--mode <auto\|winrt\|ics>] [--save-default] [--force] [--json]` | WinRT 免提权；ICS 需管理员 | 启停系统热点、配置 ICS（仅 ICS 模式）、读写状态文件 |
| `tunhotspot stop` | `[--force] [--json]` | WinRT 会话免提权；ICS 会话需管理员 | 关闭系统热点、解除 ICS（仅 ICS 会话）、删除 `session.json` |
| `tunhotspot status` | `[--tun <Name\|Desc\|GUID>] [--json]` | 标准用户 | 纯只读（绝不修改或清理 `session.json`） |
| `tunhotspot clients` | `[--json]` | 标准用户 | 纯只读 |
| `tunhotspot adapters` | `[--all] [--json]` | 标准用户 | 纯只读 |
| `tunhotspot check` | `[--tun <Name\|Desc\|GUID>] [--probe-hotspot] [--json]` | 标准用户 | 默认纯只读；加 `--probe-hotspot` 时临时启停热点探测（不写状态文件） |
| `tunhotspot diagnose` | `[--json]` | 标准用户 | 纯只读（含被动兼容性评估快照） |
| `tunhotspot config` | `<show \| set-tun <Name\|Desc\|GUID> \| clear-tun> [--json]` | 标准用户 | 读写 `config.json` |

全局选项：`--json`、`-h` / `--help` / `/?`、`--version`。

---

## 5. 持久化文件与 `--json` 输出契约

### 5.1 `session.json`（`schemaVersion = 1`）

仅在 `start` 确认热点状态到达 `On`（且 ICS 模式下共享绑定成功）后写入；仅在 `stop`（或 `start --force` 前置关停）确认热点到达 `Off` 后删除。

WinRT 会话示例：

```json
{
  "schemaVersion": 1,
  "strategy": "WinRT",
  "sessionId": "d4f2b8a1-3c4d-4e5f-8a9b-0c1d2e3f4a5b",
  "tunGuid": "11111111-1111-4111-8111-111111111111",
  "tunAdapterNameAtStart": "Mihomo",
  "profileNameAtStart": "Mihomo",
  "privateAdapterGuid": null,
  "privateAdapterNameAtStart": null,
  "startedHotspot": true,
  "startedAtUtc": "2026-11-29T01:45:00+00:00"
}
```

ICS 会话示例：

```json
{
  "schemaVersion": 1,
  "strategy": "ICS",
  "sessionId": "8f31c6e2-91a2-4c77-b84d-2e5a9f01b3c4",
  "tunGuid": "11111111-1111-4111-8111-111111111111",
  "tunAdapterNameAtStart": "Mihomo",
  "profileNameAtStart": "",
  "privateAdapterGuid": "12345678-1234-4321-abcd-111122223333",
  "privateAdapterNameAtStart": "本地连接* 12",
  "startedHotspot": true,
  "startedAtUtc": "2026-11-29T02:00:00+00:00"
}
```

校验规则：根元素必须为 JSON Object，`schemaVersion` 必须显式为整数 `1`，`strategy` 必须为 `"WinRT"` 或 `"ICS"`，`sessionId` 非空，`tunGuid` 为非全零有效 `Guid`，且 `privateAdapterGuid` 非空时不得为全零 `Guid`。不满足时判定为 `Corrupted`。

### 5.2 `config.json`（`schemaVersion = 1`）

```json
{
  "schemaVersion": 1,
  "defaultTunGuid": "11111111-1111-4111-8111-111111111111",
  "defaultTunDisplayName": "Mihomo"
}
```

执行 `tunhotspot config clear-tun` 后，`defaultTunGuid` 与 `defaultTunDisplayName` 置为 `null`。

### 5.3 `--json` 信封结构

1. **成功响应**（写入 `stdout`，`stderr` 为空）：
   ```json
   {
     "ok": true,
     "command": "start",
     "data": {
       "state": "On",
       "strategy": "WinRT",
       "alreadyRunning": false,
       "forcedRestart": false,
       "savedAsDefault": false,
       "tunGuid": "11111111-1111-4111-8111-111111111111",
       "tunAdapterName": "Mihomo",
       "tunDescription": "Meta Tunnel",
       "resolutionSource": "AutoDetected",
       "profileName": "Mihomo",
       "privateAdapterGuid": null,
       "privateAdapterName": null,
       "clientCount": 0,
       "sessionId": "d4f2b8a1-3c4d-4e5f-8a9b-0c1d2e3f4a5b"
     }
   }
   ```
2. **失败响应**（`--json` 模式下写入 `stdout` 且 `stderr` 为空；普通文本模式下错误写入 `stderr`）：
   ```json
   {
     "ok": false,
     "command": "start",
     "error": {
       "code": "ELEVATION_REQUIRED",
       "message": "Administrator privileges are required to start hotspot sharing in legacy ICS mode ('--mode ics').",
       "hint": "Re-run 'tunhotspot start --mode ics' in an Administrator terminal, or use 'tunhotspot start' (WinRT mode) without elevation if your TUN has a ConnectionProfile."
     }
   }
   ```

---

## 6. 错误码与标准退出码

| 错误码 (`error.code`) | 退出码 (`ExitCode`) | 触发条件 |
|---|---|---|
| `INVALID_ARGUMENTS` | `1` (`GeneralError`) | 未知子命令、未知选项、缺少参数值或 `--mode` 取值非法 |
| `STATE_FILE_CORRUPTED` | `1` (`GeneralError`) | `session.json` 或 `config.json` 语法损坏、字段非法或 `schemaVersion != 1` |
| `UNKNOWN_ERROR` | `1` (`GeneralError`) | 操作取消或未预期的运行时异常 |
| `TUN_NOT_FOUND` | `2` (`AdapterError`) | `--tun` 未命中任何网卡，或自动识别未发现活跃 TUN 网卡 |
| `TUN_AMBIGUOUS` | `2` (`AdapterError`) | `--tun` 命中多个网卡，或自动识别发现多个活跃 TUN 网卡 |
| `TUN_NOT_UP` | `2` (`AdapterError`) | 目标 TUN 网卡当前状态不为 `Up` |
| `DEFAULT_TUN_UNAVAILABLE` | `2` (`AdapterError`) | `config.json` 中配置的默认 TUN 不存在或状态不为 `Up` |
| `PROFILE_NOT_FOUND` | `3` (`CapabilityError`) | 目标 TUN 不存在精确匹配的 Windows `ConnectionProfile`（且无法回退 ICS） |
| `TETHERING_NOT_CAPABLE` | `3` (`CapabilityError`) | 目标 TUN `ConnectionProfile` 的 `TetheringCapability != Enabled`（且无法回退 ICS） |
| `ELEVATION_REQUIRED` | `3` (`CapabilityError`) | 执行 ICS 模式启动或停止 ICS 会话时未具备管理员权限 |
| `ICS_INTERFACE_NOT_VISIBLE` | `3` (`CapabilityError`) | 目标 TUN 或热点私有接口未暴露在传统 ICS 连接集合中（如 `Case2_IcsHidden` 强行指定 `--mode ics`） |
| `HOTSPOT_CONFLICT` | `4` (`HotspotConflict`) | 未传 `--force` 时遇到已运行的非托管/异源热点、其他连接已占用 ICS 共享，或无会话执行 `stop` |
| `HOTSPOT_IN_TRANSITION` | `5` (`OperationFailed`) | 移动热点长时间处于 `InTransition` 或 `Unknown` 状态无法稳定 |
| `HOTSPOT_PRIVATE_ADAPTER_NOT_FOUND` | `5` (`OperationFailed`) | ICS 模式下热点已开启，但超时内未检测到具备有效私有 IPv4 的热点私有接口（已自动回滚关停热点） |
| `HOTSPOT_PRIVATE_ADAPTER_AMBIGUOUS` | `5` (`OperationFailed`) | ICS 模式下检测到多个候选无线私有接口，拒绝猜测绑定对象（已自动回滚关停热点） |
| `START_FAILED` | `5` (`OperationFailed`) | 系统热点启动失败、状态确认 `On` 超时或 ICS `EnableSharing` 调用失败 |
| `STOP_FAILED` | `5` (`OperationFailed`) | 系统热点停止失败、无可用恢复 Profile、解除 ICS 失败或状态确认 `Off` 超时 |

---

## 7. 安全不变量（Non-Negotiable Invariants）

1. **禁止静默回退物理网络**：在任何模式下（含 `--force`），只要目标 TUN 缺失、离线，或所选绑定模式无法将流量明确绑定至目标 TUN，必须立即失败退出，严禁让移动热点直接绑定到物理 Wi-Fi 或以太网连接。
2. **ICS 启动失败强制回滚（Fail-Closed）**：在 ICS 模式下，一旦热点已触发启动但后续私有接口识别、ICS 共享配置或读回校验任一环节失败，必须在退出前尽力恢复变更前的 ICS 共享快照并自动关闭该移动热点。
3. **禁止破坏无关系统配置**：WinRT 路径绝不增删或修改任何传统 ICS 规则；ICS 路径在未指定 `--force` 时绝不清除其他连接已有的第三方 `Private` ICS 共享，在 `stop` 时仅解除当前会话记录的公共/私有接口共享；所有路径均不修改系统保存的热点 SSID/密码、防火墙规则或网络栈设置。
4. **未确认关闭前绝不删除会话文件**：`stop` 过程中若未能完成 ICS 解绑（针对 ICS 会话）并确认移动热点到达 `Off` 状态，必须原样保留 `session.json`。
5. **损坏状态文件保护**：当 `session.json` 或 `config.json` 损坏或版本未知时，拒绝猜测归属且绝不自动删除或覆写原文件。
6. **零敏感凭据落盘与输出**：状态文件、控制台文本、JSON 响应与诊断快照均不得包含任何 Wi-Fi 密码、热点密钥或 VPN 订阅凭据。
7. **推荐安全关停顺序**：由于本工具不包含后台常驻监控进程，正常结束热点共享时应先执行 `tunhotspot stop` 确认热点关闭，再退出 VPN/TUN 客户端。

---

## 8. 验收测试准则（Acceptance Criteria）

### 8.1 核心功能与兼容性检测验收

- **环境与场景检测**：标准用户运行 `tunhotspot adapters`、`tunhotspot check`、`tunhotspot diagnose`（均含 `--json`），输出合法 JSON，准确列出 TUN 与无线网卡信息，在热点开启态下准确区分 `Case1_IcsVisible` 与 `Case2_IcsHidden`，热点关闭态下运行 `tunhotspot check` 不触发热点启动。
- **主动探测闭环**：热点关闭态下运行 `tunhotspot check --probe-hotspot`，临时开启热点完成可见性分类后自动恢复为 `Off`，不遗留 `session.json`。
- **WinRT 启停闭环**：执行 `tunhotspot start` -> 终端连接获取 DHCP 地址、网关与 DNS -> 终端流量进入选定 TUN 客户端日志 -> `tunhotspot clients` 与 `tunhotspot status` 显示准确 -> `tunhotspot stop` 确认 `Off` 并删除 `session.json` -> 系统保存的热点 SSID/密码保持不变。
- **ICS 一键启停与回滚闭环**：
  - 非管理员执行 `tunhotspot start --mode ics` 立即返回退出码 `3`（`ELEVATION_REQUIRED`）。
  - 在 `Case1_IcsVisible` 环境以管理员执行 `tunhotspot start --mode ics`，成功开启热点并绑定公共/私有 ICS 共享，写入 `strategy = "ICS"` 的 `session.json`；执行 `tunhotspot stop` 成功解除共享、关闭热点并清理会话。
  - 在 `Case2_IcsHidden` 环境以管理员执行 `tunhotspot start --mode ics`，识别到私有口对 ICS 不可见后自动将热点回滚至 `Off`，返回 `ICS_INTERFACE_NOT_VISIBLE`（退出码 `3`），不写入 `session.json`。

### 8.2 身份解析、冲突保护与异常恢复验收

- **TUN 身份与默认偏好**：支持精确名称、描述、GUID 选择；多在线 TUN 候选拒绝猜测（`TUN_AMBIGUOUS`）；`config.json` 默认 TUN 离线时报错（`DEFAULT_TUN_UNAVAILABLE`）且不切换到其他网卡。
- **幂等与冲突控制**：同一会话重复 `start` 幂等返回退出码 `0`；非托管热点运行或异源会话存在时，无 `--force` 的 `start` / `stop` 均返回 `HOTSPOT_CONFLICT`（退出码 `4`），加 `--force` 时正常接管重启或强制停止。
- **TUN 异常退出后的恢复关闭**：WinRT 会话运行期间强制关闭 VPN 客户端使 TUN 网卡及 `ConnectionProfile` 消失，执行 `tunhotspot stop` 自动通过系统全局 Internet Profile 将热点安全关闭至 `Off` 并清理 `session.json`。
- **状态损坏保护**：构造损坏或未知 `schemaVersion` 的 `session.json`，`start` 与 `stop` 均返回退出码 `1` 并保留原文件。

### 8.3 无线硬件并发拓扑与协议验证矩阵

跨机型实测时应分别记录系统版本（`winver`）、无线网卡硬件 ID 与驱动版本、`netsh wlan show wirelesscapabilities` 结果，并覆盖以下维度：

1. **无线并发拓扑矩阵**：
   - **单无线网卡 STA + GO 并发**：同一张 Wi-Fi 网卡同时连接路由器（STA）并发射热点（GO），验证同信道/跨信道并发稳定性。
   - **有线以太网 + Wi-Fi 热点**：以太网承担上游连接、Wi-Fi 网卡专职承担热点发射，排除单卡并发限制影响。
2. **协议与路由验证清单**：
   - IPv4 TCP / HTTPS 访问与分流规则命中；
   - IPv4 UDP 与 QUIC / HTTP3 传输；
   - 客户端 DNS 解析无异常泄漏；
   - IPv6 连通性或预期阻断行为；
   - 热点运行期间 VPN 断开与重连后的恢复行为。
