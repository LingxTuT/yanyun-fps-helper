# 燕云帧率延迟小助手（Windows）

《燕云十六声》的本地帧率 / 延迟优化小工具：自动刷网络线路、固定节点、系统与 NVIDIA 驱动优化、百业战模式、战斗帧时间监测、内存看门狗、游戏内延迟屏幕识别。

纯本地运行 · 无授权 · 无广告 · 不上传任何数据 · 单 exe 便携（约 1.2 MB）

## 下载

### Windows（完整版，推荐）
- 去本仓库的 **Releases** 下载：`yanyun-fps-helper-v1.0-win-x64.zip`
- 解压后运行 `燕云帧率延迟小助手.exe`（需要管理员权限），界面基于 WebView2
- 也可以下载 `yanyun-fps-helper-v1.0-source.zip` 看源码 / 自己编译

### macOS（Apple Silicon / macOS 13+，通用二进制）
- Release 附件：`yanyun-fps-helper-mac-v1.2.zip`（解压得到 `燕云帧率延迟小助手.app`）—— 见 [mac-v1.2 Release](https://github.com/LingxTuT/yanyun-fps-helper/releases/tag/mac-v1.2)（旧版附件在 mac-v1.0 / mac-v1.1 Release）
- **傻瓜一键命令**（在「终端」里粘贴回车即可，自动下载 + 解除隔离 + 装到「应用程序」+ 打开）：
  ```bash
  curl -L -o /tmp/yy-mac.zip https://github.com/LingxTuT/yanyun-fps-helper/releases/download/mac-v1.2/yanyun-fps-helper-mac-v1.2.zip && rm -rf /tmp/yy-mac && mkdir -p /tmp/yy-mac && unzip -oq /tmp/yy-mac.zip -d /tmp/yy-mac && xattr -dr com.apple.quarantine /tmp/yy-mac && rm -rf /Applications/燕云帧率延迟小助手.app && cp -R /tmp/yy-mac/*.app /Applications/ && open /Applications/燕云帧率延迟小助手.app
  ```
- 手动：下载 zip → 解压 → `.app` 拖进「应用程序」→ 第一次右键 → 打开 → 打开（被拦就去 系统设置 → 隐私与安全性 → 仍要打开）
- Mac 原生版功能（对标 PC 版，能加的都加了）：**自动刷线**（pf 防火墙临时拦截游戏服务器 IP → 掉线 → 重连 → 测速循环；**前 N 轮最低自动停 + 达标幅度 + 停后自动锁定**；**锁定线路 / 固定节点守护**；有原生确认弹框、中风险、需一次开机密码）/ **游戏优先级守护**（yysls nice -10）/ TCP 延迟测试 / 延迟悬浮窗（全屏也显示）/ DNS 测速 + 一键写系统 DNS / 刷新 DNS 缓存 / 关 AWDL / 关系统代理 / 关 Wi-Fi IPv6 / 关 TCP 延迟确认 / 关 App Nap / 减少动态效果 / 关 Spotlight 索引 / Wi-Fi 体检 / 路由追踪 + MTU 探测 / 公网 IP 打码 / 设备信息 / Metal HUD 帧率显示 / 电源检查 / 快捷系统设置 / 导出报告
- Mac 版不做：NVIDIA 驱动设置（Mac 无 NVIDIA）、ETW 帧时间（用 Metal HUD 替代）、注册表/电源计划/绑大核等 Windows 项、论剑对局识别（固定节点守护对局中也会切，打对局请先关）、全局热键急停

### Android（APK，自签名）
- Release 附件：`yanyun-fps-helper-android-v1.4.apk`（约 54 KB，Android 7.0+），允许「未知来源」安装
- 功能：TCP 延迟测试 / 延迟悬浮窗 / DNS 测速 / Wi-Fi & 网络体检 / 公网 IP 打码 / 设备信息 / 快捷系统设置 / 导出报告 / **断线换线（VpnService）**
- 断线换线：用系统 VPN 接口把游戏 App 的流量暂时丢弃几秒→游戏掉线→放开→自动重连（等价 Windows 版防火墙刷线的简化版）；**刷线时右上角弹悬浮小窗：显示当前延迟 + 「继续刷线」「固定线路」「完成」按钮**；断线那 1 秒会从 VPN 隧道解析出游戏服务器 IP:端口（悬浮窗显示「当前线路」），点「固定线路」记住它 → 之后刷到这条线自动停（只拦约 1 秒）；**Android 版无法识别论剑/对局（打论剑请先点「完成」停掉）**；属**中风险、需用户授权 VPN、勾选确认后才能开始**；不转发数据、不改游戏文件、不注入、不读内存
- Android 不做：帧时间监测（无 root 读不到其它 App 帧事件）、修改游戏画质、自动点击/宏

## 运行要求

- Windows 10 / 11 x64
- Microsoft Edge WebView2 运行时（Win11 自带；Win10 如缺失，程序会引导下载）
- 管理员权限：刷线、写系统项、写 NVIDIA 驱动配置档、ETW 帧时间采集需要

## 主要功能

- **自动刷线**：测当前线路延迟 → 用防火墙临时规则拦截当前游戏网关并强制断线 → 等游戏重连 → 再测，循环；支持「前 N 轮最低自动停并弹窗」、达标幅度、断线间隔、实测节点记录、F7 停止热键
- **固定节点 + 论剑保护**：刷到好节点可选锁定，被挤到别的线时自动切回；检测到对局 / 论剑被拉到外地节点时只观察不干预
- **网络优化（8 项）**：Nagle、RSC、传递优化、DiagTrack、固定实测最快 DNS、DSCP 高优先、MMCSS、网卡低延迟开关
- **系统优化（13 项）**：HAGS、GameDVR、游戏模式、高性能电源、全屏优化、优先级守护、处理器最小状态、USB 选择性暂停、PCIe ASPM、核心守护（大小核绑 P 核）、页面文件扩容等 —— 每项写明「可能风险」，可单独应用 / 撤销 / 一键回滚 / 一键修复
- **百业战模式（30~60 人同屏）**：一键应用系统项 + 通过 NVAPI DRS 写入 NVIDIA 驱动的 3D 程序设置（最大预渲染帧数 / 电源管理模式 / 着色器缓存 / 纹理过滤质量 / 垂直同步）+ 战前整理游戏内存 + 开启帧时间监测 + 看门狗阈值放宽；退出时只还原本次开启的项；附带分步设置指引（游戏内画质、NVIDIA 手动项），按显卡自动切换 NVIDIA / AMD 步骤
- **战斗帧时间监测**：ETW 只读采集游戏进程的 DXGI Present 事件，实时显示 FPS / 帧时间 / 1% low / 最大帧时间 / 掉帧尖峰与 60 秒曲线
- **体检诊断**：硬件系统信息、Wi-Fi / 路由追踪 / MTU 探测 / 系统代理关闭、实时 CPU/GPU/显存/内存/每核负载、内存曲线、内存预警、内存看门狗（只整理 yysls 工作集，阈值可调）、重启提醒、导出诊断报告
- **游戏内延迟屏幕识别**：小区域截图 + OCR 读取游戏内显示的 `xx ms`，不读游戏内存
- **隐私**：公网 IP、本机 IP、网关、DNS、代理地址默认打码，`👁 显示` 点一下才显示
- **便携**：单 exe，拷到其它电脑可直接跑；动态识别大小核拓扑；中英文系统兼容

## 安全与边界（故意不做的事）

- 不注入游戏进程、不读游戏内存、不发游戏协议包、不安装驱动
- 内存整理只整理 `yysls.exe` 的工作集，**绝不动任何其它程序**（直播 / 录屏 / 浏览器等不受影响）
- 不安装驱动、不做中断绑核 / MSI 绑核 / VIP 授权 / 自动更新
- 所有系统改动可回滚；退出百业战模式自动还原本次开启项
- 不含游戏内自动点击 / 宏 / 自动换线等自动化操作

## 风险提示

- 「启动自动刷线 / 固定节点守护」会主动断开当前游戏线路并重连（中风险：副本 / 战斗 / 交易中断线可能掉线，请在安全区或大厅使用；频繁重连是否被判异常由游戏官方解释）
- 中风险系统项（改电源 / 改注册表 / 绑核 / 改页面文件）请按需单独开启，出现异常立即撤销或一键修复
- 本工具与网易 / 《燕云十六声》官方无关，仅供学习交流与个人使用；使用产生的一切后果由使用者自行承担

## 源码结构（Windows / C#）

```
src/            C# 源码（.NET Framework 4.0，WinForms 宿主 + WebView2 本地 UI）
  Core.cs        P/Invoke、设置、UI 桥、防火墙、自解压
  Probe.cs       TCP/UDP 连接枚举、tcping、线路识别、找游戏 exe
  Relay.cs       自动刷线主循环
  PinGuard.cs    固定节点 / 论剑保护守护
  Opt.cs         网络 + 系统优化项（含风险说明、应用 / 回滚）
  NvDrv.cs       NVIDIA 驱动 3D 设置（NVAPI DRS，自动读写配置档）
  Battle.cs      百业战模式（一键应用 / 还原 / 自检）
  FrameMon.cs    战斗帧时间监测（ETW DXGI Present 事件）
  MemGuard.cs    内存看门狗 / 曲线 / 预警
  CoreGuard.cs   大小核绑核（只绑 yysls）
  HudOcr.cs      游戏内延迟屏幕 OCR
  EnvProbe.cs / Diag.cs / DnsBench.cs  体检、无线 / 路由 / MTU、DNS 测速
  MainForm.cs / Program.cs             入口、命令分发、托盘、弹窗
ui/index.html   单文件界面（HTML + CSS + JS）
build.ps1       编译脚本（csc.exe，需 WebView2 三个 DLL 与 app.ico）
使用说明.txt     详细使用说明（十九节）
```

## 编译

1. 准备 `Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll`、`WebView2Loader.dll` 放在工程根目录（`build.ps1` 里 `$wv` 指向你存放这三个 DLL 的目录）
2. 在 PowerShell 里运行 `.\build.ps1`（脚本含中文，需保存为 UTF-8 带 BOM）
3. 产物：`燕云帧率延迟小助手.exe`（requireAdministrator 清单）；测试版 `app.test.manifest` 输出到 `%TEMP%\lr_test\`
