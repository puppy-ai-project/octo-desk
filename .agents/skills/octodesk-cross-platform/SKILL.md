---
name: octodesk-cross-platform
description: OctoDesk 双平台（macOS 与 Windows）同步实现强制规范。凡涉及操作系统原生能力、窗口、拖拽、路径、凭据、文件系统联动、快捷键或平台适配的功能开发与修改，必须阅读并严格遵守本规范。
---

# OctoDesk 双平台同步实现规范（macOS + Windows）

## 1. 强制原则

OctoDesk 是面向 **macOS（Intel / Apple Silicon）** 与 **Windows（x64）** 的跨平台桌面应用。在实现任何功能时，**MUST 同时完整实现 macOS 与 Windows 双平台支持**，禁止只实现当前开发机所在平台而将另一平台留空、跳过或仅做敷衍降级。

## 2. 适用范围

以下场景（包括但不限于）必须同时提供 macOS 与 Windows 的原生或对等实现：

- **文件拖拽与系统文件管理器联动**：宿主机拖入服务器、服务器拖出到宿主机任意目录（macOS 使用 `NSFilePromiseProvider` + `NSDraggingSession`；Windows 使用 OLE `DoDragDrop` + `IDataObject` + `IDragSourceHelper`）、完成后「打开目录并高亮选中」（macOS `open -R`；Windows `explorer.exe /select,...`）。
- **自定义无边框窗口与交互**：标题栏拖动、八方向自由缩放、最大化/还原/最小化、DPI 缩放与多显示器适配。
- **凭据与安全存储**：macOS Keychain 与 Windows Credential Manager 同步实现，禁止任一平台静默降级明文。
- **路径、换行与本地文件系统**：本地路径拼接统一使用 `Path.Combine`，远端 Linux 路径统一使用 `/` 规范化，正确处理两平台大小写敏感差异与非法文件名字符。
- **终端与快捷键**：兼容 macOS (`Cmd`) 与 Windows (`Ctrl`) 习惯，处理高 DPI 与中文 IME 输入。

## 3. 架构与编码要求

- **统一抽象 + 平台适配器**：业务层、ViewModel 和通用视图（`OctoDesk.Desktop` / `OctoDesk.Modules`）只调用统一的跨平台分发入口（如 `NativeFileDragService`、`ICredentialStore`），不得在业务代码中散落平台分支。
- **零单平台编译阻断**：双平台适配器代码必须在任意一台开发机（macOS 或 Windows）上均能无条件通过 `dotnet build` 与 `dotnet test`，通过 `OperatingSystem.IsMacOS()` / `OperatingSystem.IsWindows()` 在运行时分发，避免因 `#if` 条件编译导致另一平台代码长期失修。
- **共享视觉资产**：双平台拖拽预览图、图标、主题色必须复用统一资源（如 `OctoDeskIcons.axaml`、`OctoDeskTheme.axaml`），保持双平台体验一致。

## 4. 验证与诚实汇报

- 在单一操作系统开发机（例如 macOS）上完成双平台实现后：
  - MUST 确保全部项目（含双平台适配器）编译零错误、单元测试全部通过；
  - MUST 为平台无关核心逻辑（如重名解析、路径拼接、状态流转、数据结构构造）编写自动化单元测试；
  - MUST 在交付说明中如实标注：哪些平台已在本机实机验证，哪些平台已完成完整实现与编译/单测、尚待目标系统实机验收，严禁将未实机运行过的平台宣称为已实机验证。
