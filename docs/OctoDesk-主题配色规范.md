# OctoDesk 主题配色规范

版本：v1.0 · 适配 C# / .NET 10 / Avalonia / AXAML

## 1. 设计目标

采用专业蓝 `#3478F6` 作为品牌主色，替换此前的蓝紫色 `#6754D9`。整体保持原生桌面工具的克制、清晰和专业感，支持浅色、深色及跟随系统主题。避免大面积蓝色背景、过度渐变和装饰性阴影。

## 2. 统一颜色 Token

| Token | 浅色主题 | 深色主题 | 用途 |
|---|---|---|---|
| Brand | #3478F6 | #3478F6 | 品牌标识 |
| Accent | #3478F6 | #83B0FF | 强调文字、图标、焦点 |
| PrimaryButton | #2563EB | #2563EB | 白字主按钮 |
| PrimaryHover | #1D4ED8 | #1D4ED8 | 主按钮悬停 |
| PrimaryPressed | #1E40AF | #1E40AF | 主按钮按下 |
| OnPrimary | #FFFFFF | #FFFFFF | 主按钮文字 |
| Selection | #EDF4FF | #203755 | 文件、列表、Tab 选中背景 |
| SelectionText | #1D4ED8 | #83B0FF | 选中项文字 |
| Desktop | #E4E9F0 | #171B24 | 虚拟桌面 |
| Surface | #FFFFFF | #242A35 | 窗口、面板 |
| SurfaceSecondary | #F3F5F8 | #2C3340 | 工具栏、输入框 |
| Dock | #FFFFFF | #303744 | Dock 背景 |
| Border | #D8DFE8 | #414B5B | 分隔线、边框 |
| Text | #172334 | #E8EDF5 | 正文 |
| TextMuted | #526174 | #A7B5C6 | 辅助文字 |
| Hover | #E9EEF5 | #343C49 | 普通控件悬停 |
| Success | #22A06B | #67D6A2 | 成功、连接状态图标 |
| Warning | #D97706 | #F2BE6B | 警告图标 |
| Danger | #DC2626 | #FF8995 | 错误、危险操作 |
| SuccessText | #16734B | #67D6A2 | 成功文字 |
| WarningText | #925600 | #F2BE6B | 警告文字 |
| DangerText | #B42332 | #FF8995 | 错误文字 |

品牌蓝用于标识和非文字强调；普通字号白字按钮使用更深的 #2563EB，以达到更好的文字对比度。浅色主题蓝色正文链接使用 #1D4ED8。状态色不得仅依靠颜色表达含义。

## 3. 界面应用规则

- 桌面、标题栏、窗口、文件列表采用中性色。视觉比例参考 70% 中性背景、20% 辅助色、10% 强调色，不作为硬性面积指标。
- 活动服务器 Tab 使用浅蓝选中背景、强调文字及底部指示线；非活动 Tab 保持中性。连接状态使用独立状态色和文字。
- 文件管理器：选中行使用 Selection；悬停使用 Hover；键盘焦点使用 Accent 描边；拖放目标使用 Selection 背景和 Accent 虚线边框。
- 主操作按钮使用 PrimaryButton，次要按钮采用中性背景或描边；删除等危险操作使用独立危险样式。
- Dock 使用中性背景，运行指示器采用 Accent；应用图标可有独立语义色，不强制全部染蓝。
- 自定义窗口、标题栏、菜单、文件选择器、对话框、通知及弹层统一引用主题资源，不使用系统默认业务窗口样式。
- 文件传输进度使用 Accent；失败、暂停、完成分别提供明确文字及图标。
- 监控图表 CPU 使用蓝色、内存紫色、网络青色、磁盘橙色；曲线同时使用标签、图例，避免仅靠颜色区分。
- 终端 ANSI 调色板独立于应用品牌色，主题切换不得破坏终端内容或 ANSI 颜色语义。

## 4. Avalonia 实现规范

建议使用集中式 ThemeDictionary 和 DynamicResource，不在业务 AXAML 或 ViewModel 中散落硬编码色值。以下为资源定义示例（非完整主题文件）：

```xml
<ResourceDictionary xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <ResourceDictionary.ThemeDictionaries>
    <ResourceDictionary x:Key="Light">
      <SolidColorBrush x:Key="AccentBrush">#3478F6</SolidColorBrush>
      <SolidColorBrush x:Key="PrimaryButtonBrush">#2563EB</SolidColorBrush>
      <SolidColorBrush x:Key="SurfaceBrush">#FFFFFF</SolidColorBrush>
      <SolidColorBrush x:Key="SelectionBrush">#EDF4FF</SolidColorBrush>
      <SolidColorBrush x:Key="TextBrush">#172334</SolidColorBrush>
    </ResourceDictionary>
    <ResourceDictionary x:Key="Dark">
      <SolidColorBrush x:Key="AccentBrush">#83B0FF</SolidColorBrush>
      <SolidColorBrush x:Key="PrimaryButtonBrush">#2563EB</SolidColorBrush>
      <SolidColorBrush x:Key="SurfaceBrush">#242A35</SolidColorBrush>
      <SolidColorBrush x:Key="SelectionBrush">#203755</SolidColorBrush>
      <SolidColorBrush x:Key="TextBrush">#E8EDF5</SolidColorBrush>
    </ResourceDictionary>
  </ResourceDictionary.ThemeDictionaries>
</ResourceDictionary>
```

控件通过 `{DynamicResource SurfaceBrush}` 等方式引用资源。实际项目需补齐全部 Token，并覆盖 Avalonia 控件的默认状态样式。

主题服务统一管理 Light、Dark、System 三种模式，支持即时切换，持久化用户偏好。可选支持用户自定义 Accent Color，派生选中、悬停、焦点及可读文字颜色，并验证对比度。自定义绘制控件和图表需订阅主题变化并重新绘制，不重建 SSH 会话、终端或编辑器状态。

## 5. 验收标准

- macOS 与 Windows 的应用内部配色一致；所有顶层窗口及虚拟窗口同步更新主题。
- 普通正文及按钮文字对比度目标 WCAG AA 4.5:1，大字及必要非文字控件目标 3:1；实际组合必须测试。
- 检查正常、悬停、按下、选中、禁用、焦点、错误及拖放状态。
- 浅深主题下文件列表、Tab、Dock、菜单、弹窗、监控图表和终端均清晰可读。
- 主题切换无需重启，不中断传输、SSH 会话及未保存编辑。
- 清理旧品牌蓝紫色资源及硬编码引用；语义性紫色（如内存图表）可保留。

## 6. Codex 实施指令

以本文件作为 OctoDesk v2.1 UI 方案的配色补充规范，颜色冲突时以本文件为准，其他架构与业务约束不变。统一更新主题资源、基础控件及自定义窗口样式，禁止引入 HTML 或 WebView。提交浅色、深色实际运行截图及对比度检查结果。本文为设计规范，尚未进行实际应用渲染或跨平台验收。
