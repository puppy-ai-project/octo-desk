# OctoDesk（章鱼桌面）

> **Your servers. One desktop.**

OctoDesk 是一款本地渲染的跨平台 Linux 虚拟管理桌面，基于 **C# + .NET 10 LTS + Avalonia + AXAML + Skia + SSH.NET** 构建。连接 SSH 后，无需在服务器安装 Agent、桌面环境或开放额外端口，即可像使用一台本地电脑一样管理多台远端服务器。

---

## 1. 核心特性与技术栈

- **运行时与 UI**：C#、.NET 10 LTS、Avalonia + AXAML + Skia（MVVM：`CommunityToolkit.Mvvm` + `Microsoft.Extensions.DependencyInjection`）。
- **自定义桌面外壳**：无系统默认装饰的自定义无边框窗口（`CustomWindow`）、浏览器式多服务器 Tab、macOS 风格虚拟窗口（拖动、八方向缩放、最大化/还原、最小化至 Dock）、全局统一图标库（`OctoDeskIcons.axaml`）与控件样式库（`OctoDeskStyles.axaml`）。
- **真实 SSH / SFTP 引擎**：基于 `SSH.NET`，`SshClient` 与 `SftpClient` 独立连接、主机 SHA-256 指纹首次确认与变更阻断、独立 `/proc` + `df` 资源采样、真实 SFTP 目录浏览与 `systemctl` 服务管理。
- **本地存储与凭据安全**：
  - 主机配置与受信任主机指纹（`host_keys`）保存在本地 SQLite（`OctoDesk/octodesk.db`）。
  - 密码与私钥口令仅存入系统凭据库（macOS Keychain / Windows Credential Manager），SQLite 仅保存凭据引用（`credential_ref`），绝不明文落盘。
  - 支持将本地服务器列表一键导出为 JSON（强制排除任何密码或口令，带 `credentialsExcluded: true` 标记）。

---

## 2. 远端服务器 `~/.octoDeskSSH/` 统一目录规范

为保证每台服务器的个性化设置可跨设备/重启保留，同时不污染服务器系统目录，**所有与远程服务器相关的用户配置、界面偏好及缓存数据，统一存放在该服务器当前登录用户主目录下的 `~/.octoDeskSSH/` 目录中**，并在该目录内按具体功能进行划分：

```text
~/.octoDeskSSH/
├── setting.json            # 全局/工作区通用设置（已实现）
├── cache/                  # 远端轻量缓存目录（按功能子目录隔离，规划中）
│   ├── capabilities.json   # 发行版与系统工具能力探测缓存
│   └── bookmarks.json      # 常用目录收藏与快捷路径
└── modules/                # 各业务模块独立配置目录（按具体功能区分，规划中）
    ├── files/              # 文件管理器设置（列宽、排序、视图偏好等）
    ├── editor/             # 编辑器设置（缩进、换行、字体大小等）
    ├── monitor/            # 系统监控设置（采样间隔、关注指标等）
    ├── services/           # 服务管理器筛选与常用服务
    └── logs/               # 日志查看器常用来源与过滤规则
```

### 当前已实现的 `setting.json` 说明

路径：`~/.octoDeskSSH/setting.json`

```json
{
  "schemaVersion": "1.0",
  "fileManagerViewMode": "list",
  "showHiddenFiles": true,
  "updatedAt": "2026-11-27T08:05:00Z"
}
```

- **自动读取**：每次成功连接到某台服务器后，自动通过 SFTP 读取该服务器对应的 `~/.octoDeskSSH/setting.json` 并恢复该主机的列表/网格样式及是否显示隐藏文件设置；若文件不存在或损坏，则安全回退默认值。
- **自动保存**：用户在文件管理器切换列表/网格视图或切换隐藏文件显示状态时，后台异步写入该服务器的 `~/.octoDeskSSH/setting.json`（先上传临时文件再替换，避免写入中断损坏原配置）。
- **安全约束**：`~/.octoDeskSSH/` 仅用于存放非敏感的界面偏好与轻量缓存，**严禁**写入密码、私钥、凭据或敏感业务数据；读取文件大小受限于 64 KB 上限。

---

## 3. 项目结构

```text
OctoDesk.sln
├── src/
│   ├── OctoDesk.Core/            # 领域模型、DTO、接口契约（不依赖 UI 或 SSH.NET）
│   ├── OctoDesk.Application/     # 服务器管理、导出、虚拟窗口协调器等应用服务
│   ├── OctoDesk.Infrastructure/  # SSH.NET 会话引擎、SQLite 仓储、系统凭据库适配
│   ├── OctoDesk.Desktop/         # 自定义无边框窗口、桌面与工作区 ViewModel、动效 Token
│   ├── OctoDesk.Modules/         # 文件管理器、活动监视器、服务管理等业务模块视图
│   ├── OctoDesk.Terminal/        # 原生终端模块（M2 接入 VT/ANSI 与 PTY）
│   └── OctoDesk.App/             # 启动入口、DI 组合根、统一主题/图标/样式库与主窗口
├── tests/
│   └── OctoDesk.UnitTests/       # xUnit 单元测试
└── docs/                         # 技术方案与 UI 设计方案（v2.1）
```

---

## 4. 构建、测试与运行

```sh
# 还原依赖
dotnet restore OctoDesk.sln

# 构建（Release）
dotnet build OctoDesk.sln --no-restore -c Release

# 运行单元测试
dotnet test OctoDesk.sln --no-build -c Release

# 启动桌面应用
dotnet run --project src/OctoDesk.App/OctoDesk.App.csproj -c Release --no-build
```
