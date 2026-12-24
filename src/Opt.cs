using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace LatencyReducer
{
    public class OptItemState
    {
        public string state;   // on | off | na | ro
        public string detail;
    }

    public class OptItem
    {
        public string id;
        public string group;   // net | sys
        public string title;
        public string desc;
        public string level;   // 基础 | 进阶 | 只读
        public Func<OptItemState> check;
        public Func<string> apply;
        public Func<string> revert;
    }

    public static class Opt
    {
        public static List<OptItem> Items = Build();

        // ---------------- 活动网卡 ----------------
        public static List<NetworkInterface> ActiveNics()
        {
            List<NetworkInterface> list = new List<NetworkInterface>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGw = false;
                    foreach (GatewayIPAddressInformation g in props.GatewayAddresses)
                    {
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.ToString().StartsWith("0.")) { hasGw = true; break; }
                    }
                    if (hasGw) list.Add(ni);
                }
            }
            catch { }
            return list;
        }

        // ---------------- 注册表：TCP/IP 接口 ----------------
        const string TcpipIf = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";

        public static List<string> TcpipInterfaceGuids(bool activeOnly)
        {
            List<string> res = new List<string>();
            try
            {
                using (Microsoft.Win32.RegistryKey k = Util.OpenKey("HKLM", TcpipIf, false))
                {
                    if (k == null) return res;
                    foreach (string sub in k.GetSubKeyNames())
                    {
                        using (Microsoft.Win32.RegistryKey s = k.OpenSubKey(sub, false))
                        {
                            if (s == null) continue;
                            bool hasIp = false;
                            object dh = s.GetValue("DhcpIPAddress");
                            if (dh is string && !string.IsNullOrEmpty((string)dh) && (string)dh != "0.0.0.0") hasIp = true;
                            object ipa = s.GetValue("IPAddress");
                            string[] ips = ipa as string[];
                            if (ips != null) { foreach (string ip in ips) if (!string.IsNullOrEmpty(ip) && ip != "0.0.0.0") hasIp = true; }
                            if (!activeOnly || hasIp) res.Add(sub);
                        }
                    }
                }
            }
            catch { }
            return res;
        }

        // ============================================================
        //  清单
        // ============================================================
        static List<OptItem> Build()
        {
            List<OptItem> l = new List<OptItem>();

            // ---------- 网络优化 ----------
            l.Add(new OptItem
            {
                id = "nagle", group = "net", level = "低风险",
                title = "关闭 Nagle 算法（TCPNoDelay / TcpAckFrequency）",
                desc = "让游戏小包立即发送、不再等待延迟确认，常见于降低 FPS / 对战类游戏的输入延迟。重启网卡或重启电脑后生效。",
                check = delegate
                {
                    List<string> guids = TcpipInterfaceGuids(true);
                    if (guids.Count == 0) return new OptItemState { state = "na", detail = "没有找到活动的 TCP/IP 接口" };
                    int on = 0;
                    foreach (string g in guids)
                    {
                        int? a = Util.RegDword("HKLM", TcpipIf + "\\" + g, "TcpAckFrequency");
                        int? b = Util.RegDword("HKLM", TcpipIf + "\\" + g, "TCPNoDelay");
                        if (a == 1 && b == 1) on++;
                    }
                    return new OptItemState { state = on == guids.Count ? "on" : "off", detail = on + " / " + guids.Count + " 个活动接口已设置 TcpNoDelay=1、TcpAckFrequency=1" };
                },
                apply = delegate
                {
                    List<string> guids = TcpipInterfaceGuids(true);
                    int n = 0;
                    foreach (string g in guids)
                    {
                        bool ok = Util.RegSetDword("HKLM", TcpipIf + "\\" + g, "TcpAckFrequency", 1);
                        ok = Util.RegSetDword("HKLM", TcpipIf + "\\" + g, "TCPNoDelay", 1) && ok;
                        Util.RegSetDword("HKLM", TcpipIf + "\\" + g, "TcpDelAckTicks", 0);
                        if (ok) n++;
                    }
                    return "已为 " + n + " 个活动接口写入 TCPNoDelay=1 / TcpAckFrequency=1（重启网卡或重启电脑后生效）";
                },
                revert = delegate
                {
                    int n = 0;
                    foreach (string g in TcpipInterfaceGuids(false))
                    {
                        int? a = Util.RegDword("HKLM", TcpipIf + "\\" + g, "TcpAckFrequency");
                        int? b = Util.RegDword("HKLM", TcpipIf + "\\" + g, "TCPNoDelay");
                        if (a != null) { Util.RegDelete("HKLM", TcpipIf + "\\" + g, "TcpAckFrequency"); n++; }
                        if (b != null) { Util.RegDelete("HKLM", TcpipIf + "\\" + g, "TCPNoDelay"); }
                        int? c = Util.RegDword("HKLM", TcpipIf + "\\" + g, "TcpDelAckTicks");
                        if (c != null) Util.RegDelete("HKLM", TcpipIf + "\\" + g, "TcpDelAckTicks");
                    }
                    return "已移除 TCP 延迟微调值（" + n + " 个接口）";
                }
            });

            l.Add(new OptItem
            {
                id = "rsc", group = "net", level = "低风险",
                title = "关闭网卡接收段合并（RSC）",
                desc = "网卡把多个小包合成大包再交给系统，会带来额外的聚合延迟。关闭后包处理更即时。",
                check = delegate
                {
                    string ps = "$r=@(Get-NetAdapterRsc -ErrorAction SilentlyContinue); if($r.Count -eq 0){'NA'}else{ $on=@($r | Where-Object { $_.IPv4Enabled -or $_.IPv6Enabled }); ''+$on.Count+'/'+$r.Count }";
                    string o = Util.Ps(ps, 8000).Trim();
                    if (o.IndexOf("NA") >= 0 || o.Length == 0) return new OptItemState { state = "na", detail = "系统不支持查询 RSC 状态" };
                    string[] p = o.Split('/');
                    if (p.Length == 2 && p[0].Trim() == "0") return new OptItemState { state = "on", detail = "接收段合并已关闭（" + p[0].Trim() + "/" + p[1].Trim() + " 个网卡开启）" };
                    return new OptItemState { state = "off", detail = "仍有网卡开启 RSC（" + o + "）" };
                },
                apply = delegate
                {
                    string o = Util.Ps("Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Up' } | Disable-NetAdapterRsc -IPv4 -IPv6 -ErrorAction SilentlyContinue -Confirm:$false; 'OK'", 12000);
                    return "已对活动物理网卡关闭接收段合并（RSC）" + (o.IndexOf("OK") >= 0 ? "" : "：" + o);
                },
                revert = delegate
                {
                    Util.Ps("Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Enable-NetAdapterRsc -IPv4 -IPv6 -ErrorAction SilentlyContinue -Confirm:$false; 'OK'", 12000);
                    return "已恢复活动物理网卡的接收段合并（RSC）";
                }
            });

            l.Add(new OptItem
            {
                id = "deliveryopt", group = "net", level = "低风险",
                title = "关闭传递优化 P2P 上传",
                desc = "Windows 更新会用你的上行带宽给别的电脑传更新包，打游戏时表现为延迟抖动。关闭后只走 HTTP、不再做 P2P 上传。",
                check = delegate
                {
                    int? v = Util.RegDword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode");
                    if (v == 0) return new OptItemState { state = "on", detail = "DODownloadMode = 0（仅 HTTP，无 P2P 上传）" };
                    if (v == null) return new OptItemState { state = "off", detail = "未配置（Windows 默认允许 P2P 上传）" };
                    return new OptItemState { state = "off", detail = "DODownloadMode = " + v };
                },
                apply = delegate
                {
                    Util.RegSetDword("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0);
                    return "已关闭传递优化 P2P 上传（DODownloadMode = 0）";
                },
                revert = delegate
                {
                    Util.RegDelete("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode");
                    return "已恢复传递优化默认设置";
                }
            });

            l.Add(new OptItem
            {
                id = "diagtrack", group = "net", level = "低风险",
                title = "停用诊断遥测服务（DiagTrack）",
                desc = "「连接用户体验和遥测」服务会在后台上报诊断数据并占用少量网络/磁盘。停用不影响正常使用。",
                check = delegate
                {
                    int? st = Util.RegDword("HKLM", @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start");
                    if (st == 4) return new OptItemState { state = "on", detail = "DiagTrack 启动类型：已禁用" };
                    string t = st == null ? "未知" : (st == 2 ? "自动" : (st == 3 ? "手动" : st.ToString()));
                    return new OptItemState { state = "off", detail = "DiagTrack 启动类型：" + t };
                },
                apply = delegate
                {
                    Util.RunHidden("sc.exe", "stop DiagTrack", 6000);
                    Util.RegSetDword("HKLM", @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4);
                    return "已停用 DiagTrack（诊断遥测）服务";
                },
                revert = delegate
                {
                    Util.RegSetDword("HKLM", @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 2);
                    Util.RunHidden("sc.exe", "start DiagTrack", 6000);
                    return "已恢复 DiagTrack 为自动启动";
                }
            });

            l.Add(new OptItem
            {
                id = "fastdns", group = "net", level = "中风险",
                title = "固定实测最快 DNS（先测速，再固定）",
                desc = "先对本机实测多个公共 DNS 的解析耗时，把域名解析服务器固定成最快的那台。只影响域名解析（登录、切服、点开商城），不影响游戏内延迟。检测到校园网 / 单位网会自动跳过，避免门户认证掉线。本项不进一键，需要单独点「应用」。",
                check = delegate
                {
                    List<NetworkInterface> nics = ActiveNics();
                    if (nics.Count == 0) return new OptItemState { state = "na", detail = "没有找到活动网卡" };
                    string campus = DnsBench.CampusReason();
                    if (campus.Length > 0) return new OptItemState { state = "na", detail = "检测到单位 / 校园网环境（" + campus + "），已自动跳过（避免门户认证掉线）" };
                    List<string> cur = new List<string>();
                    foreach (NetworkInterface ni in nics)
                    {
                        foreach (IPAddress a in ni.GetIPProperties().DnsAddresses)
                        {
                            if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                            string s = a.ToString();
                            if (!cur.Contains(s)) cur.Add(s);
                        }
                    }
                    string curTxt = cur.Count == 0 ? "（未获取到）" : string.Join(", ", cur.ToArray());
                    string bestIp = Convert.ToString(Settings.Get("dnsBestIp", ""));
                    double bestMs = 0;
                    try { bestMs = Convert.ToDouble(Settings.Get("dnsBestMs", 0)); } catch { }
                    string ts = Convert.ToString(Settings.Get("dnsBenchTs", ""));
                    if (bestIp.Length > 0 && cur.Count > 0 && cur[0] == bestIp)
                        return new OptItemState { state = "on", detail = "已固定实测最快 DNS：" + bestIp + "（平均 " + bestMs.ToString("0.0") + " ms" + (ts.Length > 0 ? "，" + ts + " 实测" : "") + "）" };
                    string d = "当前 DNS：" + curTxt;
                    if (bestIp.Length > 0) d += " · 上次实测最快：" + bestIp + "（" + bestMs.ToString("0.0") + " ms" + (ts.Length > 0 ? "，" + ts + " 实测" : "") + "）";
                    else d += " · 尚未实测（点「应用」会先测速再固定）";
                    return new OptItemState { state = "off", detail = d };
                },
                apply = delegate
                {
                    string campus = DnsBench.CampusReason();
                    if (campus.Length > 0) return "检测到单位 / 校园网环境（" + campus + "），已跳过（避免门户认证掉线）";
                    List<NetworkInterface> nics = ActiveNics();
                    if (nics.Count == 0) return "没有找到活动网卡，未做修改";
                    string bestIp;
                    double bestMs;
                    List<DnsSrv> res = DnsBench.Run(out bestIp, out bestMs);
                    try { Ui.Send("dnsbench", DnsBench.Payload(res, bestIp, bestMs)); } catch { }
                    if (bestIp.Length == 0) return "DNS 实测失败：所有公共 DNS 都未能响应（检查网络后重试）";
                    string second = "";
                    for (int i = 0; i < res.Count; i++)
                    {
                        if (res[i].avg >= 0 && res[i].ip != bestIp) { second = res[i].ip; break; }
                    }
                    try
                    {
                        if (!File.Exists(AppPaths.FastDnsBackupFile))
                        {
                            Dictionary<string, object> bak = new Dictionary<string, object>();
                            foreach (NetworkInterface ni in nics)
                            {
                                List<string> dns = new List<string>();
                                foreach (IPAddress a in ni.GetIPProperties().DnsAddresses)
                                    if (a.AddressFamily == AddressFamily.InterNetwork) dns.Add(a.ToString());
                                bak[ni.Name] = dns;
                            }
                            File.WriteAllText(AppPaths.FastDnsBackupFile, Util.Js.Serialize(bak), Encoding.UTF8);
                        }
                    }
                    catch { }
                    int ok = 0;
                    foreach (NetworkInterface ni in nics)
                    {
                        string a1 = Util.RunHidden("netsh.exe", "interface ipv4 set dnsservers name=\"" + ni.Name + "\" static " + bestIp + " primary", 6000);
                        if (second.Length > 0) Util.RunHidden("netsh.exe", "interface ipv4 add dnsservers name=\"" + ni.Name + "\" " + second + " index=2", 6000);
                        L.Write("FastDNS set " + ni.Name + " -> " + bestIp + " | " + a1);
                        if (a1.IndexOf("ERR", StringComparison.OrdinalIgnoreCase) < 0) ok++;
                    }
                    Util.RunHidden("ipconfig.exe", "/flushdns", 5000);
                    return "实测最快 DNS：" + bestIp + "（平均 " + bestMs.ToString("0.0") + " ms）已固定到 " + ok + " 个活动网卡" + (second.Length > 0 ? "，备选 " + second : "");
                },
                revert = delegate
                {
                    Dictionary<string, object> bak = null;
                    try { if (File.Exists(AppPaths.FastDnsBackupFile)) bak = Util.ParseObj(File.ReadAllText(AppPaths.FastDnsBackupFile, Encoding.UTF8)); } catch { }
                    List<NetworkInterface> nics = ActiveNics();
                    foreach (NetworkInterface ni in nics)
                    {
                        string[] old = null;
                        if (bak != null && bak.ContainsKey(ni.Name))
                        {
                            object[] arr = bak[ni.Name] as object[];
                            if (arr != null && arr.Length > 0)
                            {
                                old = new string[arr.Length];
                                for (int i = 0; i < arr.Length; i++) old[i] = Convert.ToString(arr[i]);
                            }
                        }
                        if (old != null && old.Length > 0)
                        {
                            Util.RunHidden("netsh.exe", "interface ipv4 set dnsservers name=\"" + ni.Name + "\" static " + old[0] + " primary", 6000);
                            for (int i = 1; i < old.Length; i++)
                                Util.RunHidden("netsh.exe", "interface ipv4 add dnsservers name=\"" + ni.Name + "\" " + old[i] + " index=" + (i + 1), 6000);
                        }
                        else
                        {
                            Util.RunHidden("netsh.exe", "interface ipv4 set dnsservers name=\"" + ni.Name + "\" source=dhcp", 6000);
                        }
                    }
                    Util.RunHidden("ipconfig.exe", "/flushdns", 5000);
                    return "已恢复原来的 DNS 设置";
                }
            });

            l.Add(new OptItem
            {
                id = "dscp", group = "net", level = "中风险",
                title = "游戏流量 DSCP 高优先标记（Windows QoS 策略）",
                desc = "给 yysls.exe 的流量打上 DSCP 46（高优先）标记。只在路由器 / 运营商真的按 DSCP 排队时才有收益，多数家庭网络下不起作用，但没有害处。本项不进一键。",
                check = delegate
                {
                    string v = Util.RegStr("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\QoS\LatencyReducer_yysls", "DSCPValue");
                    if (v == "46") return new OptItemState { state = "on", detail = "QoS 策略 LatencyReducer_yysls 已存在：Application = yysls.exe，DSCPValue = 46" };
                    return new OptItemState { state = "off", detail = "未设置 QoS DSCP 标记" };
                },
                apply = delegate
                {
                    string sub = @"SOFTWARE\Policies\Microsoft\Windows\QoS\LatencyReducer_yysls";
                    bool ok = Util.RegSetStr("HKLM", sub, "Version", "1");
                    ok = Util.RegSetStr("HKLM", sub, "Application", "yysls.exe") && ok;
                    Util.RegSetStr("HKLM", sub, "Protocol", "*");
                    Util.RegSetStr("HKLM", sub, "LocalPort", "*");
                    Util.RegSetStr("HKLM", sub, "RemotePort", "*");
                    Util.RegSetStr("HKLM", sub, "LocalIP", "*");
                    Util.RegSetStr("HKLM", sub, "RemoteIP", "*");
                    Util.RegSetStr("HKLM", sub, "DSCPValue", "46");
                    ok = Util.RegSetStr("HKLM", sub, "ThrottleRate", "-1") && ok;
                    if (!ok) return "写入 QoS 策略失败（需要管理员权限）";
                    return "已添加 QoS 策略：yysls.exe 流量标记 DSCP 46（高优先）。仅当路由器/运营商按 DSCP 排队时才有效";
                },
                revert = delegate
                {
                    Util.RegDeleteTree("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\QoS", "LatencyReducer_yysls");
                    return "已移除 QoS DSCP 策略（LatencyReducer_yysls）";
                }
            });

            l.Add(new OptItem
            {
                id = "mmcss", group = "net", level = "低风险",
                title = "关闭网络节流 + MMCSS 优先给游戏（NetworkThrottlingIndex / SystemResponsiveness）",
                desc = "关闭 Windows 多媒体网络节流（NetworkThrottlingIndex=0xFFFFFFFF），并把 MMCSS 预留给系统任务的 CPU 从默认 20% 降到 0（SystemResponsiveness=0），让游戏/音频/输入线程获得更高调度优先级。经典低风险项，重启后完全生效，可回滚。",
                check = delegate
                {
                    int? nti = Util.RegDword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex");
                    int? sr = Util.RegDword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness");
                    bool on = nti == -1 && sr == 0;
                    string d1 = nti == null ? "默认(10)" : (nti == -1 ? "0xFFFFFFFF(已关节流)" : nti.ToString());
                    string d2 = sr == null ? "默认(20)" : sr.ToString();
                    return new OptItemState { state = on ? "on" : "off", detail = "NetworkThrottlingIndex = " + d1 + "；SystemResponsiveness = " + d2 };
                },
                apply = delegate
                {
                    Util.RegSetDword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF));
                    Util.RegSetDword("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness", 0);
                    return "已关闭网络节流并把 MMCSS 预留降为 0（重启后完全生效）";
                },
                revert = delegate
                {
                    Util.RegDelete("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex");
                    Util.RegDelete("HKLM", @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "SystemResponsiveness");
                    return "已恢复默认（网络节流 10 / SystemResponsiveness 20）";
                }
            });

            l.Add(new OptItem
            {
                id = "niclatency", group = "net", level = "低风险",
                title = "网卡低延迟开关（关数据包合并 / MIMO 节能 / 中断节流 / 节能以太网）",
                desc = "针对活动物理网卡（Wi-Fi / 有线）的高级属性：关闭「数据包合并 Packet Coalescing」（攒包会加延迟）、MIMO 节能模式改为无 SMPS、关闭中断节流与节能以太网（驱动有才显示）。改动前逐项备份原值，可回滚。",
                check = delegate
                {
                    string o = Util.Ps(NicCheckPs, 15000).Trim();
                    if (o.Length == 0 || o.IndexOf("NA") == 0) return new OptItemState { state = "na", detail = "没有可调的活动物理网卡，或驱动未暴露这些属性" };
                    int bar = o.IndexOf('|');
                    string head = bar > 0 ? o.Substring(0, bar).Trim() : o;
                    string det = bar > 0 ? o.Substring(bar + 1).Trim() : "";
                    string[] hp = head.Split('/');
                    if (hp.Length == 2 && hp[0].Trim() == "0") return new OptItemState { state = "on", detail = "网卡的攒包 / 节能项已全部关闭（0/" + hp[1].Trim() + " 项开启）" };
                    return new OptItemState { state = "off", detail = "仍有 " + head + " 项开启：" + det };
                },
                apply = delegate
                {
                    string ps = NicApplyPs.Replace("{{BK}}", AppPaths.NicBackupFile);
                    string o = Util.Ps(ps, 25000).Trim();
                    L.Write("niclatency apply -> " + o);
                    string ch = "0";
                    int ci = o.IndexOf("CHANGED=");
                    if (ci >= 0) { ch = o.Substring(ci + 8).Trim(); }
                    return "已处理网卡低延迟属性（本次改动 " + ch + " 项；原值已备份，可回滚）。断开重连 Wi-Fi 或重启网卡后生效";
                },
                revert = delegate
                {
                    string ps = NicRevertPs.Replace("{{BK}}", AppPaths.NicBackupFile);
                    string o = Util.Ps(ps, 25000).Trim();
                    if (o.IndexOf("REVERTED") >= 0) return "已把网卡高级属性恢复到改动前的原值（断开重连 Wi-Fi 或重启网卡后生效）";
                    return "没有找到备份（可能本来就没改过），无需回滚";
                }
            });

            // ---------- 系统优化 ----------
            l.Add(new OptItem
            {
                id = "hags", group = "sys", level = "低风险",
                title = "开启硬件加速 GPU 计划（HAGS）",
                desc = "把 GPU 调度交给硬件而不是系统内核，降低部分显卡的帧时间抖动。需要重启电脑生效。",
                check = delegate
                {
                    int? v = Util.RegDword("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
                    if (v == 2) return new OptItemState { state = "on", detail = "HwSchMode = 2（已开启）" };
                    if (v == null) return new OptItemState { state = "off", detail = "未配置（系统默认：关）" };
                    return new OptItemState { state = "off", detail = "HwSchMode = " + v + "（已关闭）" };
                },
                apply = delegate
                {
                    Util.RegSetDword("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2);
                    return "已开启硬件加速 GPU 计划（HwSchMode = 2），重启电脑后生效";
                },
                revert = delegate
                {
                    Util.RegDelete("HKLM", @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode");
                    return "已恢复硬件加速 GPU 计划为系统默认，重启电脑后生效";
                }
            });

            l.Add(new OptItem
            {
                id = "gamedvr", group = "sys", level = "低风险",
                title = "关闭 Game Bar 后台录制（GameDVR）",
                desc = "系统自带的后台录制会持续占用 GPU 编码与磁盘写入，关掉能减少帧时间毛刺。",
                check = delegate
                {
                    int? a = Util.RegDword("HKCU", @"System\GameConfigStore", "GameDVR_Enabled");
                    int? b = Util.RegDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
                    string d = "GameDVR_Enabled = " + (a == null ? "未设置" : a.ToString()) + "，AppCaptureEnabled = " + (b == null ? "未设置" : b.ToString());
                    return new OptItemState { state = (a == 0 && b == 0) ? "on" : "off", detail = d };
                },
                apply = delegate
                {
                    Util.RegSetDword("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", 0);
                    Util.RegSetDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0);
                    return "已关闭 Game Bar 后台录制";
                },
                revert = delegate
                {
                    Util.RegDelete("HKCU", @"System\GameConfigStore", "GameDVR_Enabled");
                    Util.RegDelete("HKCU", @"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled");
                    return "已恢复 Game Bar 后台录制为系统默认";
                }
            });

            l.Add(new OptItem
            {
                id = "gamemode", group = "sys", level = "低风险",
                title = "开启 Windows 游戏模式",
                desc = "游戏运行时系统会暂停部分后台更新/驱动安装，把 CPU 与 GPU 优先让给游戏。",
                check = delegate
                {
                    int? v = Util.RegDword("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
                    if (v == 1) return new OptItemState { state = "on", detail = "AutoGameModeEnabled = 1（已开启）" };
                    return new OptItemState { state = "off", detail = v == null ? "未设置（默认开启）" : "AutoGameModeEnabled = " + v };
                },
                apply = delegate
                {
                    Util.RegSetDword("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
                    Util.RegSetDword("HKCU", @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1);
                    return "已开启 Windows 游戏模式";
                },
                revert = delegate
                {
                    Util.RegDelete("HKCU", @"Software\Microsoft\GameBar", "AutoGameModeEnabled");
                    Util.RegDelete("HKCU", @"Software\Microsoft\GameBar", "AllowAutoGameMode");
                    return "已恢复游戏模式为系统默认";
                }
            });

            l.Add(new OptItem
            {
                id = "powerplan", group = "sys", level = "低风险",
                title = "电源计划切换为「高性能」",
                desc = "避免 CPU 频率被节能策略压低；游戏中减少降频造成的掉帧与延迟抖动。",
                check = delegate
                {
                    string o = Util.RunHidden("powercfg.exe", "/getactivescheme", 5000);
                    bool on = o.IndexOf("8c5e7fda", StringComparison.OrdinalIgnoreCase) >= 0 || o.IndexOf("e9a42b02", StringComparison.OrdinalIgnoreCase) >= 0;
                    string name = "";
                    int lp = o.IndexOf('('), rp = o.LastIndexOf(')');
                    if (lp >= 0 && rp > lp) name = o.Substring(lp + 1, rp - lp - 1).Trim();
                    if (name.Length == 0)
                    {
                        int c = o.LastIndexOf(':');
                        if (c >= 0) name = o.Substring(c + 1).Trim();
                    }
                    if (name.Length == 0) name = "未知";
                    return new OptItemState { state = on ? "on" : "off", detail = "当前电源计划：" + name };
                },
                apply = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", 5000);
                    string o = Util.RunHidden("powercfg.exe", "/getactivescheme", 5000);
                    if (o.IndexOf("8c5e7fda", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        Util.RunHidden("powercfg.exe", "/setactive e9a42b02-d5df-448d-aa00-03f14749eb61", 5000);
                        o = Util.RunHidden("powercfg.exe", "/getactivescheme", 5000);
                    }
                    if (o.IndexOf("8c5e7fda", StringComparison.OrdinalIgnoreCase) >= 0 || o.IndexOf("e9a42b02", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "已切换到高性能电源计划";
                    return "切换失败（此电脑可能没有「高性能」计划，可到 控制面板 → 电源选项 手动创建）";
                },
                revert = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setactive 381b4222-f694-41f0-9685-ff5bb260df2e", 5000);
                    return "已切回「平衡」电源计划";
                }
            });

            l.Add(new OptItem
            {
                id = "fso", group = "sys", level = "中风险",
                title = "关闭燕云十六声的全屏优化",
                desc = "让游戏走真正的独占全屏渲染路径，可能降低一帧左右的排队延迟。需要先启动一次游戏以便定位安装路径。",
                check = delegate
                {
                    string path = Probe.FindGamePath();
                    if (string.IsNullOrEmpty(path)) return new OptItemState { state = "na", detail = "需先启动一次游戏（用于定位 yysls.exe 的安装路径）" };
                    string v = Util.RegStr("HKCU", @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", path);
                    bool on = v != null && v.IndexOf("DISABLEDXMAXIMIZEDWINDOWEDMODE", StringComparison.OrdinalIgnoreCase) >= 0;
                    return new OptItemState { state = on ? "on" : "off", detail = on ? ("已对 " + path + " 关闭全屏优化") : ("未设置：" + path) };
                },
                apply = delegate
                {
                    string path = Probe.FindGamePath();
                    if (string.IsNullOrEmpty(path)) return "未找到游戏进程，请先启动游戏再试";
                    Util.RegSetStr("HKCU", @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", path, "~ DISABLEDXMAXIMIZEDWINDOWEDMODE");
                    return "已为游戏关闭全屏优化（下次启动游戏生效）";
                },
                revert = delegate
                {
                    string path = Probe.FindGamePath();
                    if (!string.IsNullOrEmpty(path)) Util.RegDelete("HKCU", @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers", path);
                    return "已恢复游戏的全屏优化设置";
                }
            });

            l.Add(new OptItem
            {
                id = "guard", group = "sys", level = "中风险",
                title = "游戏优先级守护",
                desc = "开启后，只要燕云十六声在运行，就把它进程的优先级提升为「高」，减少被后台任务抢占 CPU 的机会。",
                check = delegate
                {
                    bool on = Settings.GetBool("guard", false);
                    return new OptItemState { state = on ? "on" : "off", detail = on ? "守护运行中（每 5 秒检查一次 yysls 进程）" : "未开启" };
                },
                apply = delegate
                {
                    Settings.Set("guard", true);
                    Guard.Start();
                    return "已开启游戏优先级守护";
                },
                revert = delegate
                {
                    Settings.Set("guard", false);
                    Guard.Stop();
                    return "已关闭游戏优先级守护";
                }
            });

            l.Add(new OptItem
            {
                id = "cpumins", group = "sys", level = "中风险",
                title = "接通电源时处理器最小状态 100%（不让频率降档）",
                desc = "把电源计划里的「处理器最小状态」从默认 5% 拉到 100%，频率不再降档，帧时间更稳；代价是功耗与温度上升（笔记本用电池时不要开）。重启或重新登录后生效。",
                check = delegate
                {
                    int v = PowerReadAc("sub_processor", "PROCTHROTTLEMIN");
                    if (v < 0) return new OptItemState { state = "na", detail = "读取电源设置失败" };
                    if (v == 100) return new OptItemState { state = "on", detail = "接通电源时处理器最小状态 = 100%" };
                    return new OptItemState { state = "off", detail = "接通电源时处理器最小状态 = " + v + "%（默认 5%）" };
                },
                apply = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current sub_processor PROCTHROTTLEMIN 100", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已把接通电源时的处理器最小状态设为 100%（功耗/温度会上升）";
                },
                revert = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current sub_processor PROCTHROTTLEMIN 5", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已恢复处理器最小状态为默认 5%";
                }
            });

            l.Add(new OptItem
            {
                id = "usbselective", group = "sys", level = "中风险",
                title = "关闭 USB 选择性暂停",
                desc = "避免 USB 设备（鼠标/键盘/耳机/外设接收器）被电源管理挂起省电，减少偶发的外设间隔卡顿与延迟尖峰。重启或重新登录后生效。",
                check = delegate
                {
                    int v = PowerReadAc("2a737441-1930-4402-8d77-b2bebba308a3", "48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
                    if (v < 0) return new OptItemState { state = "na", detail = "读取电源设置失败" };
                    if (v == 0) return new OptItemState { state = "on", detail = "USB 选择性暂停：已禁用（接通电源）" };
                    return new OptItemState { state = "off", detail = "USB 选择性暂停：已启用（接通电源，默认）" };
                },
                apply = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 0", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已关闭 USB 选择性暂停（接通电源）";
                },
                revert = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 1", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已恢复 USB 选择性暂停为默认（启用）";
                }
            });

            l.Add(new OptItem
            {
                id = "pcieaspm", group = "sys", level = "中风险",
                title = "关闭 PCIe 链接状态电源管理（ASPM）",
                desc = "不让 PCIe 链路进入低功耗状态，避免显卡/网卡链路唤醒带来的微延迟与首帧卡顿。接通电源时生效，可回滚；老旧/兼容性差的平台如出现异常请回滚。",
                check = delegate
                {
                    int v = PowerReadAc("501a4d13-42af-4429-9fd1-a8218c268e20", "ee12f906-d277-404b-b6da-e5fa1a576df5");
                    if (v < 0) return new OptItemState { state = "na", detail = "读取电源设置失败" };
                    if (v == 0) return new OptItemState { state = "on", detail = "PCIe 链接状态电源管理：已关闭（接通电源）" };
                    return new OptItemState { state = "off", detail = "PCIe 链接状态电源管理 = " + (v == 1 ? "中等节能" : (v == 2 ? "最大节能" : v.ToString())) + "（默认）" };
                },
                apply = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current 501a4d13-42af-4429-9fd1-a8218c268e20 ee12f906-d277-404b-b6da-e5fa1a576df5 0", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已关闭 PCIe 链接状态电源管理（接通电源）";
                },
                revert = delegate
                {
                    Util.RunHidden("powercfg.exe", "/setacvalueindex scheme_current 501a4d13-42af-4429-9fd1-a8218c268e20 ee12f906-d277-404b-b6da-e5fa1a576df5 1", 6000);
                    Util.RunHidden("powercfg.exe", "/setactive scheme_current", 5000);
                    return "已恢复 PCIe 链接状态电源管理为默认（中等节能）";
                }
            });

            l.Add(new OptItem
            {
                id = "coreguard", group = "sys", level = "中风险",
                title = "核心守护：把游戏绑到大核（P 核）",
                desc = "按大小核拓扑（Windows 把大核线程排在前面：P = 逻辑数 − 核心数）：游戏运行时自动把 yysls 限定在大核上；只改游戏自己，不动任何其它程序。游戏退出或关闭本项时恢复原样；非大小核 CPU 自动不绑核。若出现异常可随时关闭恢复。",
                check = delegate
                {
                    bool on = Settings.GetBool("coreGuard", false);
                    CoreGuard.Topo t = CoreGuard.DetectCached();
                    return new OptItemState { state = on ? "on" : "off", detail = (on ? "守护运行中：" : "未开启。") + t.note };
                },
                apply = delegate
                {
                    Settings.Set("coreGuard", true);
                    CoreGuard.Start();
                    return "已开启核心守护：" + CoreGuard.DetectCached().note;
                },
                revert = delegate
                {
                    Settings.Set("coreGuard", false);
                    CoreGuard.Stop();
                    return "已关闭核心守护，并恢复游戏原来的核心分配";
                }
            });

            // ---------- 只读项 ----------
            l.Add(new OptItem
            {
                id = "pagefile", group = "sys", level = "中风险",
                title = "页面文件扩大到 48~64 GB（虚拟内存兜底，防内存不足闪退）",
                desc = "燕云长时间游玩时提交内存会越涨越高（实测 2 小时约 22 GB 提交，系统提交已到 50/65 GB 上限附近）。扩大页面文件能提高系统提交上限，避免「内存不足」卡死/闪退。它不是修复泄漏，只是兜底；重启电脑后生效。",
                check = delegate
                {
                    string[] pf = Util.RegMulti("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "PagingFiles");
                    string first = pf != null && pf.Length > 0 ? pf[0] : "";
                    int maxMb = 0;
                    if (first.Length > 0)
                    {
                        string[] parts = first.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 3) int.TryParse(parts[2], out maxMb);
                    }
                    if (maxMb >= 65536) return new OptItemState { state = "on", detail = "当前：" + first + "（已扩容到 64 GB 上限）" };
                    string d = first.Length > 0 ? ("当前：" + first + "（上限 " + (maxMb / 1024) + " GB）") : "当前：未读取到页面文件配置";
                    return new OptItemState { state = "off", detail = d };
                },
                apply = delegate
                {
                    string[] pf = Util.RegMulti("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "PagingFiles");
                    string first = pf != null && pf.Length > 0 ? pf[0] : @"C:\pagefile.sys 32768 32768";
                    Settings.Set("pagefilePrev", first);
                    string ps = "$ErrorActionPreference='SilentlyContinue'; $cs=Get-CimInstance Win32_ComputerSystem; if($cs.AutomaticManagedPagefile){ Set-CimInstance -InputObject $cs -Property @{AutomaticManagedPagefile=$false} }; $pf=Get-CimInstance Win32_PageFileSetting; if($pf){ Set-CimInstance -InputObject $pf -Property @{InitialSize=49152; MaximumSize=65536} } else { New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{Name='C:\\pagefile.sys'; InitialSize=49152; MaximumSize=65536} }; 'OK'";
                    string o = Util.Ps(ps, 20000);
                    if (o.IndexOf("OK") >= 0) return "已把页面文件设为 48 GB 初始 / 64 GB 最大（原：" + first + "），重启电脑后生效";
                    return "设置页面文件失败：" + o.Replace("\r", " ").Replace("\n", " ");
                },
                revert = delegate
                {
                    string prev = Convert.ToString(Settings.Get("pagefilePrev", ""));
                    int ini = 32768; int max = 32768;
                    string[] parts = prev.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3) { int.TryParse(parts[1], out ini); int.TryParse(parts[2], out max); }
                    string ps = "$ErrorActionPreference='SilentlyContinue'; $pf=Get-CimInstance Win32_PageFileSetting; if($pf){ Set-CimInstance -InputObject $pf -Property @{InitialSize=" + ini + "; MaximumSize=" + max + "} }; 'OK'";
                    Util.Ps(ps, 20000);
                    return "已恢复页面文件为原来的大小（" + ini + " / " + max + " MB），重启后生效";
                }
            });

            l.Add(new OptItem
            {
                id = "ro_pagefile", group = "sys", level = "只读",
                title = "页面文件（虚拟内存）",
                desc = "只读展示：页面文件大小影响内存吃紧时是否卡顿，想改请在 系统属性 → 高级 → 性能设置 里调整。",
                check = delegate
                {
                    string[] pf = Util.RegMulti("HKLM", @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "PagingFiles");
                    string txt = pf == null || pf.Length == 0 ? "未配置" : string.Join("；", pf);
                    Native.MEMORYSTATUSEX ms = Native.MemStatus();
                    double usedGb = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                    double totGb = ms.ullTotalPageFile / 1073741824.0;
                    return new OptItemState { state = "ro", detail = txt + "（当前已提交 " + usedGb.ToString("0.0") + " / " + totGb.ToString("0.0") + " GB）" };
                }
            });

            l.Add(new OptItem
            {
                id = "ro_clock", group = "sys", level = "只读",
                title = "系统时钟源（useplatformclock / 动态 tick）",
                desc = "只读展示：修改 BCD 需要重启且各平台收益不一，本工具不替你改动。",
                check = delegate
                {
                    string bcd = Util.RunHidden("bcdedit.exe", "/enum {current}", 5000);
                    if (bcd.IndexOf("拒绝") >= 0 || bcd.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0)
                        return new OptItemState { state = "ro", detail = "需要以管理员身份运行才能读取启动配置（bcdedit）" };
                    string pc = BcdLine(bcd, "useplatformclock");
                    string dt = BcdLine(bcd, "disabledynamictick");
                    return new OptItemState { state = "ro", detail = "useplatformclock：" + pc + "；disabledynamictick：" + dt };
                }
            });

            return l;
        }

        static string BcdLine(string bcd, string key)
        {
            if (string.IsNullOrEmpty(bcd)) return "读取失败";
            string[] lines = bcd.Replace("\r", "").Split('\n');
            foreach (string ln in lines)
            {
                string s = ln.Trim();
                if (s.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    string rest = s.Substring(key.Length).Trim();
                    if (rest.Length == 0) return "未设置（默认）";
                    return rest;
                }
            }
            return "未设置（默认）";
        }

        // ---- 网卡高级属性低延迟开关（PowerShell 脚本，用 RegistryKeyword 避免中英文本地化差异） ----
        const string NicCheckPs = "$kw=@('*PacketCoalescing','*InterruptModeration','*EEE','EnableGreenEthernet'); $on=@(); $tot=0; foreach($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object {$_.Status -eq 'Up'})){ foreach($k in $kw){ $p=(Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword $k -ErrorAction SilentlyContinue | Select-Object -First 1); if($p){ $tot++; if([string]$p.RegistryValue -ne '0'){ $on+=($a.Name+' '+$k+'='+$p.DisplayValue) } } }; $p=(Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword 'MIMOPowerSaveMode' -ErrorAction SilentlyContinue | Select-Object -First 1); if($p){ $tot++; if([string]$p.DisplayValue -match '自动|Auto|静态|Static'){ $on+=($a.Name+' MIMO='+$p.DisplayValue) } } }; if($tot -eq 0){'NA'}else{ [string]$on.Count+'/'+$tot+'|'+($on -join '; ') }";
        const string NicApplyPs = "$bk='{{BK}}'; $kw=@('*PacketCoalescing','*InterruptModeration','*EEE','EnableGreenEthernet'); $n=0; $lines=@(); foreach($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object {$_.Status -eq 'Up'})){ foreach($k in $kw){ $p=(Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword $k -ErrorAction SilentlyContinue | Select-Object -First 1); if($p){ $lines+=($a.Name+'|'+$k+'|'+[string]$p.RegistryValue); if([string]$p.RegistryValue -ne '0'){ Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword $k -RegistryValue 0 -NoRestart -ErrorAction SilentlyContinue -Confirm:$false; $n++ } } }; $p=(Get-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword 'MIMOPowerSaveMode' -ErrorAction SilentlyContinue | Select-Object -First 1); if($p){ $lines+=($a.Name+'|MIMOPowerSaveMode|'+[string]$p.RegistryValue); $vals=@($p.ValidDisplayValues); $target=''; for($i=0;$i -lt $vals.Count;$i++){ $d=[string]$vals[$i]; if($d -match 'SMPS' -and $d -match '^(无|No|Disable|关闭)'){ $target=$d; break } }; if($target -ne '' -and [string]$p.DisplayValue -ne $target){ Set-NetAdapterAdvancedProperty -Name $a.Name -RegistryKeyword 'MIMOPowerSaveMode' -DisplayValue $target -NoRestart -ErrorAction SilentlyContinue -Confirm:$false; $n++ } } }; if(-not (Test-Path $bk)){ $lines | Set-Content -Path $bk -Encoding UTF8 }; 'CHANGED='+$n";
        const string NicRevertPs = "$bk='{{BK}}'; if(Test-Path $bk){ foreach($l in @(Get-Content -Path $bk -Encoding UTF8)){ $p=$l -split '\\|'; if($p.Length -ge 3 -and [string]$p[0] -ne ''){ Set-NetAdapterAdvancedProperty -Name $p[0] -RegistryKeyword $p[1] -RegistryValue $p[2] -NoRestart -ErrorAction SilentlyContinue -Confirm:$false } }; Remove-Item $bk -Force; 'REVERTED' } else { 'NOBACKUP' }";

        static int PowerReadAc(string subAlias, string setAlias)
        {
            try
            {
                string o = Util.RunHidden("powercfg.exe", "/query scheme_current " + subAlias + " " + setAlias, 6000);
                string[] lines = o.Replace("\r", "").Split('\n');
                int lastHex = -1;
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i];
                    System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(ln, "0x([0-9A-Fa-f]+)");
                    int hexVal = -1;
                    if (m.Success) { try { hexVal = Convert.ToInt32(m.Groups[1].Value, 16); } catch { } }
                    // 中文「交流」、英文「AC Power」、其它语言里带 AC 且带十六进制值的行 = 交流设置
                    bool isAc = ln.IndexOf("交流") >= 0 || ln.IndexOf("AC Power", StringComparison.OrdinalIgnoreCase) >= 0 || (hexVal >= 0 && System.Text.RegularExpressions.Regex.IsMatch(ln, @"\bAC\b"));
                    if (isAc && hexVal >= 0) return hexVal;
                    // 其它语言兜底：DC（直流）行的上一行带 0x 的值就是交流值（powercfg 输出顺序：交流在前）
                    bool isDc = ln.IndexOf("直流") >= 0 || (hexVal >= 0 && System.Text.RegularExpressions.Regex.IsMatch(ln, @"\bDC\b"));
                    if (isDc && lastHex >= 0) return lastHex;
                    if (hexVal >= 0) lastHex = hexVal;
                }
            }
            catch { }
            return -999;
        }

        // ============================================================
        //  列表 / 应用 / 回滚
        // ============================================================
        public static OptItem Find(string id)
        {
            foreach (OptItem it in Items) if (it.id == id) return it;
            return null;
        }

        // ---- 已应用记录（用于守护/一键修复） ----
        public static List<string> JournalList()
        {
            List<string> l = new List<string>();
            string s = Convert.ToString(Settings.Get("appliedIds", ""));
            if (!string.IsNullOrEmpty(s)) l.AddRange(s.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
            return l;
        }
        public static void JournalAdd(string id)
        {
            try
            {
                List<string> l = JournalList();
                if (!l.Contains(id)) l.Add(id);
                Settings.Set("appliedIds", string.Join(",", l.ToArray()));
            }
            catch { }
        }
        public static void JournalRemove(string id)
        {
            try
            {
                List<string> l = JournalList();
                l.Remove(id);
                Settings.Set("appliedIds", string.Join(",", l.ToArray()));
            }
            catch { }
        }

        // ============================================================
        //  每项优化的「可能风险」说明（直接显示在界面对应卡片上）
        // ============================================================
        static readonly Dictionary<string, string> Risks = new Dictionary<string, string>
        {
            { "nagle", "写注册表 TCP/IP 参数（TcpNoDelay / TcpAckFrequency），重启网卡或重启电脑后生效；个别老旧程序或 VPN/加速器可能表现轻微异常；随时可「撤销」恢复原样。" },
            { "rsc", "改网卡接收段合并；个别老网卡驱动不支持或关闭后吞吐略降（不支持会自动跳过）；立即生效；可撤销（重新开启）。" },
            { "deliveryopt", "改传递优化策略（仅 HTTP，不再 P2P）；局域网共享更新可能变慢，其它无影响；立即生效；可撤销。" },
            { "diagtrack", "停用系统遥测服务；属隐私选择不影响游戏；Windows 更新可能把它重新启用（配合「优化项守护」可自动恢复）；可撤销（恢复自动启动）。" },
            { "fastdns", "会改活动网卡的 DNS：内网/公司/学校的内部域名可能解析异常（单位网已自动跳过，且先备份原 DNS）；开加速器/代理时可能冲突；立即生效；可撤销。" },
            { "dscp", "写一条 Windows QoS 策略；只在路由器/运营商按 DSCP 排队时有效，多数家庭网络无感（也无害）；组策略可能覆盖；可撤销。" },
            { "mmcss", "改 MMCSS 注册表（网络节流 / CPU 预留）；重启后完全生效；极少数依赖该预留的旧多媒体程序可能受影响；可撤销（恢复默认值）。" },
            { "niclatency", "改网卡高级属性（数据包合并 / MIMO 节能 / 中断节流 / 节能以太网）：只改驱动暴露的项，改前逐项备份；关节能后功耗略升、个别无线网卡可能短暂重连；重连 Wi-Fi 或重启网卡后生效；可撤销（恢复原值）。" },
            { "hags", "需重启电脑生效；个别老显卡/旧驱动开启后可能出现画面闪烁等兼容问题；可撤销并重启恢复。" },
            { "gamedvr", "关闭系统自带后台录制（Xbox Game Bar 录屏将不可用）；对游戏无影响；立即生效；可撤销。" },
            { "gamemode", "开启 Windows 游戏模式（游戏时暂停部分后台更新/驱动安装）；影响很小；立即生效；可撤销（恢复默认）。" },
            { "powerplan", "切到高性能电源计划：功耗/温度略升，笔记本续航变短；本机若无高性能计划会自动尝试卓越性能，仍失败会提示；立即生效；可撤销（切回平衡）。" },
            { "fso", "只改 yysls.exe 的全屏优化兼容性标记：个别机器可能出现黑屏/闪退/输入法异常（出现就撤销）；下次启动游戏生效；可撤销。" },
            { "guard", "把游戏进程优先级提到「高」：游戏占用 CPU 略增、其它程序可能稍慢；极端情况下可能引起个别反作式误判（少见）；只在游戏运行时生效；可撤销（关闭即不再提升）。" },
            { "cpumins", "把处理器最小状态设为 100%：功耗、温度、风扇噪音明显上升（笔记本建议插电时用，电池时不要开）；重启或重新登录后生效；可撤销（恢复 5%）。" },
            { "usbselective", "关闭 USB 选择性暂停：USB 设备不再省电挂起，功耗略升；重启或重新登录后生效；可撤销（恢复启用）。" },
            { "pcieaspm", "关闭 PCIe 链接电源管理：功耗略升；老旧/兼容性差的平台极少数会出现设备掉线等异常，出现请立即撤销；重启或重新登录后生效；可撤销。" },
            { "coreguard", "只改游戏自己的 CPU 亲和性（限定到大核）：游戏只跑大核时若同时开着一堆后台任务，大核可能较忙而使后台程序略卡；大小核拓扑识别极端情况下可能不准（关闭即恢复原样）；游戏退出或关闭本项自动恢复。完全不动其它程序。" },
            { "pagefile", "修改虚拟内存为 48~64 GB（占用 C 盘空间，需重启生效；C 盘剩余空间不足会设置失败）；改前记录原值；重启后才能撤销生效；不放心先不改。" },
            { "ro_pagefile", "无（只读展示，不改任何设置）。" },
            { "ro_clock", "无（只读展示；本工具不修改 BCD 启动配置）。" }
        };
        static string RiskOf(string id)
        {
            string r;
            return Risks.TryGetValue(id, out r) ? r : "";
        }

        public static List<Dictionary<string, object>> ListPayload(string group)
        {
            List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
            foreach (OptItem it in Items)
            {
                if (group != null && it.group != group) continue;
                OptItemState st;
                try { st = it.check(); }
                catch (Exception ex) { st = new OptItemState { state = "na", detail = "检测失败：" + ex.Message }; }
                l.Add(Util.Obj(
                    "id", it.id, "group", it.group, "title", it.title, "desc", it.desc, "level", it.level,
                    "risk", RiskOf(it.id),
                    "state", st.state, "detail", st.detail ?? "",
                    "canApply", it.apply != null && st.state == "off",
                    "canRevert", it.revert != null && st.state == "on"));
            }
            return l;
        }

        public static string Apply(string id)
        {
            OptItem it = Find(id);
            if (it == null) return "未知的优化项：" + id;
            if (it.apply == null) return "该项为只读项，不能应用";
            if (!Util.IsAdmin()) return "需要管理员权限：请以管理员身份运行本工具后再试";
            string msg;
            try { msg = it.apply(); } catch (Exception ex) { msg = "应用失败：" + ex.Message; }
            try { if (it.check().state == "on") JournalAdd(id); else JournalRemove(id); } catch { }
            L.Write("Opt apply " + id + " -> " + msg);
            return msg;
        }

        public static string Revert(string id)
        {
            OptItem it = Find(id);
            if (it == null) return "未知的优化项：" + id;
            if (it.revert == null) return "该项不支持回滚";
            if (!Util.IsAdmin()) return "需要管理员权限：请以管理员身份运行本工具后再试";
            string msg;
            try { msg = it.revert(); } catch (Exception ex) { msg = "回滚失败：" + ex.Message; }
            JournalRemove(id);
            L.Write("Opt revert " + id + " -> " + msg);
            return msg;
        }

        public static List<string> ApplyAll(string group)
        {
            List<string> msgs = new List<string>();
            if (!Util.IsAdmin()) { msgs.Add("需要管理员权限：请以管理员身份运行本工具后再试"); return msgs; }
            foreach (OptItem it in Items)
            {
                if (it.group != group || it.apply == null || it.level != "低风险") continue;
                try
                {
                    OptItemState st = it.check();
                    if (st.state != "off") continue;
                    string m = it.apply();
                    try { if (it.check().state == "on") JournalAdd(it.id); } catch { }
                    msgs.Add(it.title + "：" + m);
                }
                catch (Exception ex) { msgs.Add(it.title + "：失败 " + ex.Message); }
            }
            return msgs;
        }

        public static List<string> RevertAll(string group)
        {
            List<string> msgs = new List<string>();
            if (!Util.IsAdmin()) { msgs.Add("需要管理员权限：请以管理员身份运行本工具后再试"); return msgs; }
            foreach (OptItem it in Items)
            {
                if (it.group != group || it.revert == null) continue;
                try
                {
                    OptItemState st = it.check();
                    if (st.state != "on") continue;
                    string m = it.revert();
                    JournalRemove(it.id);
                    msgs.Add(it.title + "：" + m);
                }
                catch (Exception ex) { msgs.Add(it.title + "：失败 " + ex.Message); }
            }
            return msgs;
        }

        // ============================================================
        //  一键修复：还原本工具改过的全部系统项 + 清刷线遗留规则 + 清空记录
        // ============================================================
        public static List<string> RepairAll()
        {
            List<string> msgs = new List<string>();
            if (!Util.IsAdmin()) { msgs.Add("需要管理员权限：请以管理员身份运行本工具后再试"); return msgs; }
            // 1) 清刷线遗留的临时防火墙规则
            bool hadRule = Firewall.Exists(Firewall.TempRule);
            Firewall.Delete(Firewall.TempRule);
            msgs.Add(hadRule ? "已清除刷线遗留的临时防火墙规则" : "防火墙检查：没有残留的拦截规则");
            // 2) 回滚所有“已开启”的优化项
            int reverted = 0;
            foreach (OptItem it in Items)
            {
                if (it.revert == null) continue;
                try
                {
                    OptItemState st = it.check();
                    if (st.state != "on") continue;
                    msgs.Add(it.title + "：" + it.revert());
                    reverted++;
                }
                catch (Exception ex) { msgs.Add(it.title + "：失败 " + ex.Message); }
            }
            if (reverted == 0) msgs.Add("优化项检查：没有需要还原的项目");
            // 3) 清掉 DNS 备份与已应用记录
            try { if (File.Exists(AppPaths.DnsBackupFile)) File.Delete(AppPaths.DnsBackupFile); } catch { }
            try { if (File.Exists(AppPaths.FastDnsBackupFile)) File.Delete(AppPaths.FastDnsBackupFile); } catch { }
            Settings.Set("appliedIds", "");
            Util.RunHidden("ipconfig.exe", "/flushdns", 5000);
            msgs.Add("一键修复完成");
            L.Write("RepairAll " + string.Join(" | ", msgs.ToArray()));
            return msgs;
        }

        // ============================================================
        //  行动按钮
        // ============================================================
        public static string Action(string name)
        {
            string r = "";
            switch (name)
            {
                case "flushdns":
                    r = Util.RunHidden("ipconfig.exe", "/flushdns", 6000);
                    return "DNS 解析缓存已刷新";
                case "netreset":
                    {
                        string a = Util.RunHidden("netsh.exe", "winsock reset", 8000);
                        string b = Util.RunHidden("netsh.exe", "int ip reset", 8000);
                        L.Write("netreset " + a + " | " + b);
                        return "Winsock / TCP-IP 已重置，需要重启电脑后生效";
                    }
                case "clearmem":
                    {
                        // 只整理游戏进程 yysls 的工作集：不动任何其它程序（直播/录屏/浏览器等绝对不碰）
                        Dictionary<string, object> res = MemGuard.TrimGameNow();
                        return Util.GetS(res, "msg", "已整理游戏工作集");
                    }
            }
            return "未知操作：" + name;
        }
    }
}
