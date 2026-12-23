# 海克斯秒换
<!-- impeccable:product-schema 1 -->

## Platform

Windows desktop

## Stack

C#、WPF 和 .NET Framework 4.8。优先考虑程序体积，使用系统运行时，程序和英雄头像打包为单个 EXE。

## Users

希望在 LOL 海克斯大乱斗选人阶段快速交换英雄，并在匹配成功时自动接受对局的玩家。

## Capabilities and Constraints

未检测到客户端时，玩家可一键请求本机 WeGame 启动国服英雄联盟。由 WeGame 处理登录、验证和选区。演示模式不会启动游戏。

参考 tiantong007/LOL-champion-swapper。使用可置顶的中文小窗口，点击候补英雄发起交换。仅支持海克斯大乱斗和普通大乱斗。客户端已连接且空闲时，点击「创建海克斯房」可尝试建房一次，保留现有队伍，不自动开始匹配。两种模式共用「自动接受对局」开关，首次使用默认开启。「自动返回房间」独立设置，默认关闭。实际结果以客户端反馈为准。
