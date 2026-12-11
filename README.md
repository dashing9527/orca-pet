# Orca Pet (Avalonia + .NET 8 跨平台版)

基于 **.NET 8** + **Avalonia 11** 实现的 Orca 桌面宠物，功能与原 WPF 版（.NET Framework 4.x）对齐，且可与 WPF 版在同一台机器上完全隔离并存。

![Avalonia 实机桌面截图](./preview-avalonia-desktop.png)

## 架构概览

```text
orca-pet-avalonia/
├── OrcaPet.sln
├── build.ps1                      # 本地构建脚本（默认调用 PATH 的 dotnet，不入库 bin/）
├── LICENSE                        # MIT License
├── skins/                         # 默认外置皮肤模板（构建时同步到 bin/skins/）
├── src/
│   ├── OrcaPet.Core/              # .NET 8 独立核心类库（零 UI 依赖）
│   │   ├── Models.cs              # 状态快照、皮肤定义、配置模型、文本清洗
│   │   ├── PetController.cs       # 事件差分、冒泡节流/合并、勿扰汇总、未读镜像、卡住预警
│   │   ├── SkinManager.cs         # 皮肤发现、frames 目录 containment + .png 校验、自动换肤优先级
│   │   ├── StateFileWatcher.cs    # state.json 防抖监听（System.Text.Json）
│   │   ├── OrcaPoller.cs          # CLI 兜底轮询（worktree ps / agent list）
│   │   ├── SettingsStore.cs       # orca-pet.cfg 原子读写
│   │   ├── RuntimeLogger.cs       # 滚动运行日志 + 用户/项目路径脱敏
│   │   ├── CrashLogger.cs         # 崩溃日志落盘（UI 弹窗回调解耦）
│   │   └── PlatformInterop.cs     # Windows P/Invoke（聚焦/全屏勿扰/工作区跳转）+ 非 Windows 降级
│   ├── OrcaPet.Core.Tests/        # xUnit 单元测试（状态差分/DND/远端状态/配置/皮肤安全）
│   └── OrcaPet.Avalonia/          # Avalonia 11 桌面客户端
│       ├── Program.cs             # 单实例、CLI 参数、Software+RedirectionSurface 低内存渲染
│       ├── App.axaml(.cs)         # 无主窗常驻编排、UI 未处理异常钩子、cfg 热重载、--memlog
│       ├── PetVisualControl.cs    # 纯 DrawingContext 渲染三只原创形象 + 外置 PNG 帧 + 表情叠层
│       ├── PetWindow.axaml.cs     # 108×112 透明置顶窗、运行数 A/B/C、迷你模式、拖动/悬停/点击
│       ├── BubbleWindow.axaml.cs  # 会话卡片（失败置顶+复制、未读、远程标签、最近 3 条动作、远程离线）
│       ├── ToastWindow.axaml.cs   # 开始/进展/完成/报错/授权/卡住/勿扰汇总 + 待办常驻气泡（× 关闭）
│       └── TrayIconHelper.cs      # Avalonia 原生跨平台 TrayIcon + 缓存化 32×32 状态徽标
└── plugin/                        # Orca 侧栏插件（CSP 硬化、ExecutablePath 进程隔离、自愈熔断）
```

## Core 共享与同步策略

`OrcaPet.Core` 为纯 `.NET 8` 类库，**当前仅由 Avalonia 版直接引用**；原 WPF 正式版（基于 `.NET Framework 4.x`）保留在独立仓库中零修改，其业务逻辑参考 Avalonia Core 保持对齐。两份实现若后续有业务变更，需按以下清单同步：

- `Models.cs` / `StateFileWatcher.cs`：`state.json` schema 字段（含 `remoteOffline`、`attention`、`failedItems`、`dailyReport`）
- `SettingsStore.cs`：`orca-pet.cfg` 键名与默认值
- `SkinManager.cs`：皮肤 ID 白名单、frames 目录 containment + `.png` 校验、自动换肤优先级（`workspace > bot > 手动`）
- `PetController.cs`：事件差分、冒泡冷却去重、勿扰暂存汇总、待办 `needs-you` 忽略与未读纯镜像规则
- `RuntimeLogger.cs` / `CrashLogger.cs`：滚动日志大小与路径脱敏正则

## 实测资源占用（Windows 11 x64，Software + RedirectionSurface）

| 指标 | 要求红线 | Avalonia 实测值 | 备注 |
| --- | --- | --- | --- |
| **Private Memory** | ≤ 60 MB | **16.1 ~ 17.7 MB** | 远低于红线；零 D3D/WARP/ANGLE 模块加载（`GPU=[]`） |
| **Working Set** | < 100 MB | **72.5 ~ 75.1 MB** | 含 .NET 8 Runtime + Skia 共享只读页 |
| **GC Heap** | 轻量 | **1.5 ~ 1.7 MB** | Workstation GC（`ServerGC=False`） |
| **GDI / USER 句柄** | 轻量 | **28 / 28** | 零 WinForms/GDI 依赖 |
| **空闲 CPU（+20s~+30s 稳态）** | ≈ 0% | **0.53%**（10s 累计 0.422s） | 打盹保持 1 FPS 呼吸 + Zzz 软件重绘，无后台空转 |

## 构建、测试与发布

本仓库默认忽略 `bin/`、`obj/`、`logs/`、`state.json` 与 `orca-pet.cfg`，**对外发布走 GitHub Releases 附件打包**（包含编译好的 `bin/`、`skins/` 与 `plugin/`），不将二进制文件直接提交进 Git 仓库。

```powershell
# 1. 本地编译到 bin\OrcaPet.exe（默认调用 PATH 中的 dotnet，可通过 -DotnetPath / -NuGetCacheDir 覆盖）
.\build.ps1

# 2. 仅编译不拉起（若修改了 plugin/，加 -BumpPluginVersion 自动升 patch 版本以便 Orca 覆盖缓存）
.\build.ps1 -NoLaunch
.\build.ps1 -NoLaunch -BumpPluginVersion

# 3. 运行 Core 单元测试
dotnet test src\OrcaPet.Core.Tests\OrcaPet.Core.Tests.csproj
```

### 插件安装、路径对齐与本地皮肤映射

- **路径根（`petRoot`）**：Orca 安装插件时会把 `plugin/` 复制到 Orca 自己的插件目录，因此插件通过 `petRoot`（宠物安装根目录）统一推导 `state.json`、`bin/orca-pet.cfg`、`bin/skins/` 与 `logs/`。`petRoot` 留空时，插件自动发现正在运行的 `OrcaPet.exe` 所在目录，**绝不在 Orca 插件目录内生成 `state.json`**。可在侧栏面板「路径与同步」中填写目录/状态路径并点击「一键对齐」。
- **皮肤映射本地覆盖（`skins/local.overrides.json`）**：仓库中的 `skins/*/skin.json` 保持纯净（不含任何个人 bot 名或项目名）。个人绑定规则写入已被 `.gitignore` 忽略的 `bin/skins/local.overrides.json`，格式如：
  ```json
  {
    "mikan": ["bot:my-bot"],
    "orca": ["workspace:my-project"]
  }
  ```
  加载优先级为 **`local.overrides.json` > 仓库 `skin.json` 默认**；侧栏面板编辑「绑定规则」仅修改 `local.overrides.json`，不会弄脏仓库文件。
- **双版本共存隔离**：插件进程查询与停止均严格校验 `ExecutablePath`，与 WPF 版同时运行时互不串台、互不误杀。

---

## 与 WPF 版逐项对照完成清单

| 功能项 | 状态 | 说明 / 平台差异 |
| --- | --- | --- |
| 独立仓库，不动 WPF 版 | ✅ 已完成 | 独立目录开发，原 WPF 正式版零修改 |
| 抽取 .NET 8 Core 类库 | ✅ 已完成 | `OrcaPet.Core` 零 UI 依赖，附 xUnit 单元测试；与 WPF 版的同步策略见上文 |
| 三只原创形象（Orca / Mikan / Wisp） | ✅ 已完成 | `PetVisualControl` 纯 `DrawingContext` 自绘，零视觉树膨胀 |
| 外置 PNG 皮肤 + 按谁在干活自动换肤 | ✅ 已完成 | 含目录 containment + `.png` 校验、按 `workspace > bot > 手动` 优先级及 `MinDwellSeconds` 驻留防抖；窗体关闭/卸载时释放位图 |
| 运行数样式 A / B / C、5+N 封顶、定宽 | ✅ 已完成 | A 胶囊 / B 星尘 / C 迷你 agent 徽章全部对齐，超出 5 枚合并为 `+N` 且不撑宽 |
| 会话卡片（工作区/agent/时长/最近 3 条动作/未读） | ✅ 已完成 | 含失败任务置顶 + 一键复制、疑似卡住标签、远程主机标签、远程离线页脚、隐私打码 |
| 冒泡（开始/进展/完成/报错）+ 节流合并 | ✅ 已完成 | 含冷却去重、全屏/手动勿扰暂存与退出后汇总、报错一键复制 |
| 待办「需要你」问号表情 + 常驻气泡（× 关闭） | ✅ 已完成 | 歪头 + 黄色 `?` + 常驻气泡，× 关闭持久化 `DismissedNeedsYou`；未读纯镜像 Orca |
| 拖动、悬停、单击卡片、点行跳工作区、迷你模式、双击聚焦 | ✅ 已完成 | 拖动自动贴边保存、迷你 0.68x 缩放、点行调用 `orca worktree activate` 并聚焦 Orca |
| 托盘图标与右键菜单 | ✅ 已完成 | Avalonia 原生 `TrayIcon` + 缓存化 32×32 状态徽标（不泄漏旧图标） |
| 侧栏面板（进程控制/皮肤/映射/气泡开关/主题/CSP） | ✅ 已完成 | 进程查询与停止均按 `ExecutablePath` 校验隔离；`workspace.list` 异常跳过 reconcile；远端去重与进度键统一优先 `terminalId`/`paneKey` |
| 多机支持（本机 + `remoteEnvironments`） | ✅ 已完成 | 远程轮询、失败退避、3 分钟失联幽灵任务清理（不计入 `completedCount`）与 `remoteOffline` 展示 |
| 随 Orca 启停、崩溃日志、运行日志、`--memlog`、自愈熔断 | ✅ 已完成 | 补齐 Avalonia UI 线程与未观察任务异常钩子；`--simulate-crash` 脱敏实测通过 |

### 已知差异（与 WPF 版及非 Windows 平台）

| 差异点 | 详情说明 |
| --- | --- |
| **位置坐标单位（物理像素 vs 逻辑 DIP）** | Avalonia `Window.Position` 使用物理像素（`PixelPoint`），写入 `orca-pet.cfg` 的 `Left`/`Top` 为物理像素；WPF 版使用逻辑 DIP（96 DPI 基准）。在 100% 缩放下两者一致，高 DPI 下不可直接混用同一份 `orca-pet.cfg` 坐标。 |
| **非 Windows 平台降级** | `PlatformInterop.FocusOrcaWindow()` 与 `IsFullscreenOrPresentationMode()` 在 macOS/Linux 上安全降级返回 `false`（不触发全屏自动勿扰、双击聚焦仅激活工作区 CLI），不影响其余功能运行。 |
| **托盘双击行为** | Avalonia 原生 `TrayIcon` 仅提供单击事件，托盘聚焦 Orca 走托盘右键菜单「聚焦 Orca 窗口」。 |
| **崩溃提示方式** | Avalonia 版崩溃时默认静默写入脱敏日志并交由插件自愈熔断，不弹阻塞式 Win32 MessageBox（`CrashLogger.OnFatalPrompt` 已预留回调）。 |
| **Orca 内嵌 `orca plugin shot`** | 当前桌面无活跃 Orca 工作区窗口时无法自动截图面板，已通过 `orca plugin validate` 校验。 |
