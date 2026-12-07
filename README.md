# 任务完成红绿灯 · Completion traffic light

[English](README.en.md) | 简体中文

一个 DSH 插件：用红黄绿灯告诉你当前任务处于什么状态。灯有两处显示：

- **客户端窗口内**：输入框下方状态带里的一枚小灯（所有平台）
- **客户端窗口外**：桌面上的置顶小窗（仅 Windows 桌面端），位置会自动记住

两处都可以点：点一下会打开 DeepSeek Harness 并跳到第一个「等待你处理」的会话（没有等待中的就跳第一个运行中的）。

| 运行中 | 待处理 | 已完成 |
| --- | --- | --- |
| ![运行中](assets/floating-running.png) | ![待处理](assets/floating-waiting.png) | ![已完成](assets/floating-done.png) |

## 灯的含义

| 灯 | 状态 | 含义 |
| --- | --- | --- |
| 🔴 红 | 运行中 | 至少有一个会话正在跑 turn（子代理也算） |
| 🟡 黄 | 待处理 | 有审批或提问在等你 |
| 🟢 绿 | 已完成 | 所有 turn 结束；刚结束时绿灯会额外亮 8 秒 |
| ⚪ 灰 | 待命 | 本次启动还没有跑过任务 |

## 安装

```sh
dsh plugin add dsh-completion-traffic-light
```

装完重启 DeepSeek Harness 即可看到输入框下方的灯；Windows 桌面端还会在右下角出现置顶小窗。

也可以从 GitHub 安装：

```sh
dsh plugin add github:LuckYur/completion-traffic-light
```

## 窗外小窗（Windows 桌面端）

- 首次出现在屏幕**右下角**，始终置顶；拖动后记住位置（`%LOCALAPPDATA%\dsh-completion-traffic-light\window-pos.txt`），重启回到你放的位置，坐标失效时自动贴回屏幕内
- **自定义背景图**：右键「选择背景图…」挑一张图片（PNG/JPG/BMP/GIF），卡片背景会换成它；图片按比例铺满，并按图片自身亮度自动压暗（浅色图压得更重），保证三个灯和文字在任何图片上都清楚；右键「清除背景图」回到默认渐变
- **空闲自动贴边收起**：没有任务在跑时，窗口收成一条 22px 宽的小指示条，贴着**最近的那一侧**屏幕边缘（在左半屏就贴左，右半屏就贴右）；鼠标移上去展开回你放的位置，移开且仍空闲 2.5 秒后再收起来；任务一开始跑就自动展开
- **拖动**：按住左键拖动，松手即记住位置（拖动收起条不会改变展开位置）
- **单击**：打开 DeepSeek Harness 并跳到第一个「等待你处理」的会话；没有等待中的就跳第一个运行中的
- **悬停**：0.6 秒后显示提示，例如「深求：2 个会话运行中」
- **右键菜单**：回到 DeepSeek Harness / 选择背景图… / 清除背景图 / 重新显示 / 重置位置 / 关闭红绿灯
- **透明度**：`floating-window.cs` 里的 `WindowOpacity`（默认 `0.92`，`1.0` 完全不透明）
- **右键「关闭红绿灯」**：关掉小窗；用这个菜单关闭是主动行为，不会再自动打开
- **崩溃自愈**：小窗意外退出时 Host 按 1、2、4…秒指数退避自动重拉，稳定运行 30 秒后计数清零，不会因为反复重试而放弃
- 小窗是编译好的 .NET exe：声明了 DPI 感知（缩放屏幕下不会被拉伸模糊），启动不到 1 秒，常驻内存约 35MB
- 宿主进程退出时小窗会自行关闭，不会留下孤儿窗口

## 配置

在 profile 的 patch 层把该行的 config 设为 `window: false` 可关闭窗外小窗，只保留窗口内的灯：

```yaml
- id: completion-traffic-light
  name: 'dsh-completion-traffic-light'
  config:
    window: false
```

## 结构

| 文件 | 作用 |
| --- | --- |
| `index.js` | Host 半：监听 `api-session/status`，把聚合状态写进状态文件，拉起/回收小窗进程，并提供长轮询与目标会话两个路由 |
| `floating-window.cs` | 小窗源码：C# + WinForms，监听状态文件绘制三灯，单击写跳转请求 |
| `floating-window.exe` | 上面那份源码的编译产物，Host 实际拉起的就是它 |
| `client.js` | Client 半：注册到 `conversation.composer.dock`，用 `useSessionStatus` 画窗口内的灯，并挂一个长轮询接收小窗的点击 |
| `cordis.patch.yml` | bundle 的插入行 |
| `locale/*.json` | 插件管理里的标题/描述与灯的中英文文案 |

小窗通过临时目录里的 `state.txt` 和 Host 通信，内容是 `状态|运行中数量|等待中数量`（例如 `running|2|1`），`done` 时再追加 `:<epoch-ms>` 供完成动画计时；Host 退出时小窗检测不到父进程会自行退出。

点小窗时它写一个 `open-request.txt`，Host 用一个挂起的长轮询（`GET /plugins/completion-traffic-light/open`，25 秒超时）把它交给页面，页面再调 `openSession` 跳转；5 秒前的旧点击会被忽略。窗口内的 dock 灯走 `GET /plugins/completion-traffic-light/target` 直接拿目标会话。

运行日志在 `%LOCALAPPDATA%\dsh-completion-traffic-light\window.log`（启动、状态切换、区域自愈、点击、退出），超过 64 KB 会清空重写。

> 改 `floating-window.cs` 后要重新编译：`csc /nologo /target:winexe /codepage:65001 /optimize+ /out:floating-window.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll floating-window.cs`，用 Windows 自带的 .NET Framework 编译器（`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）即可，不用装 SDK。
>
> README 里的三张图就是程序自己离屏渲染的：`floating-window.exe -Snapshot shot.png -State running -Phase 0.18`（`-State` 取 `running`/`waiting`/`done`/`idle`，`-Phase` 是 0–1 的动画相位）。

## 已知限制

- 窗外小窗只在 **Windows 桌面端**启动；web 版只有窗口内的灯（页面检测不到小窗路由时会直接停掉长轮询，不会空转）。
- 小窗位置只在同一块屏幕内有效；拔掉显示器后重启会贴回主屏。
- 多个浏览器标签页各占一条长轮询连接（同源上限 6 条），一次点击只会让其中一个页面跳转。
