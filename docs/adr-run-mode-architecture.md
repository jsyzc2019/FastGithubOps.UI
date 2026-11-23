# ADR：Windows 运行权限策略与透明拦截真实状态观测（方案 A+）

> 状态：**已采纳（方案 A+）**。
> 关联评审：[PR #4](https://github.com/FluxForceDynamics/FastGithubOps.UI/pull/4)（架构提案：允许非管理员降级运行 vs 主线强制提权）、[上游 Issue #2](https://github.com/jsyzc2019/FastGithubOps.UI/issues/2)。

## 决策摘要

1. **维持主线方案 A（非管理员不进入 UI）**：`FastGithub.UI` 启动前校验管理员令牌；普通权限下手动启动提示提权后以退出码 `740` 退出，`--scheduled-start` 登录自启直接以 `740` 退出。
2. **否决方案 B（允许非管理员降级运行 + 运行中一键提权）**：存在系统级清单冲突、代理例外反向阻断与双互斥体竞态三处结构性缺陷。
3. **落地「方案 A+」**：保持管理员准入边界不变，在后端精确追踪 WinDivert 透明拦截真实状态、在降级时主动回滚 `ProxyOverride`，并通过已有 `/diagnostics` 端点接入 UI 顶部状态条与托盘提示，彻底解决「已提权但驱动被安全软件拦截」时用户无感知的真实痛点。

---

## 为什么否决方案 B（允许非管理员进入 UI）

### 1. 后端 `fastgithub.exe` 自身嵌入了 `requireAdministrator`，非管理员 UI 无法拉起后端

- `FastGithub/FastGithub.csproj` 启用了 `FastGithub/app.manifest`，编译产出的 `fastgithub.exe` 内嵌 `<requestedExecutionLevel level="requireAdministrator" uiAccess="false" />`。
- `FastGithub.UI/Program.cs` 通过 `UseShellExecute = false` 调用 `Process.Start`（底层为 Win32 `CreateProcessW`，不支持 UAC 提权）。
- 在开启 UAC 的标准 Windows 环境中，非管理员 UI 启动 `fastgithub.exe` 会直接收到 Win32 Error 740 (`ERROR_ELEVATION_REQUIRED`)，导致 UI 退化为无后端空壳，所谓 `38457` 降级通道实际并未监听。若为了迁就方案 B 拆除后端清单，则会破坏直接运行 `fastgithub.exe` 的 UAC 保护。

### 2. WinDivert 失败时未回滚 `ProxyOverride`，会反向阻断 38457 系统代理

- `DnsInterceptHostedService.StartAsync` 早于 `ExecuteAsync`（驱动打开）执行 `ProxyConflictSolver.SolveAsync`，将所有加速域名写入当前用户注册表 `HKCU\...\Internet Settings\ProxyOverride`。
- 原实现在 WinDivert 加载失败进入降级存活后未触发 `RestoreAsync`，导致用户即便按日志将系统代理设为 `http://127.0.0.1:38457`，GitHub 请求仍因命中 `ProxyOverride` 绕过代理。

### 3. 运行中提权重启存在确定性双互斥体竞态

```mermaid
sequenceDiagram
    participant OldUI as 旧 UI (非管理员)
    participant OldBE as 旧后端 (fastgithub.exe)
    participant NewUI as 新 UI (管理员, --elevation-restart)
    participant NewBE as 新后端 (fastgithub.exe)

    OldUI->>NewUI: Process.Start(runas, --elevation-restart)
    NewUI->>NewUI: 等待 Global\FastGithub.UI 互斥体
    OldUI->>OldBE: GET /shutdown
    OldBE-->>OldUI: 立即返回 200 OK（异步延迟 200ms 后才触发最长 5s 停机）
    OldUI->>OldUI: 退出进程并释放 Global\FastGithub.UI
    NewUI->>NewUI: 抢占互斥体并拉起新后端
    NewUI->>NewBE: StartFastGithub()
    NewBE->>NewBE: 检查 Global\FastGithub 互斥体（无等待）→ 冲突静默退出
```

即便 UI 等待 `Global\FastGithub.UI`，后端 `ServiceExtensions.Run` 对 `Global\FastGithub` 互斥体没有等待重试，新后端大概率撞上仍在停机窗口内的旧后端而直接退出，同时还存在旧后端 `StopAsync` 覆盖新后端 `ProxyOverride` 与端口抢占问题。

---

## 方案 A+ 架构设计

```mermaid
flowchart LR
    UIStart["FastGithub.UI 启动"] --> AdminCheck{"IsAdministrator()?"}
    AdminCheck -- 否 --> Exit740["OfferElevation（手动）\n退出码 740（不进 UI）"]
    AdminCheck -- 是 --> StartBE["拉起继承管理员令牌的 fastgithub.exe"]
    StartBE --> BEInit["DnsInterceptor / TcpInterceptor 打开 WinDivert"]
    BEInit -- 成功 --> TrackOK["PacketInterceptRuntimeState\nmode = transparent"]
    BEInit -- 驱动被拦截/冲突 --> TrackFail["PacketInterceptRuntimeState\nmode = degraded\n立即幂等回滚 ProxyOverride"]
    TrackOK --> Diag["GET /diagnostics\n(caCert + listeners + packetIntercept)"]
    TrackFail --> Diag
    Diag --> UIBar["MainWindow 状态条 / 托盘 / 状态说明\n绿：透明拦截运行中\n黄：CA 证书未信任\n红：驱动失效已降级正向代理"]
```

### 核心改动点

1. **后端运行态聚合（`FastGithub.Configuration/PacketInterceptRuntimeState.cs`）**：
   - `PacketInterceptTracker` 线程安全追踪 DNS 与 TCP 拦截器状态，区分 `starting`、`transparent`、`degraded`、`stopped`、`unsupported`。
   - 当 80/443/22/9418 均未被占用、无需 WinDivert 端口改写时，TCP 状态精确标记为 `not_needed`，避免误判。
2. **局部 TCP 失败及时感知（`FastGithub.PacketIntercept/TcpInterceptHostedService.cs`）**：
   - 每个需端口改写的 TCP 拦截器独立捕获异常并立即上报 `degraded`，不再被 `Task.WhenAll` 中其它持续循环的拦截器永久掩盖。
3. **降级时幂等回滚 `ProxyOverride`（`FastGithub.PacketIntercept/DnsInterceptHostedService.cs` & `ConflictRestoreGate.cs`）**：
   - DNS 透明拦截失败降级时立即撤销 `StartAsync` 写入的系统代理例外，确保用户配置 `http://127.0.0.1:{httpProxyPort}` 兜底正向代理时真正生效；`StopAsync` 复用同一幂等门控，不重复恢复。
4. **诊断端点向后兼容扩展（`FastGithub/Startup.cs`）**：
   - 既有 `/diagnostics` 新增 `packetIntercept` 对象，保留 `caCert`、`listeners`、`ipHealth` 原结构不变。
5. **UI 真实状态条与诊断详情（`FastGithub.UI/MainWindow.xaml(.cs)` & `DiagnosticsSnapshot.cs`）**：
   - 保持主线管理员准入不变，启动后（含初始最小化场景）向 `/diagnostics` 获取真实拦截态与 CA 证书信任态，兼容旧版无 `packetIntercept` 字段后端。
   - 右侧「状态说明」支持即时刷新并展示权限、DNS/TCP 拦截状态、CA 证书、正向代理端口与 `Resolve-DnsName github.com -Type A` 自检命令。

---

## 验证清单

- `dotnet build FastGithub.sln -c Release` 与 `-c Debug` 均 0 错误且不新增编译警告。
- `dotnet FastGithub/bin/Release/net10.0/win-x64/fastgithub.dll --SelfTest` 全量通过（包含 `PacketInterceptStateSelfTest` 9 项状态机与幂等门控断言）。
- 单文件发布产物校验：`fastgithub.exe`、`FastGithub.UI.exe`、`FastGithub.UI.exe.config`、`appsettings.json` 齐全且均嵌入 `requireAdministrator` 清单。
