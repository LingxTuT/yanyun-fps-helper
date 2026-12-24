using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LatencyReducer
{
    public static class EnvProbe
    {
        const string RunSub = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "LatencyReducer";

        static void Row(List<Dictionary<string, object>> l, string k, string v)
        {
            l.Add(Util.Obj("k", k, "v", v));
        }

        static string DisplayInfo()
        {
            try
            {
                Native.DEVMODE dm = new Native.DEVMODE();
                dm.dmSize = (short)Marshal.SizeOf(typeof(Native.DEVMODE));
                if (!Native.EnumDisplaySettings(null, -1, ref dm)) return "未知";
                int w = dm.dmPelsWidth, h = dm.dmPelsHeight, cur = dm.dmDisplayFrequency;
                int max = cur;
                Native.DEVMODE m = new Native.DEVMODE();
                m.dmSize = (short)Marshal.SizeOf(typeof(Native.DEVMODE));
                for (int i = 0; i < 400; i++)
                {
                    if (!Native.EnumDisplaySettings(null, i, ref m)) break;
                    if (m.dmPelsWidth == w && m.dmPelsHeight == h && m.dmDisplayFrequency > max) max = m.dmDisplayFrequency;
                }
                return w + " × " + h + " @ " + cur + " Hz（最高 " + max + " Hz）";
            }
            catch { return "未知"; }
        }

        static string GpuInfo()
        {
            List<string> gpus = new List<string>();
            try
            {
                using (RegistryKey k = Util.OpenKey("HKLM", @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", false))
                {
                    if (k != null)
                    {
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (RegistryKey s = k.OpenSubKey(sub, false))
                            {
                                if (s == null) continue;
                                string desc = s.GetValue("DriverDesc") as string;
                                if (string.IsNullOrEmpty(desc)) continue;
                                string ver = s.GetValue("DriverVersion") as string;
                                gpus.Add(desc + (string.IsNullOrEmpty(ver) ? "" : "（驱动 " + ver + "）"));
                            }
                        }
                    }
                }
            }
            catch { }
            if (gpus.Count == 0) return "未知";
            return string.Join("；", gpus.ToArray());
        }

        public static List<Dictionary<string, object>> Build()
        {
            List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();

            // 系统
            string prod = Util.RegStr("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName");
            string build = Util.RegStr("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild");
            string disp = Util.RegStr("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
            int bnum = 0;
            int.TryParse(build, out bnum);
            if (bnum >= 22000 && prod != null && prod.IndexOf("Windows 10") >= 0) prod = prod.Replace("Windows 10", "Windows 11");
            Row(l, "操作系统", (prod ?? "Windows") + " · " + (disp ?? "") + " (Build " + (build ?? "?") + ")");

            // CPU
            string cpu = Util.RegStr("HKLM", @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString");
            if (cpu != null) cpu = cpu.Trim().Replace("  ", " ");
            Row(l, "处理器", (cpu ?? "未知") + " · " + Environment.ProcessorCount + " 个逻辑处理器");

            // 内存
            Native.MEMORYSTATUSEX ms = Native.MemStatus();
            Row(l, "物理内存", (ms.ullTotalPhys / 1073741824.0).ToString("0.0") + " GB（可用 " + (ms.ullAvailPhys / 1073741824.0).ToString("0.0") + " GB）");

            Row(l, "显卡", GpuInfo());
            Row(l, "显示器", DisplayInfo());

            // 网卡
            List<NetworkInterface> nics = Opt.ActiveNics();
            if (nics.Count == 0) Row(l, "网络", "没有找到正在联网的网卡");
            foreach (NetworkInterface ni in nics)
            {
                IPInterfaceProperties props = ni.GetIPProperties();
                string ipv4 = "";
                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) { ipv4 = ua.Address.ToString(); break; }
                }
                string gw = "";
                foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                {
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork) { gw = g.Address.ToString(); break; }
                }
                List<string> dns = new List<string>();
                foreach (IPAddress a in props.DnsAddresses)
                    if (a.AddressFamily == AddressFamily.InterNetwork) dns.Add(a.ToString());
                double mbps = ni.Speed > 0 ? ni.Speed / 1000000.0 : 0;
                Row(l, "网卡", ni.Name + " · " + ni.Description);
                Row(l, "连接速率", mbps > 0 ? mbps.ToString("0") + " Mbps" : "未知");
                Row(l, "本机 IP", string.IsNullOrEmpty(ipv4) ? "未知" : ipv4);
                Row(l, "默认网关", string.IsNullOrEmpty(gw) ? "未知" : gw);
                Row(l, "DNS 服务器", dns.Count == 0 ? "未知" : string.Join(", ", dns.ToArray()));
            }

            // 加速器 / 虚拟网卡 / 代理
            string vpn = VpnAdapters();
            string acc = AccelProcs();
            if (vpn == "未发现" && acc == "未发现") Row(l, "加速器 / 虚拟网卡", "未发现（没有 TAP 虚拟网卡，也没有常见加速器/代理进程）");
            else Row(l, "加速器 / 虚拟网卡", "网卡：" + vpn + " ｜ 进程：" + acc + "　—— 开着加速器/虚拟网卡时，测速与刷线结果可能经过加速通道而失真；直连测试建议关掉");
            int? pe = Util.RegDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable");
            Row(l, "系统代理 (WinINET)", pe == 1 ? ("已启用：" + (Util.RegStr("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyServer") ?? "")) : "未启用（直连）");
            string wh = Util.RunHidden("netsh.exe", "winhttp show proxy", 5000);
            string whOne = wh.Replace("\r", " ").Replace("\n", " ").Trim();
            string whTxt = (wh.IndexOf("Direct access", StringComparison.OrdinalIgnoreCase) >= 0 || wh.IndexOf("直接访问") >= 0 || wh.IndexOf("no proxy", StringComparison.OrdinalIgnoreCase) >= 0) ? "直连（无代理）" : (whOne.Length > 120 ? whOne.Substring(0, 120) : whOne);
            Row(l, "系统代理 (WinHTTP)", whTxt);
            Row(l, "显卡设置建议（只读）", "NVIDIA 控制面板 → 管理 3D 设置：低延迟模式=超高；最大预渲染帧=1；垂直同步=关（开 G-Sync 时按 G-Sync）；电源管理模式=最高性能优先。本工具不代改显卡驱动设置。");

            // 游戏 / 权限
            int pid = Probe.FindGamePid();
            if (pid != 0)
            {
                string p = Probe.FindGamePath();
                Row(l, "燕云十六声", "运行中（PID " + pid + (string.IsNullOrEmpty(p) ? "" : " · " + p) + "）");
            }
            else Row(l, "燕云十六声", "未运行");
            Row(l, "运行身份", Util.IsAdmin() ? "管理员" : "普通用户（刷线与优化项需要管理员权限）");

            return l;
        }

        static string VpnAdapters()
        {
            List<string> l = new List<string>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string d = (ni.Description ?? "") + " " + ni.Name;
                    if (System.Text.RegularExpressions.Regex.IsMatch(d, "TAP|TUN|Wintun|VPN|WireGuard|ZeroTier|OpenVPN|Virtual|V9|VeryKuai|Clash|Meta|utun|GameViewer", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        l.Add(ni.Name + "（" + ni.Description + "，" + (ni.OperationalStatus == OperationalStatus.Up ? "已连接" : "未连接") + "）");
                }
            }
            catch { }
            return l.Count == 0 ? "未发现" : string.Join("；", l.ToArray());
        }

        static string AccelProcs()
        {
            string[] names = new string[] { "leigod", "uu", "uubooster", "xunyou", "xunyouhelper", "netch", "clash", "clash-verge", "v2ray", "v2rayN", "sing-box", "GameViewer", "GameViewerServer", "GameViewerHealthd", "Accelerator", "qyacce", "NetAcc" };
            List<string> l = new List<string>();
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (string.Equals(p.ProcessName, names[i], StringComparison.OrdinalIgnoreCase)) { if (!l.Contains(p.ProcessName)) l.Add(p.ProcessName); break; }
                    }
                }
            }
            catch { }
            return l.Count == 0 ? "未发现" : string.Join("、", l.ToArray());
        }

        public static Dictionary<string, object> PublicIp()
        {
            string j = Util.HttpGet("http://ip-api.com/json/?lang=zh-CN&fields=status,country,regionName,city,isp,query", 3500);
            if (!string.IsNullOrEmpty(j))
            {
                Dictionary<string, object> d = Util.ParseObj(j);
                if (Util.GetS(d, "status", "") == "success")
                {
                    string area = (Util.GetS(d, "country", "") + " " + Util.GetS(d, "regionName", "") + " " + Util.GetS(d, "city", "")).Trim();
                    return Util.Obj("ok", true, "ip", Util.GetS(d, "query", ""), "area", area, "isp", Util.GetS(d, "isp", ""));
                }
            }
            string ip = Util.HttpGet("http://ip.3322.net/", 3000);
            if (!string.IsNullOrEmpty(ip)) return Util.Obj("ok", true, "ip", ip.Trim(), "area", "", "isp", "");
            try
            {
                string t3 = Util.HttpGet("http://myip.ipip.net", 3500);
                if (!string.IsNullOrEmpty(t3))
                {
                    System.Text.RegularExpressions.Match im = System.Text.RegularExpressions.Regex.Match(t3, "([0-9]{1,3}(?:\\.[0-9]{1,3}){3})");
                    if (im.Success)
                    {
                        string area = "";
                        int ci = t3.IndexOf("来自于");
                        if (ci >= 0) area = t3.Substring(ci + 3).Trim().TrimEnd('.', ' ');
                        return Util.Obj("ok", true, "ip", im.Groups[1].Value, "area", area, "isp", "");
                    }
                }
            }
            catch { }
            return Util.Obj("ok", false, "ip", "", "area", "", "isp", "查询失败（网络不可用？）");
        }

        // ---------------- 开机自启 ----------------
        public static string AutostartGet()
        {
            string v = Util.RegStr("HKCU", RunSub, RunValue);
            return v ?? "";
        }
        public static bool AutostartSet(bool on)
        {
            if (on)
            {
                string exe = "";
                try { exe = Process.GetCurrentProcess().MainModule.FileName; } catch { }
                if (string.IsNullOrEmpty(exe)) return false;
                return Util.RegSetStr("HKCU", RunSub, RunValue, "\"" + exe + "\" --min");
            }
            return Util.RegDelete("HKCU", RunSub, RunValue);
        }

        // ---------------- 版本信息 ----------------
        public static Dictionary<string, object> HelloPayload()
        {
            return Util.Obj(
                "version", "1.0.0",
                "admin", Util.IsAdmin(),
                "autostart", AutostartGet(),
                "gapMs", Settings.GetInt("gapMs", 1500),
                "sampleCount", Settings.GetInt("sampleCount", 10),
                "useMemory", Settings.GetBool("useMemory", true),
                "autoStop", Settings.GetBool("autoStop", true),
                "autoWindow", Settings.GetInt("autoWindow", 20),
                "autoMargin", Settings.Get("autoMargin", 0.0),
                "hotkey", Convert.ToString(Settings.Get("hotkeyName", "F7")),
                "hotkeyVk", Settings.GetInt("hotkeyVk", 118),
                "optGuard", Settings.GetBool("optGuard", false),
                "memGuard", Settings.GetBool("memGuard", false),
                "memAlert", Settings.GetBool("memAlert", true),
                "restartRemindMin", Settings.GetInt("restartRemindMin", 120),
                "pin", PinGuard.Payload(),
                "topoHybrid", CoreGuard.DetectCached().hybrid,
                "topoP", CoreGuard.DetectCached().pThreads,
                "topoE", CoreGuard.DetectCached().eThreads,
                "topoLogical", CoreGuard.DetectCached().logical,
                "topoNote", CoreGuard.DetectCached().note,
                "hudOn", Settings.GetBool("hudOn", false),
                "hudRect", Convert.ToString(Settings.Get("hudRect", "")),
                "battleOn", Settings.GetBool("battleOn", false),
                "battleApplied", Convert.ToString(Settings.Get("battleApplied", "")),
                "frameMon", Settings.GetBool("frameMon", false),
                "wgLoose", Settings.Get("wgLoose", 3.0),
                "wgStrong", Settings.Get("wgStrong", 1.5),
                "wgCommit", Settings.Get("wgCommit", 88.0));
        }
    }
}
