# 海克斯秒换

海克斯秒换是国服《英雄联盟》的选人工具，支持海克斯大乱斗和普通大乱斗。

## [下载最新版 HexSwap.exe](https://github.com/zeqino/hex-swap/releases/latest/download/HexSwap.exe)

Windows 免安装版 · [更新说明](https://github.com/zeqino/hex-swap/releases/latest)

<table>
  <tr>
    <td><img src="docs/screenshots/main-window.png" alt="主窗口：候补席、延迟胶囊与已预约英雄" width="320"></td>
    <td><img src="docs/screenshots/delay-capsule.png" alt="点击延迟胶囊展开的迷你浮层" width="320"></td>
    <td><img src="docs/screenshots/launch.png" alt="未连接时的启动入口" width="320"></td>
  </tr>
</table>

## 核心功能

- **悬浮候补席**：点击标题栏的悬浮按钮，双击六点手柄切换横排／竖排，右键设置，`Ctrl+滚轮` 调整头像大小。点击展开或双击托盘图标返回主窗口。
- **延迟胶囊与预约换人**：候补栏右侧胶囊显示当前延迟（如 `延迟 120–200ms`、`即时换人`），点击就地展开迷你浮层调整开关与 0～1000 毫秒范围；冷却未满可先预约，已预约英雄以薄荷绿边框和「已预约」标出。
- **自动接受与回房**：设置浮层中可开启自动接受对局（默认开启）、自动返回房间（默认关闭）和随游戏自动退出。
- **英雄心愿单**：`Ctrl+W` 打开，按 `#1/#2` 优先级高亮候补英雄，并可开启自动预约。
- **窗口记忆与智能置顶**：记住窗口位置，支持多屏与不同缩放；进入对局自动取消置顶，回到大厅后恢复。
- **一键更新**：启动时检查新版本，校验后原地替换重启，旧设置保留。

**风险提示**：工具通过客户端本地接口工作，不修改游戏文件、不向游戏进程注入代码；第三方自动化仍可能带来账号处罚风险，请遵守所在区服的规则。
