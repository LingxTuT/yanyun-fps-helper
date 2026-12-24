# 燕云帧率延迟小助手 · macOS 版

《燕云十六声》Mac 原生版专用的本地小工具（Apple Silicon / macOS 13+）。
单文件 Swift + WKWebView 界面，纯本地运行，无广告，不上传数据，不碰游戏进程。

## 功能

| 功能 | 说明 |
|---|---|
| TCP 延迟测试（tcping） | 任意 IP:端口 TCP 握手往返：平均 / 抖动 / 最低 / 最高 / 丢包 / 曲线；预设常用 DNS + 本机网关 |
| 延迟悬浮窗 | 屏幕右上角悬浮「延迟 xx ms」（置顶、全屏也显示，可拖动，点一下关闭），每 3 秒刷新 |
| DNS 测速 + 一键写系统 DNS | 8 个公共 DNS 各 3 次 UDP 53 计时；测完点「设为系统 DNS」写入当前 Wi-Fi（系统密码框授权），也可恢复默认 |
| Wi-Fi / 网络体检 | CoreWLAN：SSID、信号 dBm、频段（2.4G 会提醒）/信道、链路速率；本机 IP、网关、系统 DNS |
| 公网 IP | IP + 归属地 + 运营商，**默认打码**，点 👁 显示 |
| 设备信息 | 机型、芯片、macOS 版本、CPU 核数、内存、分辨率、刷新率 |
| Metal HUD 开关 | 一键 `launchctl setenv MTL_HUD_ENABLED 1`（关掉 unsetenv）→ 重启游戏后画面角落显示官方 帧率/帧时间/GPU |
| 电源检查 + 一键高性能 | 显示低电量模式 / 电源模式；一键关闭低电量 + 切高性能（`pmset`，系统密码框授权） |
| 系统设置快捷入口 | Wi-Fi / 网络 / 显示器（刷新率）/ 电池 / 系统设置 |
| 导出诊断报告 | 保存到「下载」文件夹并在 Finder 里定位 |
| **自动刷线（v1.1）** | 读取游戏当前连接的服务器 IP（lsof/pgrep 找 yysls 连接，排除 443/80）→ pf 防火墙锤点 `com.apple.yanyun_relay` 临时拦截该 IP N 秒 → 解除 → 等游戏重连 → 重新读线路并 tcping 测速，循环；可设断线秒 / 重连等待 / 轮数（0=一直）/ 达标延迟自动停；**一次开机密码**启动临时 root 规则助手（停止/退出/15分钟空闲自动清规则）；启动前原生 confirm 弹框确认风险；可手填服务器 IP |
| **网络优化（v1.1）** | 刷新 DNS 缓存（dscacheutil + mDNSResponder）、关闭/恢复 AWDL（AirDrop/接力无线旁路，降无线抖动）、关闭系统代理（networksetup）；显示 AWDL / 系统代理状态；每项弹框写风险由用户自选 |

## 做不到的（已写进 App 说明页）

- NVIDIA 驱动 3D 设置（Mac 没有 NVIDIA）→ 不做
- 注册表 / 电源计划 / 绑核 / 全屏优化等 Windows 项 → 不适用
- ETW 帧时间监测 → 用 **Metal HUD**（游戏是 Metal 原生）或读屏方案替代
- 不注入游戏、不读游戏内存、不做自动点击/宏

## 安装（傻瓜版，二选一）

**方式 A（推荐，一行命令，无任何拦截弹窗）**——把 Release 页的「一键命令」复制到「终端」回车即可
（自动下载 → 解除隔离 → 装到 `/Applications`（需要时弹密码）→ 打开）。

**方式 B（手动）**
1. 下载 `燕云帧率延迟小助手-Mac-v1.0.zip` 并解压
2. 把 `燕云帧率延迟小助手.app` 拖进「应用程序」
3. 首次打开：右键（或 Control+点击）→ 打开 → 打开；被拦就去「系统设置 → 隐私与安全性 → 仍要打开」

> 未做苹果公证（需 $99/年开发者账号），所以首次需要手动放行一次；应用只做 ad-hoc 签名。

## 构建

- Windows 上编不了 .app；用 GitHub Actions（macos-14 runner）自动构建：`.github/workflows/mac-build.yml`
- 本地有 Mac 时：`bash mac/build_mac.sh`（需 Xcode Command Line Tools）
- 产物：`mac/dist/燕云帧率延迟小助手-Mac-v1.0.zip`

## 源码结构

```
mac/
  src/main.swift      全部逻辑（AppKit + WKWebView + CoreWLAN + POSIX socket）
  assets/index.html   界面（WKWebView 加载，JS 通过 window.webkit.messageHandlers.native 调原生）
  Info.plist          bundle 配置（com.yanyun.fpshelper.mac，LSMinimumSystemVersion 13.0）
  build_mac.sh        编译 / 图标 / ad-hoc 签名 / 打包脚本
  app.png             512x512 源图（生成 AppIcon.icns）
.github/workflows/mac-build.yml  GitHub Actions 云编译
```
