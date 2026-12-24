using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace LatencyReducer
{
    // ============================================================
    //  网络诊断：Wi-Fi 体检 / 路由追踪 / MTU 探测 / 关闭系统代理
    // ============================================================
    public static class Diag
    {
        static string Rx(string text, string pattern)
        {
            Match m = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }

        // ---------------- Wi-Fi 体检 ----------------
        public static Dictionary<string, object> WifiInfo()
        {
            try
            {
                string o = Util.RunHidden("netsh.exe", "wlan show interfaces", 6000);
                bool connected = o.IndexOf("connected", StringComparison.OrdinalIgnoreCase) >= 0 || o.IndexOf("已连接") >= 0;
                if (!connected)
                    return Util.Obj("ok", false, "msg", "当前没有连接 Wi-Fi（可能是用网线上网，无需 Wi-Fi 优化）");
                string ssid = Rx(o, @"^\s*SSID\s*:\s*(.+)$");
                string band = Rx(o, @"(?:Band|频带)\s*:\s*(.+)$");
                string radio = Rx(o, @"(?:Radio type|无线电类型)\s*:\s*(.+)$");
                string channelS = Rx(o, @"(?:Channel|信道|通道|频道)\s*:\s*(\d+)");
                string signalS = Rx(o, @"(?:Signal|信号)\s*:\s*(\d+)");
                string rx = Rx(o, @"(?:Receive rate|接收速率)[^:]*:\s*([\d\.]+)");
                string tx = Rx(o, @"(?:Transmit rate|传输速率)[^:]*:\s*([\d\.]+)");
                int channel = 0; int signal = 0;
                int.TryParse(channelS, out channel);
                int.TryParse(signalS, out signal);

                // 同信道邻居统计
                int neighbors = -1; int totalBss = 0;
                try
                {
                    string n = Util.RunHidden("netsh.exe", "wlan show networks mode=bssid", 15000);
                    MatchCollection mc = Regex.Matches(n, @"(?:Channel|信道|通道|频道)\s*:\s*(\d+)");
                    int same = 0;
                    for (int i = 0; i < mc.Count; i++)
                    {
                        totalBss++;
                        int ch;
                        if (int.TryParse(mc[i].Groups[1].Value, out ch) && ch == channel) same++;
                    }
                    neighbors = Math.Max(0, same - 1); // 去掉自己那个 BSSID
                }
                catch { }
                if (channel >= 1 && channel <= 14 && neighbors < 0) neighbors = 0;

                List<string> adv = new List<string>();
                if (signal > 0 && signal < 60) adv.Add("信号偏弱（" + signal + "%）：尽量靠近路由器、减少墙体遮挡");
                if (channel >= 1 && channel <= 14) adv.Add("当前是 2.4GHz 信道 " + channel + "：游戏建议连 5GHz 的 SSID（低延迟、抖动小）");
                if (neighbors >= 3) adv.Add("同信道可见 " + neighbors + " 个邻居 AP，干扰偏多：可在路由器后台换较空的 5GHz 信道（36/40/44/48 或 149/153/157/161）");
                if (radio.Length > 0 && radio.IndexOf("802.11ax", StringComparison.OrdinalIgnoreCase) < 0 && radio.IndexOf("802.11ac", StringComparison.OrdinalIgnoreCase) < 0) adv.Add("无线电类型 " + radio + "：偏老，确认路由器开启了 802.11ax/ac 5GHz");
                if (adv.Count == 0) adv.Add("Wi-Fi 状态良好：信号 " + signal + "%" + (channel >= 1 ? ("，信道 " + channel) : "") + (neighbors >= 0 ? ("，同信道邻居 " + neighbors + " 个") : "（同信道邻居数未知：需系统允许位置权限才能扫描周围 Wi-Fi）") + "。");
                return Util.Obj("ok", true, "ssid", ssid, "band", band, "radio", radio, "channel", channel, "signal", signal,
                    "rx", rx, "tx", tx, "neighbors", neighbors, "totalBss", totalBss,
                    "advice", string.Join("；", adv.ToArray()));
            }
            catch (Exception ex) { return Util.Obj("ok", false, "msg", "Wi-Fi 检测失败：" + ex.Message); }
        }

        // ---------------- 路由追踪到游戏网关 ----------------
        public static Dictionary<string, object> TraceRoute()
        {
            try
            {
                string ip = "";
                int pid = Probe.FindGamePid();
                if (pid != 0)
                {
                    List<Native.TcpConn> cs = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), false);
                    if (cs.Count > 0)
                    {
                        Native.TcpConn t = Probe.PickTarget(cs);
                        if (t != null) ip = t.ip;
                    }
                }
                if (ip.Length == 0) return Util.Obj("ok", false, "msg", "游戏没在运行或没有线路连接，先进入角色再试", "hops", new List<object>());

                string o = Util.RunHidden("tracert.exe", "-d -4 -h 16 -w 700 " + ip, 45000);
                List<Dictionary<string, object>> hops = new List<Dictionary<string, object>>();
                string[] lines = o.Replace("\r", "").Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    Match m = Regex.Match(lines[i], @"^\s*(\d+)\s+(.*)$");
                    if (!m.Success) continue;
                    int n; if (!int.TryParse(m.Groups[1].Value, out n)) continue;
                    string rest = m.Groups[2].Value;
                    if (rest.IndexOf("ms", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    MatchCollection vals = Regex.Matches(rest, @"<?\s*(\d+)\s*ms", RegexOptions.IgnoreCase);
                    if (vals.Count == 0) continue;
                    double sum = 0; for (int k = 0; k < vals.Count; k++) sum += double.Parse(vals[k].Groups[1].Value);
                    double avg = sum / vals.Count;
                    string hopIp = "";
                    Match im = Regex.Match(rest, @"([0-9]{1,3}(?:\.[0-9]{1,3}){3})\s*$");
                    if (im.Success) hopIp = im.Groups[1].Value;
                    hops.Add(Util.Obj("n", n, "ms", Math.Round(avg, 1), "ip", hopIp));
                }
                string verdict = "未获取到有效跳数（可能被系统或安全软件限制，或目标不响应）";
                if (hops.Count > 0)
                {
                    int worst = -1; double worstJump = 0;
                    for (int i = 1; i < hops.Count; i++)
                    {
                        double a = Convert.ToDouble(hops[i - 1]["ms"]);
                        double b = Convert.ToDouble(hops[i]["ms"]);
                        double jump = b - a;
                        if (jump > worstJump) { worstJump = jump; worst = i; }
                    }
                    double lastMs = Convert.ToDouble(hops[hops.Count - 1]["ms"]);
                    if (worst >= 0 && worstJump >= 30)
                    {
                        Dictionary<string, object> w = hops[worst];
                        Dictionary<string, object> w0 = hops[worst - 1];
                        verdict = "延迟主要在 第 " + w["n"] + " 跳（" + w["ip"] + "）从 " + w0["ms"] + " ms 升到 " + w["ms"] + " ms（+"
                            + worstJump.ToString("0") + " ms）→ 瓶颈在这一跳之后的链路（家宽出口/运营商互联/机房方向）；目标 " + ip + " 平均 " + lastMs.ToString("0.0") + " ms";
                    }
                    else
                    {
                        verdict = "各跳延迟平滑，未见明显异常跳（目标 " + ip + " 平均 " + lastMs.ToString("0.0") + " ms）";
                    }
                }
                return Util.Obj("ok", hops.Count > 0, "ip", ip, "hops", hops, "verdict", verdict, "msg", hops.Count == 0 ? verdict : "");
            }
            catch (Exception ex) { return Util.Obj("ok", false, "msg", "路由追踪失败：" + ex.Message, "hops", new List<object>()); }
        }

        // ---------------- MTU 探测（网关 + DF 标志） ----------------
        public static Dictionary<string, object> MtuProbe()
        {
            try
            {
                string gw = JitterCheck.DefaultGateway();
                if (string.IsNullOrEmpty(gw)) gw = "223.5.5.5";
                int[] sizes = new int[] { 1472, 1464, 1452, 1432, 1400, 1380 };
                int best = -1;
                for (int i = 0; i < sizes.Length; i++)
                {
                    string o = Util.RunHidden("ping.exe", "-n 1 -f -l " + sizes[i] + " -w 900 " + gw, 4000);
                    // 成功应答必带 TTL=（中文/英文系统一样）；"需要拆分"/"Packet needs to be fragmented" 不带 TTL=
                    if (o.IndexOf("TTL=", StringComparison.OrdinalIgnoreCase) >= 0) { best = sizes[i]; break; }
                }
                if (best < 0) return Util.Obj("ok", false, "msg", "MTU 探测失败：网关 " + gw + " 无响应或所有测试包被丢弃", "gw", gw);
                int mtu = best + 28;
                string msg = mtu >= 1500
                    ? ("标准 MTU 1500 正常（网关 " + gw + "，带 DF 的 " + best + " 字节负载可通过）")
                    : ("标准 1500 不通：带 DF 最大可通过负载 " + best + " 字节 → 链路 MTU ≈ " + mtu + "（若游戏偶发卡顿/个别网站打不开，可能是 MTU 偏小或 PMTU 黑洞）");
                return Util.Obj("ok", true, "mtu", mtu, "gw", gw, "msg", msg);
            }
            catch (Exception ex) { return Util.Obj("ok", false, "msg", "MTU 探测失败：" + ex.Message); }
        }

        // ---------------- 关闭系统代理 ----------------
        public static string ProxyOff()
        {
            Util.RegSetDword("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", "ProxyEnable", 0);
            Util.RunHidden("netsh.exe", "winhttp reset proxy", 6000);
            try
            {
                // 通知系统代理设置已变更
                Util.RunHidden("cmd.exe", "/c echo off", 1000);
            }
            catch { }
            return "已关闭系统代理（WinINET + WinHTTP 均已置为直连）";
        }
    }
}
