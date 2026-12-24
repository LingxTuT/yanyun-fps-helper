# 燕云帧率延迟小助手

给《燕云十六声》做的一组本地小工具：测延迟、刷线路、固定节点、调网络和系统设置、百业战模式、看帧时间。Windows、macOS、Android 三端都有，纯本地跑，没有服务器也没有账号。

三端系统接口不一样，能做的事不太相同，下面分开写。

**Windows 版是正式版；macOS 版和 Android 版目前是测试版** —— 测试版部分功能不一定生效（不同平台系统限制不一样），正在陆续跟进。

## 下载

都在 [Releases](https://github.com/LingxTuT/yanyun-fps-helper/releases) 里：

| 平台 | 状态 | 附件 | 运行要求 |
|---|---|---|---|
| Windows | **正式版** | `yanyun-fps-helper-v1.0-win-x64.zip` | Win10/11 x64，解压后运行 `燕云帧率延迟小助手.exe`（管理员） |
| macOS | 测试版 | `yanyun-fps-helper-mac-v1.2.zip` | macOS 13+，Apple Silicon / Intel 通用 |
| Android | 测试版 | `yanyun-fps-helper-android-v1.4.apk` | Android 7.0+，允许「未知来源」安装 |

### Mac 一键安装

终端里粘贴回车就行（自动下载、解除隔离、装到「应用程序」并打开）：

```bash
curl -L -o /tmp/yy-mac.zip https://github.com/LingxTuT/yanyun-fps-helper/releases/download/mac-v1.2/yanyun-fps-helper-mac-v1.2.zip && rm -rf /tmp/yy-mac && mkdir -p /tmp/yy-mac && unzip -oq /tmp/yy-mac.zip -d /tmp/yy-mac && xattr -dr com.apple.quarantine /tmp/yy-mac && rm -rf /Applications/燕云帧率延迟小助手.app && cp -R /tmp/yy-mac/*.app /Applications/ && open /Applications/燕云帧率延迟小助手.app
```

手动装：解压后把 `.app` 拖进「应用程序」，第一次右键 → 打开。App 没做苹果公证，所以第一次要手动放行一下。

## Windows 版（正式版）

单 exe（约 1.2 MB），界面是本地 WebView2 页面，拷到别的电脑也能直接用。

**自动刷线**：测当前线路延迟 → 用防火墙临时拦当前网关并断掉连接 → 等游戏重连 → 再测，循环。带「前 N 轮最低自动停」、达标幅度、断线间隔、F7 急停。断线状态会记录到实测节点表。

**固定节点 / 论剑保护**：刷到好的节点可以锁定；被分到别的网关会自动切回；检测到对局 / 论剑被拉到外地节点时只观察不动，打完了没回到固定节点再切回去。

**网络优化（8 项）**：Nagle、RSC、传递优化、DiagTrack、实测最快 DNS、DSCP 高优先标记、MMCSS / 网络节流、网卡低延迟开关。

**系统优化（13 项）**：HAGS、GameDVR、游戏模式、高性能电源、全屏优化、优先级守护、处理器最小状态、USB 选择性暂停、PCIe ASPM、核心守护（大小核绑 P 核）、页面文件扩容，外加两个只读项。每项都写了可能的风险，可单独应用 / 撤销，也有「一键修复」全部还原。

**百业战模式**（30~60 人同屏用）：一键应用上面那批系统项 + 通过 NVAPI DRS 写 NVIDIA 驱动 3D 设置（最大预渲染帧数、电源管理模式、着色器缓存、纹理过滤质量、垂直同步）+ 战前整理一次游戏内存 + 开帧时间监测 + 看门狗阈值放宽。退出时只还原本次开的项。附带分步设置指引：游戏内画质 + NVIDIA 手动项，按显卡自动切 NVIDIA / AMD 两套步骤。

**战斗帧时间监测**：ETW 只读采集游戏进程的 DXGI Present 事件，显示 FPS / 帧时间 / 1% low / 最大帧时间 / 掉帧尖峰和 60 秒曲线。

**体检诊断**：硬件、Wi-Fi、路由追踪、MTU 探测、系统代理关闭、实时 CPU/GPU/显存/内存/每核负载、内存曲线、内存预警、重启提醒、导出诊断报告。

**内存看门狗**：只整理 `yysls.exe` 的工作集，温和 / 强力 / 提交百分比阈值可调；百业战期间自动放宽，战前先整理一次。

**游戏内延迟识别**：截一小块屏幕 OCR 出左下角显示的 `xx ms`。

**其它**：公网 IP、本机 IP、网关、DNS、代理地址默认打码，点 👁 才显示；退出时自动清掉刷线残留的防火墙规则。

## macOS 版（测试版）

> 测试版：部分功能不一定生效，正在跟进。

Swift + WKWebView 写的原生 App，通用二进制。

**自动刷线**：读游戏当前连的服务器 IP → 用系统自带的 pf 防火墙临时拦几秒 → 掉线 → 重连 → 测速，循环。和 PC 同款规则：前 N 轮最低自动停、达标幅度、停完自动锁定。

**锁定线路 / 固定节点守护**：可以锁定当前线路（重启后也记得）。开守护后每 5 秒查一次，线路不是固定节点就拦 4 秒让它切回，冷却 60 秒。打论剑前记得先关掉守护（还没做对局识别）。

**游戏优先级守护**：游戏运行时自动把 `yysls` 进程 nice 调到 -10，关掉即恢复。

**网络优化**：刷新 DNS 缓存、关 AWDL（AirDrop / 接力的 Wi-Fi 旁路）、关系统代理、关 Wi-Fi IPv6、关 TCP 延迟确认（delayed_ack，重启恢复默认）、DNS 测速 + 一键写系统 DNS。

**系统优化**：关 App Nap、减少动态与透明效果、关 Spotlight 索引、高性能电源 + 关低电量。

**Metal HUD 开关**：一键 `MTL_HUD_ENABLED=1`，重启游戏后画面角落显示系统自带的帧率 / 帧时间 / GPU（相当于 Windows 版的 ETW 帧时间）。

**其它**：TCP 延迟测试、延迟悬浮窗（全屏也显示，可拖动，点一下关闭）、Wi-Fi 体检、公网 IP（打码）、设备信息、路由追踪、MTU 探测、系统设置快捷入口、导出报告。

需要管理员权限的操作（刷线、改 DNS、关 AWDL 等）通过系统密码框授权；每个中风险操作有确认框写明副作用。

## Android 版（测试版）

> 测试版：部分功能不一定生效，正在跟进。

WebView 界面 + 原生桥，约 58 KB。

**TCP 延迟测试**：任意 IP:端口，出平均 / 抖动 / 最低 / 最高 / 丢包 / 曲线，内置几个常用 DNS 快捷目标。

**延迟悬浮窗**：屏幕右上角常驻「延迟 xx ms」，3 秒刷新，可拖动。

**DNS 测速**：8 个公共 DNS 各 3 次 UDP 解析计时，排序显示。

**网络 / Wi-Fi 体检**：连接类型、Wi-Fi 名（要定位权限）、信号强度、频段 / 信道、链路速率、本机 IP、网关、DNS、私有 DNS。

**公网 IP**：IP + 归属地 + 运营商，默认打码。

**设备信息**：型号、Android 版本、核心数、内存、分辨率、刷新率。

**断线换线（VpnService）**：用系统 VPN 把游戏 App 的流量丢掉几秒 → 掉线 → 放开 → 自动重连；可设断线秒数、重连等待、轮数。断线那 1 秒会从隧道里的数据包解析出游戏连的服务器 IP:端口：

- 悬浮窗有 **继续刷线 / 固定线路 / 完成** 三个按钮，同时显示当前线路的延迟；
- 点「固定线路」记住这条线，之后刷到这条线只拦 1 秒就立刻停；再点一次取消。
- 「完成」停止刷线并关闭小窗。

用之前先点「识别燕云包名」把「仅拦截的包名」填成燕云——这样隧道里只有游戏的包，识别出来的线路才准。没 root 看不到平时的连接，所以 Android 版做不了对局识别和持续守护，打论剑前点「完成」停掉就行。

**其它**：系统设置快捷入口、导出报告。

## 源码

```
src/                            Windows 版 C#（.NET 4.0 + WinForms + WebView2）
ui/index.html                   Windows 界面（单文件 HTML）
build.ps1                       Windows 编译脚本（需 WebView2 三个 DLL 放目录里）
mac/                            macOS 版（Swift 单文件 + WKWebView + 打包脚本）
.github/workflows/mac-build.yml GitHub Actions 云编译 macOS 版
android/                        Android 版（Java + WebView 资源，aapt2/javac/d8 直接打包）
使用说明.txt                     Windows 版详细说明（19 节）
```

- Windows：`.\build.ps1`（脚本含中文，需存成 UTF-8 带 BOM）
- macOS：`bash mac/build_mac.sh`（要 Xcode Command Line Tools），或者直接改 `mac/` 推上去让 Actions 编
- Android：JDK 17 + Android SDK build-tools 34，跑 `android/build_android.ps1`（aapt2 不认中文路径，先拷到英文目录再编）

## 闲聊

功能都是按自己玩《燕云十六声》时遇到的卡点加的，代码不复杂，用到的系统接口都在源码里。只动本机网络和系统设置，不碰游戏进程。

目前 **Windows 版是正式版**；**macOS 和 Android 是测试版**，系统限制不同，有些功能不一定生效，还在跟进，遇到问题欢迎提 issue。想改代码提 PR 也行。
