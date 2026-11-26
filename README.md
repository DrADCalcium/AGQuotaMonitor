<div align="center">
  <img src="Desktop/Assets/app-icon.svg" width="84" height="84" alt="AGQuotaMonitor Icon" />
  <h1>AGQuotaMonitor</h1>
  <p>面向 Windows 10 / 11 的 <strong>Google Antigravity 订阅额度常驻监视器</strong></p>
  <p>
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-0C8F98.svg" alt="License: MIT" /></a>
    <a href="#环境要求"><img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D4.svg" alt="Platform: Windows" /></a>
    <a href="https://dotnet.microsoft.com/download/dotnet/10.0"><img src="https://img.shields.io/badge/.NET-10.0-512BD4.svg" alt="Runtime: .NET 10" /></a>
  </p>
</div>

基于 `.NET 10` 与原生 `WPF` 构建，提供系统托盘常驻、Windows 任务栏嵌入式双行小组件、低额度分级提醒、外网/代理连通性预检，以及适配新版授权码机制的应用内重登闭环。

---

## 核心特性

- **全量额度池与多周期视图**
  解析官方 `agy` CLI 的额度报告与状态栏数据，按「额度池 × 周期窗口」（`5h`、`weekly`、`daily`、`monthly`、`14d` 等）展示剩余百分比、绝对余额、关联模型与预计重置时间；支持按周期/来源筛选及一键复制 CSV。
- **Windows 原生任务栏小组件 & 托盘常驻**
  支持嵌入主任务栏（「右侧通知区旁」或「任务栏最左侧」），提供 X / Y 物理像素级偏移调节并自动避让其他任务栏小组件；可勾选一个或多个额度池实时显示 `5h` 与 `1w` 剩余比例，图标随系统深浅色主题自动切换。
- **防瞬时误判与低打扰轮询**
  - **发车前外网/代理连通性预检**：冷启动 `agy.exe` 前先校验 Google OAuth 连通性并动态同步系统代理（`HTTPS_PROXY` / `HTTP_PROXY`）；网络或代理未就绪时直接跳过调用并在界面提示，绝不误触发登录流程或后台弹浏览器。
  - **状态栏采样免冷启 & 自适应间隔**：开启 CLI 状态栏采样后，**30 分钟**内有新鲜样本时自动免除后台冷启动且抑制重登判定；无状态栏样本时按前台 `5m` / 托盘 `15–20m` / 锁屏或电池 `30m` 低频轮询，并在已知额度重置点（`reset + 15s`）自动唤醒核验。
  - **二次静默复检**：单次偶发鉴权超时先间隔 45 秒静默复检一次，仅在连续确认失效或明确返回 `invalid_grant` 时才判定登录过期。
- **应用内重登与验证码输入闭环**
  确认 Refresh Token 过期后发送一次桌面系统通知并暂停后台轮询；面板横幅内置 **「重新登录」**、**「复制登录链接」** 与 **登录验证代码输入框**，无需弹出终端黑窗即可粘贴浏览器返回的验证代码完成续期并自动恢复轮询。
- **纯本地隐私设计**
  不抓取网页、不读取浏览器 Cookie、不在本程序内保存明文 OAuth 令牌（凭据完全由官方 `agy` 在 Windows 凭据管理器中维护）；本地告警去重仅存储账号邮箱的 SHA-256 哈希。

---

## 快速开始

### 环境要求

1. **Windows 10 / 11 (x64)**
2. **[.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)**（仅运行无需安装 SDK）
3. 已安装官方 **Antigravity CLI (`agy.exe`)**（默认自动查找 `%LocalAppData%\agy\bin\agy.exe`，其它安装路径可在「设置」页手动浏览选择）

### 直接运行

下载或运行仓库内置的单文件便携版 **[portable/AGQuotaMonitor.exe](portable/AGQuotaMonitor.exe)** 即可启动。

| 操作 / 快捷键               | 说明                                                             |
| --------------------------- | ---------------------------------------------------------------- |
| 双击 `AGQuotaMonitor.exe`   | 打开主面板并读取当前额度                                         |
| `AGQuotaMonitor.exe --tray` | 静默启动到系统托盘（开机自启默认使用此参数）                     |
| 最小化 / 点击窗口关闭按钮   | 隐藏窗口并收进系统托盘继续后台监测（托盘右键「退出」才彻底关闭） |
| `F5` / `Ctrl + R`           | 立即手动刷新额度                                                 |
| `Ctrl + 1` / `Ctrl + 2`     | 在「当前额度」与「设置」标签页之间切换                           |
| `Esc`                       | 将主面板收进系统托盘                                             |

---

## 功能指南

### 1. 任务栏小组件

在 **「设置 → 显示任务栏小组件」** 开启后，主任务栏将嵌入反重力图标与两行实时额度（点击小组件即可唤起主面板）：

- **锚点与偏移**：可选停靠于「右侧通知区旁」或「任务栏最左侧」；`X`（正值向右）、`Y`（正值向下）为物理像素偏移，均填 `0` 恢复默认锚点。
- **额度池选择**：在「任务栏显示的额度池」中勾选任意池，按勾选顺序分列展示上方 `5h`、下方 `1w` 剩余比例（池名最多两行、每行至多 8 个字符，超出自动省略；空间不足时折叠显示 `+N`）。未勾选任何池时，默认展示同一来源下两个周期各自的最低剩余百分比。

### 2. 登录过期与验证码重登

当 Refresh Token 确认过期时：

1. 桌面右下角会弹出系统通知提示登录失效（点击通知可直接定位到额度面板）。
2. 在面板顶部提示横幅点击 **「重新登录」** 拉起浏览器完成 Google 官方授权；若需在其它浏览器配置中打开，可点击 **「复制登录链接」**。
3. 登录完成后，复制网页显示的**验证代码**（或完整回调链接），粘贴至面板输入框并点击 **「提交验证码」**（或直接按 `Enter`），程序将自动完成令牌交换、刷新最新额度并恢复定时轮询。

### 3. 可选：接入官方 CLI 状态栏采样

开启后可获得按账号隔离的低额度系统提醒（`≤ 20%` 偏低、`≤ 5%` 紧急，恢复至 `25%` 以上重新武装），并在交互使用 CLI 的 **30 分钟内自动免除后台冷启动查询**。

1. 在官方 `agy` 的配置文件（`~/.gemini/antigravity-cli/settings.json`）中添加 `statusLine` 转发配置（请将路径替换为你的实际 `AGQuotaMonitor.exe` 位置；若已有自定义状态栏脚本请自行串联而非直接覆盖）：

   ```json
   {
     "statusLine": {
       "type": "command",
       "command": "\"Path\\to\\AGQuotaMonitor.exe\" --status-line"
     }
   }
   ```
2. 在 `AGQuotaMonitor` 的 **「设置 → 采样来源」** 中开启 **「接收官方 CLI 状态栏采样」**（也可点击右侧复制按钮一键生成上述命令）。

---

## 项目结构

```text
QuotaMonitor/
├── Core/                     # 核心领域逻辑与 CLI 适配层（无 UI 依赖）
│   ├── AgySource.cs          # 外网/代理预检、agy 进程调用、错误分类与无窗登录会话托管
│   ├── Quota.cs              # 额度模型、快照缓存合并、JSON 解析器与轮询/退避调度器
│   ├── QuotaPools.cs         # 任务栏额度池聚合与 5h/1w 周期提取
│   ├── QuotaPoolLabel.cs     # 字素感知的任务栏短标签折行与省略
│   └── MonitorState.cs       # SQLite 本地限流冷却持久化与低额度告警去重状态机
├── Desktop/                  # Windows WPF 桌面客户端
│   ├── MonitorWindow.xaml    # 主面板布局（额度总览、筛选栏、验证码登录横幅、设置页）
│   ├── MonitorWindow.xaml.cs # 视图逻辑、生命周期、电源/会话/网络事件与托盘交互
│   ├── TaskbarWidget.cs      # Win32 分层子窗口嵌入任务栏渲染与碰撞避让
│   ├── Colors.xaml           # 色彩系统定义
│   ├── Theme.xaml            # 原生控件模板与样式定义
│   └── Assets/               # SVG 矢量图标源与图标生成脚本 Build-Icons.ps1
├── Checks/                   # 确定性单元验证与实机联调套件
│   └── Program.cs            # 解析、账号隔离、限流退避、预检短路、状态栏免冷启等断言
└── portable/
    └── AGQuotaMonitor.exe    # Windows x64 单文件便携版产物
```

### 本地数据存储

运行配置与状态仅保存在当前用户目录 `%LocalAppData%\AntigravityQuotaMonitor\` 下：

- `settings.json`：CLI 路径、开关项及任务栏位置/额度池配置
- `history.db`：SQLite 限流冷却截止时间与按哈希账号区分的告警阶段记录
- `statusline.json`：状态栏桥接器原子写入的最新采样快照

---

## 本地编译与测试

需要安装 **.NET 10 SDK**：

```powershell
# 1. 运行全部单元断言验证（附加 -- --live 可额外通过本机 agy 执行一次实机读取校验）
dotnet run --project Checks/Checks.csproj

# 2. 开发模式直接启动桌面端
dotnet run --project Desktop/Desktop.csproj

# 3. 发布 Windows x64 单文件便携版至 portable 目录
dotnet publish Desktop/Desktop.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o portable
```

如需修改 `Desktop/Assets/*.svg` 图标，可在仓库根目录执行 `powershell.exe -NoProfile -Sta -File Desktop/Assets/Build-Icons.ps1` 重新生成 `.ico` 与页眉图标资源后再打包。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
