---
name: 海克斯秒换
description: 在 Windows 小窗中查看候补英雄、交换英雄和设置自动接受。
colors:
  mint: "#66EAD4"
  gold: "#F2C88C"
  field: "#101821"
  summary: "#16232F"
  history: "#121D28"
  divider: "#2B3B49"
  ink: "#EDF5FB"
  dim: "#A1B5C7"
  white: "#FFFFFF"
  hover: "#2B4051"
  pressed: "#395668"
  launch-hover: "#91F4E3"
  launch-pressed: "#44CAB5"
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
  portrait: "7px"
  switch: "9px"
spacing:
  tight: "4px"
  caption: "6px"
  inset: "21px"
components:
  window-button:
    width: "40px"
    height: "34px"
    rounded: "{rounded.button}"
    textColor: "{colors.dim}"
  button-hover:
    backgroundColor: "{colors.hover}"
    textColor: "{colors.white}"
  button-pressed:
    backgroundColor: "{colors.pressed}"
  help-button:
    rounded: "{rounded.button}"
    padding: "3px 6px"
    textColor: "{colors.dim}"
    typography: "{typography.label}"
  switch:
    width: "34px"
    height: "18px"
    rounded: "{rounded.switch}"
    backgroundColor: "{colors.track}"
  switch-on:
    backgroundColor: "{colors.mint}"
  delay-input:
    width: "42px"
    height: "24px"
    backgroundColor: "{colors.summary}"
    textColor: "{colors.ink}"
    typography: "{typography.label}"
  connection:
    typography: "{typography.label}"
    textColor: "{colors.mint}"
  bench-portrait:
    size: "62px"
    rounded: "{rounded.portrait}"
  log-row:
    height: "26px"
    typography: "{typography.label}"
    textColor: "{colors.mint}"
  log-row-error:
    textColor: "{colors.gold}"
---

# Design System: 海克斯秒换

## Overview

**Creative North Star: "五列候补席"**

深色小窗贴近游戏画面，玩家凭头像定位英雄，再用中文名称确认。当前英雄与候补使用不同的轮廓，扫一眼就能区分。

连接状态、操作提示和最新结果各有固定位置。更换英雄时，反馈留在原处。

**Key Characteristics:**
- 圆形当前头像与五列方形候补头像
- 薄荷绿标记启用和连接，琥珀金标记当前头像与需要留意的信息
- 中文短标签和按时间倒序排列的记录

## Colors

薄荷绿也用于交换箭头、候补数量和普通记录。连接中、未连接及错误记录使用琥珀金。霜白承载正文，雾蓝用于队列、时间戳和说明，候补名称使用纯白。

**The Status Rule.** 连接圆点与状态文字同色，开关位置随颜色一起改变。

## Typography

统一使用 Microsoft YaHei UI。当前英雄名超过六个字符时由 20 缩至 16，允许换行。候补名称在 80 宽度内居中，过长时以省略号收尾，悬停显示完整名称和称号。

## Layout

尺寸按 WPF 设备无关单位记录，令牌中的 px 对应同数值的 DIP。常规窗口为 466 × 528，标题栏、英雄与开关区、操作记录区高度分别为 46、118、103。窗口高度低于 470 时，三区高度依次收至 40、90、93。宽度低于 430 时减小两侧留白。候补席占余下空间，与记录区分别纵向滚动。工作区宽度低于 390 或高度低于 378 时才等比缩小。

## Elevation & Depth

蓝黑底上用深海蓝衬托当前英雄和设置，夜蓝承载操作记录。水平分隔线宽 1，内部区域无投影。

## Shapes

英雄头像来自 Riot Data Dragon 16.24.1（`ui/icons`）。当前英雄使用直径 64 的圆环，头像内缩 4。候补头像用小圆角正方形。标题栏图标用 1.5 宽的线条绘制。交换标志在标题栏和空状态中重复出现。

## Components

- **窗口操作** 按钮默认透明。悬停和键盘聚焦共用底色，键盘聚焦时增加薄荷绿描边。按下时底色变亮。置顶后图钉由倾斜转为直立，并变为薄荷绿。
- **启动英雄联盟** 等待游戏启动时，提示下方显示 152 × 34 的薄荷绿按钮。悬停时提亮，按下时加深，键盘聚焦时显示独立描边。文字和播放图标始终为深绿。小窗口优先保留按钮和提示，隐藏空状态图案。启动期间显示进度提示，失败或超时后在按钮上方用琥珀金标明原因，并给出下一步。
- **创建海克斯房** 右上方的按钮高 27，与下方开关相隔 2。客户端已连接且空闲时显示薄荷绿，点击后尝试建房一次。未连接、客户端忙或正在建房时按钮置灰。
- **自动化开关** 「自动接受对局」「自动返回房间」各占一行，每行高 29。两种大乱斗共用这两个开关。关闭时白色圆点靠左，开启时深绿色圆点靠右。悬停或键盘聚焦时标签变为薄荷绿。
- **延迟换人** 两个输入框成组编辑，离开整组或按回车时一起校验。边框平时为灰蓝色，悬停为雾蓝色，聚焦为薄荷绿。预约提示显示本次确定的附加延迟，修改后在记录中提示下次预约生效。
- **候补席** 五列等宽，每个按钮高 93，名称与头像间距为 4。延迟模式下，冷却中的头像右下角显示深底白字的剩余秒数。已预约英雄使用琥珀金描边和名称。尚未初选或正在交换时禁用整个网格，透明度降至 62%。空席时居中提示原因和下一步，包括匹配确认和回房倒计时。
- **换人间隔** 请求间隔内，候补席上方显示剩余时间，精确到 0.1 秒。暂时无法立即换人的头像降至 55% 透明度，名称使用雾蓝色，仍可预约或取消预约的头像保持清晰。
- **操作记录** 时间列宽 82，使用 11 号 Consolas 显示毫秒。换人结果旁显示冷却结束至发出请求的实际延迟，立即换人只显示结果。未发送或请求失败时优先显示状态、错误码和延迟，长英雄名可省略。最新结果置顶，最多保留 30 条。回看旧记录时保留阅读位置。悬停或键盘聚焦可读全文，焦点所在行加下划线。使用说明通过系统对话框打开。

## Do's and Don'ts

- **Do** 同时保留英雄头像、中文名称和换人按钮的辅助功能名称。
- **Do** 在候补席标题旁显示数量和当前操作提示。
- **Don't** 仅用颜色表示连接或开关状态。
- **Don't** 在等待客户端确认时继续接受换人点击。
