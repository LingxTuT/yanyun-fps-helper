# 燕云帧率延迟小助手 · Android 版

纯本地运行的安卓小工具（无广告 / 不上传 / 不碰游戏进程）。界面用 WebView 加载 `assets/index.html`，
功能通过 Java 桥（`MainActivity.Bridge`）调用 `NetTools` / `OverlayService` 实现。

## 功能（能做的全做了）

| 功能 | 说明 |
|---|---|
| TCP 延迟测试（tcping） | 到任意 IP:端口做 TCP 握手往返计时：平均 / 抖动 / 最低 / 最高 / 丢包 / 曲线；内置常用 DNS 快捷目标 + 本机网关 |
| DNS 测速 | 对 8 个公共 DNS（阿里 / 腾讯 / 114 / 百度 / CNNIC / Google / Cloudflare）各发 3 次 UDP 53 解析请求，按耗时排序 |
| 网络 / Wi-Fi 体检 | 连接类型、Wi-Fi 名称（需定位权限）、信号 RSSI、频段（2.4G / 5G / 6G）与信道、链路速率、本机 IP、网关、DNS、私有 DNS |
| 公网 IP | IP + 归属地 + 运营商；**默认打码**，点 👁 显示 |
| 设备信息 | 型号、Android 版本、CPU 核数、内存可用/总量、分辨率、DPI、刷新率 / 最高刷新率 |
| 延迟悬浮窗 | 盖在游戏上的悬浮文字：每 3 秒测一次延迟；可拖动，点一下关闭（需「显示在其他应用上层」权限） |
| 系统设置快捷入口 | Wi-Fi / 无线网络 / 显示 / 开发者选项 / 电池优化白名单 / 应用信息 |
| 导出诊断报告 | 生成文本报告并调起系统分享（发微信 / 存文件 / 发邮件都可以） |
| **断线换线（v1.4，VpnService + 悬浮控制窗 + IPv6 拦截 + 固定线路）** | 用系统 VPN 接口接管游戏 App 流量并丢包 N 秒→掉线→放开→自动重连（可设断线秒 / 重连等待 / 轮数，0=一直刷）；自动识别燕云包名（只拦游戏，留空=全部应用）；**刷线时右上角弹悬浮小窗：实时当前延迟 + 「继续刷线」「完成」**，达到轮数后等你选择（继续刷线→重新计轮；完成→停止并关闭小窗）； **中风险、用户勾选确认后使用**；延迟探针 socket 用 protect() 绕过自己的 VPN，断线期间也能读；不转发数据、不改游戏文件、不注入、不读内存 |

### 断线换线的风险（App 内同样写明，用户自选）

1. 会主动断开游戏连接，副本 / 战斗 / 交易中可能掉线或损失，请在安全区/大厅用；
2. 频繁重连是否被游戏判异常由官方解释；
3. 手机只允许同时开一个 VPN，会与加速器/代理冲突；
4. 只是「断一下让游戏自己重连」，不测线路快慢、不保证换到低延迟线；掉线后游戏弹不弹重登看游戏自己。

## 做不到的（Android 无 root 限制，已在 App「说明」页写明）

- **帧时间 / 帧率监测**：读不到其它 App 的呈现事件与 GPU 帧时间（沙盒限制，要 root 或 adb 授权）；悬浮窗显示的是网络延迟不是 FPS
- **修改游戏内画质 / 游戏数据**：不碰
- **自动点击 / 宏 / 自动换线**：不做

## 权限用途

- `INTERNET` / `ACCESS_NETWORK_STATE` / `ACCESS_WIFI_STATE`：测延迟、DNS、查公网 IP、读 Wi-Fi 信息
- `ACCESS_FINE_LOCATION`：只为读取当前 Wi-Fi 名称（Android 10+ 强制要求）；不授权也能用其它功能
- `SYSTEM_ALERT_WINDOW`：延迟悬浮窗
- `FOREGROUND_SERVICE` / `POST_NOTIFICATIONS`：悬浮窗 / 断线换线保活通知
- `QUERY_ALL_PACKAGES`：仅用于「识别燕云包名」按钮（找 label 含燕云或包名含 yysls 的应用）

## 构建

需要：JDK 17（**不要用 JDK 21 的 javac**，R8/d8 会崩）、Android SDK `platforms;android-34` + `build-tools;34.0.0`。

```powershell
# 注意：aapt2 不认中文路径，先把 android 目录拷到纯英文路径再编（例如 C:\abuild）
$env:JAVA_HOME = 'C:\path\to\jdk-17'
powershell -ExecutionPolicy Bypass -File .\build_android.ps1 -Sdk C:\path\to\android-sdk -Out .\dist\燕云帧率延迟小助手-android-v1.0.apk
```

- 脚本会：aapt2 compile/link → javac → d8 → 塞 classes.dex → zipalign → 用 `yanyun-release.jks` 自签名（首次自动生成）→ apksigner verify
- 包名 `com.yanyun.fpshelper`，minSdk 24（Android 7.0），targetSdk 33，版本 1.0
- 自签名证书仅用于个人 / 公益分发；不要用于商业发布

## 未覆盖

本机没有安卓真机 / 模拟器，APK 只验证了编译、打包、签名与清单解析，**未做真机运行测试**。
装到手机后如有异常，把现象发我即可修。
