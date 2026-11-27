# OctoDesk 菜单与浮层视觉交互规范

本规范适用于 OctoDesk 全项目所有**右键菜单（`ContextMenu`）**、**工具栏下拉菜单（`Flyout`）**及**子菜单**，macOS 与 Windows 双平台强制统一执行。

---

## 1. 统一设计 Token（强制）

所有菜单必须引用 `src/OctoDesk.App/Themes/OctoDeskTheme.axaml` 中定义的语义资源，禁止在各模块视图中硬编码色值：

| 用途 | Token 资源名 | 说明 |
|---|---|---|
| 菜单容器背景 | `ContextMenuBgBrush` | 浅色 `#FFFFFF` / 深色 `#242A35`，严格对齐 `docs/OctoDesk-主题配色规范.md` 的 `Surface` |
| 菜单容器边框 | `ContextMenuBorderBrush` | 浅色 `#D8DFE8` / 深色 `#414B5B`（`Border`），`1px` 细腻柔边，禁止叠加双层边框 |
| 菜单分隔线 | `ContextMenuSeparatorBrush` | `1px` 水平分隔线，左右留白 `8px` |
| **菜单项悬停/选中高亮背景** | **`MenuHoverBgBrush`** | **全应用唯一菜单高亮底色（`Selection`：浅色 `#EDF4FF` / 深色 `#203755`），右键菜单与下拉菜单必须 100% 统一** |
| **菜单项悬停/选中文字色** | **`MenuHoverFgBrush`** | **全应用唯一菜单高亮前景色（`SelectionText`：浅色 `#1D4ED8` / 深色 `#83B0FF`），确保清晰对比度** |

---

## 2. 容器与尺寸规范

- **禁止外框阴影**：Avalonia Popup 容器上的 `BoxShadow` 在跨平台下易产生矩形裁切灰边，所有弹出菜单（`ContextMenu`、`Flyout`、子菜单）**统一不加 `BoxShadow`**，依靠清晰的 `1px` 边框与背景对比实现层次感。
- **纯净单层外壳**：`FlyoutPresenter` 使用零边框、零内边距纯净模板，仅由内部统一圆角容器绘制边框，严禁出现双层边框。
- **紧凑尺寸**：
  - 外框圆角：`8px`，内边距：`3px`，最小宽度：`124px`～`132px`。
  - 菜单项圆角：`5px`，内边距：`8,4`，字号：`11.5px`，行间距：`0.5px`。
  - 分隔线：高 `1px`，外边距 `6,2.5`。

---

## 3. 控件样式复用规范

- **右键菜单**：直接使用标准 `ContextMenu` + `MenuItem` + `Separator`，自动命中 `OctoDeskStyles.axaml` 中的全局样式。
- **下拉浮层菜单**：菜单项按钮**必须**使用 `Classes="menu-item"`，禁止混用侧边栏样式 `Classes="sidebar-nav"` 或其他按钮样式，以保证悬停背景色、前景色、字号与圆角与右键菜单完全一致。
- **图标与快捷键**：
  - 左侧图标统一来自 `src/OctoDesk.App/Themes/OctoDeskIcons.axaml`（尺寸 `14×14`）。
  - 右侧快捷键使用等宽字体（`10.5px`、`MutedBrush`），必须按平台动态显示（macOS 使用 `⌘`，Windows 使用 `Ctrl+`）。
