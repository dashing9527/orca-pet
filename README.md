# Orca Pet

一个给 [Orca](https://orca.dev) 用的轻量桌面宠物：**不用切回 Orca**，就能看到哪个 agent 在干活、正在干什么。

[English](./README.en.md) | 简体中文

![桌面上的 Orca Pet](./preview-avalonia-desktop.png)

## 功能

- **实时状态**：卡片显示正在运行的 agent、当前工具调用（工具名 + 参数摘要）、最近几条动作
- **自动换肤**：按"谁在干活"自动切形象（bot 或工作区），带最短驻留时间，不来回跳
- **未读与"需要你"**：未读角标 `•N`；agent 等你处理时歪头 + 问号 + 常驻气泡（可 × 关闭）
- **冒泡提醒**：开始 / 进展 / 完成 / 报错，节流合并，不刷屏
- **侧栏面板**：进程状态、路径对齐、皮肤切换、运行数样式（胶囊 / 星尘 / 徽章）、行为开关，主题跟随 Orca
- **轻量**：事件驱动、不轮询、不走 GPU；空闲 CPU ≈ 0，200% 缩放下工作集约 80MB
- **不挡事**：透明点击穿透窗口、拖动记忆位置、迷你模式、托盘菜单、随 Orca 自启
- **多机**：配对的其他 Orca 服务器上的任务也要一起显示
- **自愈**：崩溃写 `logs/crash-*.log`，插件会自动把宠物拉起来

## 环境要求

- 已开启插件的 [Orca](https://orca.dev)
- .NET 8 SDK（自行编译宠物），或使用编译好的 `OrcaPet.exe`
- 在 Windows 11 上实测；macOS / Linux 代码支持但未验证

## 安装

### 1. 装插件

从 [最新 Release](https://github.com/dashing9527/orca-pet/releases/latest) 下载 `orca-pet-plugin-x.y.z.zip`，解压后：

```bash
orca plugin install <解压出来的 plugin 目录>
# 按提示带上 --approve <fingerprint>
```

或者直接装本仓库的 `plugin/` 目录：

```bash
git clone https://github.com/dashing9527/orca-pet
orca plugin install orca-pet/plugin
```

### 2. 编译并运行宠物

```powershell
.\build.ps1            # 编译到 bin\OrcaPet.exe 并启动
.\build.ps1 -NoLaunch  # 只编译
```

在侧栏面板里打开"随 Orca 启动"后，之后会跟着 Orca 一起起来。

### 3. 打开面板

Orca 右侧栏点 **桌面宠物设置**，或者：

```bash
orca plugin open local.pet-state-bridge --panel pet-settings
```

## 使用

- **点宠物**：会话卡片 —— 工作区、agent、时长、最近几条动作、未读、失败任务
- **拖动**：自动贴边并记住位置
- **悬停**：看当前状态
- **托盘图标**：右键可聚焦 Orca、迷你模式、退出
- **侧栏面板**：皮肤、映射规则、气泡开关、勿扰、路径等都在这里

## 皮肤

皮肤放在 `bin/skins/<id>/`，包含 `skin.json` 和 PNG 帧；扔一个新目录进去，面板里马上能选，不用重新编译。

仓库里的 `skins/*/skin.json` 保持干净；个人绑定规则写进 `bin/skins/local.overrides.json`（已被 gitignore），覆盖默认值：

```json
{
  "mikan": ["bot:my-bot"],
  "orca":  ["workspace:my-project"]
}
```

优先级：本地覆盖 > 仓库默认 > 面板手动选择。

## 多机

在面板里填 `remoteEnvironments`（已配对的 Orca 服务器）。远端任务会带主机标签合并到同一张卡片；远端离线会单独提示，3 分钟没心跳的幽灵任务会被清掉。

## 资源占用

Windows 11 x64、软件渲染、200% 缩放实测：

| 指标 | 数值 |
| --- | --- |
| Private Memory | 约 16–18 MB |
| 工作集 | 约 72–80 MB |
| GC 堆 | 约 1.5 MB |
| 空闲 CPU | ≈ 0%（空闲 1 FPS 呼吸动画） |

## 开发

```powershell
.\build.ps1 -NoLaunch                     # 编译
.\build.ps1 -NoLaunch -BumpPluginVersion  # 改过 plugin/ 时自动升 patch 版本
dotnet test src\OrcaPet.Core.Tests\OrcaPet.Core.Tests.csproj
```

### 目录

```text
src/OrcaPet.Core/       # 零 UI 核心：状态模型、差分、皮肤、配置、日志
src/OrcaPet.Avalonia/   # 桌面客户端：窗口、绘制、托盘
src/OrcaPet.Core.Tests/ # xUnit 单元测试
plugin/                 # Orca 侧栏插件（状态桥 + 设置面板）
skins/                  # 默认皮肤，构建时同步到 bin/skins
```

## 隐私

无遥测。日志只留在本机，用户与项目路径已脱敏。

## 许可证

MIT，见 [LICENSE](./LICENSE)。

