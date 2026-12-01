# OctoDesk（章鱼桌面）

**Your servers. One desktop.**

OctoDesk 是一款面向 Linux 服务器的桌面管理工具。它把多台服务器的连接、文件和常用管理操作放进同一个熟悉的桌面界面，让日常运维可以在图形操作和终端命令之间自然切换。

管理多台服务器时，经常需要在 SSH 终端、文件传输工具和监控页面之间反复切换。OctoDesk 希望把这些工作集中到每台服务器各自的工作区中，让连接状态、文件和管理窗口保持清晰。应用在本地渲染界面，通过 SSH 和 SFTP 访问服务器，服务器无需安装 Agent 或开放额外端口。

> 项目仍在开发中，当前暂只支持 **macOS**，Windows 支持计划在后续提供。

## 界面预览

### 服务器桌面

![OctoDesk 服务器桌面](docs/images/desktop.png)

### 服务器管理

![服务器管理](docs/images/servers.png)

### 添加服务器

![添加服务器](docs/images/add-server.png)

### 文件管理器

![文件管理器](docs/images/files.png)

## 功能

- **服务器管理**：添加、编辑、分组、收藏和搜索服务器，支持密码或私钥认证、连接测试，以及服务器配置导入和导出。
- **多服务器工作区**：在标签页中切换服务器，每个工作区提供独立的桌面和应用窗口。窗口支持拖动、缩放、最小化和最大化。
- **文件管理**：通过 SFTP 浏览远程目录，支持列表和图标视图、隐藏文件、文件与目录的创建、重命名、删除、复制、剪切、粘贴、压缩与解压。
- **文件传输**：在不同服务器工作区之间复制粘贴文件，也可以将本地文件直接拖入服务器的文件管理器上传。上传、下载和跨服务器传输的进度与状态可在任务中心查看。
- **图片查看**：查看 JPEG、PNG、BMP、WebP、GIF 首帧和 HEIC/HEIF 图片，支持缩放、平移、旋转和同目录切换。
- **文件查看与外部编辑**：查看文本和日志、跟随日志更新，并可使用本机外部编辑器编辑远程文件。
- **终端**：连接服务器终端，执行远程 shell 命令。
- **活动监视与服务管理**：查看服务器资源和进程信息，管理支持 systemd 的服务器上的服务。
- **个性化设置**：支持浅色与深色主题、桌面壁纸、文件显示设置和偏好设置导入导出。

## 连接与数据

OctoDesk 使用 SSH 主机指纹确认服务器身份，首次连接时需要核验指纹，已保存的指纹发生变化时会阻止连接。服务器配置与受信任的主机指纹保存在本地 SQLite；选择保存密码或私钥口令时，凭据存放在 macOS Keychain。服务器配置导出不包含密码或私钥口令。

文件管理器的部分界面偏好可保存在远程用户目录的 `~/.octoDeskSSH/setting.json` 中。远程操作依赖服务器已有的 SSH/SFTP 服务和对应系统能力。

## 从源码运行

需要 macOS、.NET 10 SDK，以及可连接的 Linux SSH 服务器。项目使用 `global.json` 指定 SDK 配置。

```sh
git clone https://github.com/puppy-ai-project/octo-desk.git
cd octo-desk

dotnet restore OctoDesk.sln
dotnet build OctoDesk.sln --no-restore
dotnet run --project src/OctoDesk.App/OctoDesk.App.csproj --no-build
```

默认的 Debug 构建会为随应用分发的默认应用包生成临时开发签名密钥。Release 构建需要通过 `OCTODESK_APP_SIGNING_KEY` 指定发布者的 P-256 PEM 私钥。

## 项目结构

```text
src/
  OctoDesk.Core/                      领域模型与接口
  OctoDesk.Application/               应用服务和工作区协调
  OctoDesk.Infrastructure/            SSH/SFTP、SQLite 和系统凭据
  OctoDesk.Desktop/                   桌面窗口和视图模型
  OctoDesk.Modules/                   文件管理、监控等界面模块
  OctoDesk.Terminal/                  终端模块
  OctoDesk.Applications.Abstractions/ 应用 SDK 契约
  OctoDesk.Applications.Runtime/      应用运行时
  OctoDesk.PackageManager/            应用包管理
  OctoDesk.App/                       应用入口与主题
apps/                                 图片及文件查看应用
tools/                                应用打包工具
tests/                                自动化测试
docs/                                 技术与设计文档
```

## 许可证

本项目采用 [GNU General Public License v3.0](LICENSE)。
