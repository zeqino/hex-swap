---
name: 海克斯秒换
description: 在 Windows 小窗中查看候补英雄、交换英雄和设置自动接受。
colors:
  mint: "#66EAD4"
  gold: "#F2C88C"
  gold-subtle: "#99F2C88C"
  danger: "#F28B82"
  danger-hover: "#3B2329"
  danger-border: "#6E3A3E"
  field: "#101821"
  summary: "#16232F"
  history: "#121D28"
  overlay: "#142330"
  divider: "#2B3B49"
  outer-edge: "#304252"
  ink: "#EDF5FB"
  dim: "#A1B5C7"
  white: "#FFFFFF"
  hover: "#2B4051"
  pressed: "#395668"
  title-hover: "#243849"
  title-pressed: "#314B60"
  pill-bg: "#182735"
  pill-hover: "#233748"
  delay-off-dot: "#556B7F"
  preset-active-bg: "#19363B"
  log-focus: "#1E3040"
  ring-idle: "#6E879C"
  launch-hover: "#91F4E3"
  launch-pressed: "#44CAB5"
  primary-border: "#8AF3E1"
  primary-disabled-bg: "#1C2B38"
  primary-disabled-border: "#314658"
  primary-disabled-fg: "#839BB0"
  track: "#60778C"
  control-edge: "#70899E"
  thumb: "#10332E"
typography:
  title:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "20px"
    fontWeight: 700
  title-long:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "16px"
    fontWeight: 700
  window:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "15px"
    fontWeight: 700
  section:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "14px"
    fontWeight: 700
  body:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "13px"
    fontWeight: 400
  label:
    fontFamily: "Microsoft YaHei UI"
    fontSize: "12px"
    fontWeight: 400
rounded:
  button: "5px"
  primary-button: "6px"
  portrait: "7px"
  switch: "9px"
spacing:
  tight: "4px"
  caption: "6px"
  inset: "20px"
components:
  window-button:
    width: "34px"
    height: "32px"
    visualPill: "30px x 28px"
    rounded: "6px"
    textColor: "{colors.dim}"
  button-hover:
    backgroundColor: "{colors.hover}"
    textColor: "{colors.white}"
  button-pressed:
    backgroundColor: "{colors.pressed}"
  secondary-pill:
    height: "24px"
    rounded: "{rounded.button}"
    backgroundColor: "{colors.pill-bg}"
    borderColor: "#3B5164"
    textColor: "{colors.ink}"
    typography: "{typography.label}"
  switch:
    width: "34px"
    height: "18px"
    rounded: "{rounded.switch}"
    backgroundColor: "{colors.track}"
  switch-on:
    backgroundColor: "{colors.mint}"
  delay-input:
    width: "46px"
    height: "24px"
    backgroundColor: "{colors.summary}"
    textColor: "{colors.ink}"
    typography: "{typography.label}"
  connection:
    typography: "{typography.label}"
    textColor: "{colors.mint}"
  bench-portrait:
    size: "64px"
    rounded: "{rounded.portrait}"
  log-row:
    height: "26px"
    typography: "{typography.label}"
    textColor: "{colors.mint}"
  log-row-error:
    textColor: "{colors.danger}"
---

# Design System: 海克斯秒换

## Overview

**Creative North Star: "五列候补席"**

深色小窗贴近游戏画面，玩家凭头像定位英雄，再用中文名称确认。当前英雄与候补使用不同的轮廓，扫一眼就能区分。

连接状态、操作提示和最新结果各有固定位置。更换英雄时，反馈留在原处；更新提示与全局维护入口绝不挤压五列候补席视口。

**Key Characteristics:**
- 圆形当前头像与五列方形候补头像
- 三层克制语义色：薄荷绿标记激活/连接/已预约，琥珀金标记心愿/提醒/关注，珊瑚红专用于错误与危险操作
- 中文短标签、等宽倒计时数字与按时间倒序排列的记录

## Colors

- **薄荷绿 `#66EAD4`（Mint）**：已连接状态、启用开关、交换箭头、候补数量、普通操作记录、下载进度，以及**当前已预约**候补卡片的 `2px` 描边、`已预约` 胶囊标识与英雄名。
- **琥珀金 `#F2C88C`（Gold）**：当前英雄圆环、连接中/轮询降级提示、对局中自动取消置顶的图钉态、换人间隔与心愿暂停提醒、发现新版本徽章，以及**仅心愿高亮**卡片的右上角 `#1/#2` 顺位角标与克制 `1px` 淡金边框（`#99F2C88C`）。
- **珊瑚红 `#F28B82`（Danger）**：错误日志、更新与 SHA-256 校验失败、WeGame 启动失败、自动返回房间失败，以及心愿单 `删除` 悬停态与 `清空` 二次确认态（在 `#101821` / `#142330` 上均达 WCAG AAA）。
- **中性色阶**：蓝黑底（`#101821`）、深海蓝摘要与面板底（`#16232F`）、夜蓝记录底（`#121D28`）、浮层卡片底（`#142330`）、霜白正文（`#EDF5FB`）、雾蓝次级文案（`#A1B5C7`）、纯白候补名称（`#FFFFFF`）、高对比日志聚焦底（`#1E3040`）、未选人头像环（`#6E879C`，对比度 `4.24:1`）。

**The Status Rule.** 连接圆点与状态文字同色，开关位置随颜色一起改变；候补席「心愿高亮」与「当前已预约」采用颜色 + 形状/文字双维区分，不单靠颜色传递状态。

## Typography

统一使用 Microsoft YaHei UI，中文正文与按钮最小字号收敛至 `12px`；仅英文单位 `ms`、紧凑角标（`#1`、`已预约`、`3秒`）及 `Consolas` 时间戳/`ID` 允许 `10–11px`。当前英雄名超过六个字符时由 `20` 缩至 `16`，允许换行。候补名称在 `78` 宽度内居中，过长以省略号收尾，悬停显示完整名称和称号。所有动态倒计时、候补数量、延迟输入框和更新百分比均启用等宽数字排版（`Tabular`），避免刷新微抖。

## Layout

尺寸按 WPF 设备无关单位记录，令牌中的 px 对应同数值的 DIP。常规窗口为 `466 × 528`，标题栏、当前英雄与主动作摘要区、操作记录区高度分别为 `46`、`100`、`103`；窗口高度低于 `470` 时收至 `40`、`84`、`93`，进一步扩大候补席视口（常规满 10 英雄零滚动且留白舒朗，紧凑 `390 × 378` 视口达 `103px`）。

从标题栏、摘要区、候补席到底部操作记录统一左对齐基线（常规 `20px`，宽度 `< 430` 时统一 `12px`）。候补席独占主视口，满 10 英雄时常规模式 `ScrollableHeight == 0`，紧凑模式完整可见首行头像与名称。工作区低于 `390 × 378` 时才等比缩小。子窗口（`WishlistWindow`、`HelpWindow`）复用 `WindowPlacement.ResolveChild` 接入多屏、`PerMonitorV2` 高 DPI 工作区夹紧与主窗高度约束：常规 `466 × 528` 主窗下默认居中显示为 `428 × 460` / `446 × 460`（上下留 `34px` 柔和边距），紧凑 `390 × 378` 主窗下自动收缩至 `374 × 362`（四边留 `8px` 边距，绝不顶出主窗），并同步收紧内部间距与搜索折叠高度以保证滚动流畅无裁切。

## Elevation & Depth

蓝黑底上用深海蓝衬托当前英雄和设置，夜蓝承载操作记录，水平分隔线宽 `1`。浮层元素（更新操作卡片、顶部 `更多设置` 浮层、候补席就地迷你延迟浮层）通过 `1px` 清晰边框与柔和阴影脱离底层平面，绝不挤压候补席网格。

## Shapes

英雄头像来自 Riot Data Dragon 16.24.1（`ui/icons`）。当前英雄使用直径 `64` 的圆环，头像内缩 `4`。候补头像使用 `64 × 64` 小圆角正方形（圆角 `7`）。标题栏图标用 `1.5` 宽的线条绘制。

## Components

- **悬浮候补席** 完整模式标题栏提供悬浮入口。独立深色圆角窗（圆角 `12`、内边距 `8`）使用一套单轴布局，默认横排，双击六点手柄或点击方向按钮切换竖排。头像默认 `44`、间距 `6`；心愿金边与顺位、冷却遮罩与秒数、已预约薄荷绿底条可共存。停留 `300ms` 显示名称和操作。两种方向分别记忆位置，长列表先缩小再单轴滚动，切换不改变候补顺序与预约。
- **标题栏与更多设置（`⚙` 浮层）** 标题栏图标按钮（`⚙`、`📌`、`—`、`×`）及子窗关闭按钮统一采用 `TitleBarAction` / `TitleBarCloseAction`：外层保留 `34 × 32`（窄/紧凑窗 `32 × 30`）舒适点击区，内层可视化底框内缩 `2px` 居中呈现为精致的 `30 × 28`（紧凑 `28 × 26`）、`CornerRadius="6"`，在 `46px` / `40px` 标题栏中上下留出 `9px` / `7px` 呼吸空间并自然形成 `4px` 按钮间距；常规按钮悬停用柔和暗青底（`#243849`），关闭按钮（`×`）悬停采用克制珊瑚红底/边/字（`#3B2329` / `#6E3A3E` / `#F28B82`），按下提供 `1px` 轻微沉降反馈。显式关闭系统虚线焦点框（`FocusVisualStyle="{x:Null}"`），仅在键盘导航模态（`:focus-visible`）下显示清晰工整的薄荷绿焦点环；点击最小化还原后绝不残留任何高亮外框或底色。图钉左侧设 `⚙` 更多设置按钮，以克制分组标签与细分隔线分为两组：**自动化**（「自动接受对局」「自动返回房间」「随游戏自动退出」）与**应用**（「启动检查更新」「检查更新」「使用说明（F1）」与底部当前版本号）。浮层在常规 `466 × 528` 与紧凑 `390 × 378` 下均完全落于窗内、零裁切且带安全 `MaxHeight` 滚动兜底。发现新版时，设置按钮左侧显示轻量胶囊徽章（`↑ vX.Y.Z` / 窄窗 `↑ 新版`）。
- **更新浮层卡片** 悬浮覆盖在底部 `HistoryRow` 之上，永不压缩 `BenchRow`。选人阶段或紧凑模式下自动检查仅静默亮起标题栏徽章；点击徽章或手动检查展开卡片，展示包体大小（如 `4.9 MB`）、下载进度与可中断下载的「取消」按钮；校验或更新失败时以珊瑚红呈现完整原因，按钮精简为「重试」「手动下载」与「×」；手动检查「已是最新版」约 4.5 秒后自动收起。
- **启动英雄联盟** 等待游戏启动时居中显示 `MinWidth 156 × 34`、`6px` 圆角的薄荷绿主按钮（复用 `PrimaryAction`）。启动失败或超时后在按钮上方以珊瑚红标明原因并给出下一步。
- **顶部摘要区：单主动作与静默状态回显** 顶部右侧移除低频开关与竖分隔线，仅保留唯一主动作「创建海克斯房」（`PrimaryAction`：常规 `34px` 高 / `16px` 左右内边距 / `MinWidth 118`、紧凑 `30px` 高 / `12px` 左右内边距 / `MinWidth 102`、`6px` 圆角、细亮边 `#8AF3E1`、无位移动画外描边焦点环、克制低对比禁用态 `#1C2B38`/`#314658`/`#839BB0` 及建房中「创建中…」加载态，与当前英雄和队列并列居中对齐）。其下方整行通栏设低噪音可点击状态回显（兼容 3 项自动化全部组合，如 `已开：自动接受 · 自动回房 · 随游戏退出`，前置 `5px` 薄荷绿微点，目标高 `24px`，在常规 `466 × 528` 与紧凑 `390 × 378` 下均完整展示无截断且与「创建海克斯房」互不挤压；全部关闭时自动隐藏零噪音），点击可直接打开 `⚙` 设置浮层；赛后 3 秒自动回房倒计时或重试等待期间，空状态区同步呈现快捷「关闭自动回房」按钮以便一键取消；进入「随游戏自动退出」宽限倒计时期间，主界面与操作记录给出温和倒计时提示并可随时在 `⚙` 中关闭取消。
- **心愿单入口（`WishlistBtn`）** 采用次级胶囊按钮形态（`#182735` 底、`1px` 边框、高 `24`、前置矢量星标），无心愿时霜白提示可点，有心愿时依自动预约状态呈现琥珀金或薄荷绿描边与文字。
- **延迟换人胶囊与就地迷你浮层（`DelayBtn` / `DelayPopoverLayer`）** 候补席标题栏右侧由原先常驻的开关+双输入框收敛为单枚克制的次级胶囊按钮（复用 `SecondaryPill`，高 `24px`，展开时切换薄荷绿边框/字色与旋转箭头）：开启延迟时显示薄荷绿圆点（`#66EAD4`）+ 等宽数字区间/单值（`延迟 120–200ms` / `延迟 150ms`），关闭延迟时显示弱化圆点（`#556B7F`）+ `即时换人`。点击胶囊在正下方展开就地迷你浮层（`278px` / 窄窗 `276px`，覆盖在候补席之上绝不挤压行高，常规 `466 × 528` 与紧凑 `390 × 378` 下均完全落于窗内零裁切），内含「启用延迟换人」开关、`附加延迟 [min] ~ [max] ms`（宽度 `46px`，保留 ASCII 校验、粘贴规范化与自动区间规范化）、三枚等宽快捷预设按钮（`0ms` / `20–60` / `120–200`，高 `24px`，命中当前设置时呈现薄荷绿文字、边框与 `#19363B` 柔和高亮底）及底部 `12px` 雾蓝生效说明。点击透明遮罩、再点胶囊或按 `Esc` 干净关闭（关闭前自动提交合法修改，输入框存在未提交文本时首次 `Esc` 先撤销编辑），并与 `⚙` 设置浮层、心愿单/帮助子窗严格互斥。
- **候补席双维状态编码** 五列等宽，每个按钮高 `93`。
  - 仅心愿高亮：右上角金色 `#1/#2` 顺位角标 + 克制 `1px` 淡金边框（`#99F2C88C`）+ 纯白英雄名；
  - 当前已预约（含手动与心愿自动）：薄荷绿 `2px` 边框 + 左下角薄荷绿 `已预约` 迷你胶囊 + 薄荷绿英雄名（与心愿 `#1` 角标、右下角冷却 `3秒` 徽章共存无遮挡）。
- **心愿单管理子窗（`WishlistWindow`）** 打开自动聚焦搜索框，外框具备悬停雾蓝/聚焦薄荷绿焦点环；空搜索态默认折叠搜索列表（提供「浏览」按钮按需展开），把垂直空间留给 `优先级排序`；展开时按整行倍数（3 行 `120px`）呈现并加 `1px` 分隔线。搜索行以 `Grid (Auto / * / Auto)` 保证长称号省略且 `ID 888` 不被裁切（不再与 `#1` 顺位撞车）。排序与搜索按钮高 `≥24px`，`删除` 距 `下移` 留 `10px` 间隔并采用珊瑚红悬停态，`清空` 采用 3 秒内联两步确认（`确认清空？`）。排序、添加与删除后主动恢复键盘焦点；主窗口高频刷新不再清空重建子窗口树。
- **暗色帮助子窗（`HelpWindow`）** 替代原生亮色 `MessageBox`，以暗色分节滚动视图呈现快速换人、心愿单、智能置顶与自动化、自动更新安全说明及权限免责声明，支持滚轮、多屏夹紧与 `Esc` 关闭。
- **操作记录** 恢复纯粹日志栏（仅标题与静默版本号）。时间列宽 `82`，使用静态复用的 `11px Consolas` 毫秒时间戳；正常结果薄荷绿、错误结果珊瑚红；键盘聚焦行高对比 `#1E3040` 底色加下划线。
- **无障碍、`:focus-visible` 焦点环、鼠标指针与快捷键** 全应用所有按钮、开关、胶囊入口、状态回显、候补席英雄按钮、日志行与子窗控件均关闭系统双焦点框（`FocusVisualStyle="{x:Null}"`），并通过窗口级可继承附加属性 `FocusCue.ShowFocusVisual`（挂载于 `MainWindow`、`WishlistWindow`、`HelpWindow`）实现原生级 `:focus-visible`：仅当控件 `IsKeyboardFocused == true` **且**所属窗口处于键盘导航模态（检测到 `Tab`、方向键、`Space`/`Enter` 激活或系统快捷键导航，排除纯修饰键与 `Esc`）时才渲染薄荷绿焦点环；任意鼠标/触控/手写笔按下、窗口失活或最小化还原时立即关闭焦点环（最小化非键盘触发时同步清理控件焦点），杜绝鼠标点击后残留高亮外框。文本输入框（`DelayMin`、`DelayMax`、`WishlistWindow.SearchBox`）作为输入态例外，鼠标点击进入编辑时始终保留清晰的薄荷绿输入激活边框。全应用所有启用态可点击控件（按钮、图钉、开关、候补席英雄、状态回显及子窗操作）悬停统一显示手型指针（`Cursor="Hand"`），禁用态通过样式触发器强制回落箭头（`Cursor="Arrow"`），输入框保持 `IBeam`，静态文本与容器保持默认 `Arrow`；`Reason`、`UpdateStatus`、`Tip`、`Connection` 均声明 `LiveSetting="Polite"`；主窗口支持 `Esc`（关菜单 / 放弃未提交延迟编辑 / 取消预约）、`Ctrl+W`（心愿单）、`F1`（使用说明）。

## Do's and Don'ts

- **Do** 同时保留英雄头像、中文名称、状态徽章和换人按钮的辅助功能名称。
- **Do** 保证常规与紧凑模式下任何更新提示都不压缩五列候补席视口，所有可点击目标高度 `≥24px`。
- **Don't** 仅用颜色区分连接、开关、心愿高亮与当前已预约状态。
- **Don't** 在等待客户端确认时继续接受换人点击，或在无关事件到达时整树重建子窗口。
