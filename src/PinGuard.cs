using System;
using System.Collections.Generic;
using System.Threading;

namespace LatencyReducer
{
    // ============================================================
    //  固定节点守护（含论剑/对局保护）
    //  · 刷线会话结束时（自动达标停 / 手动停）自动固定当时所在的线路
    //  · 每 3 秒检查游戏当前线路，分三种情况：
    //      1) 固定节点在线路里              → 不操作
    //      2) 固定节点不在，且线路是外地区节点 → 可能正在论剑/对局被拉走 → 只观察，不操作
    //         （判断依据：该 IP 不在「网关池网段」= 固定节点所在 /24 + 实测节点历史里的 /24）
    //      3) 固定节点不在，但落在了网关池里的别的节点（如打完论剑回到 .29 而非固定 .22）
    //         → 观察 6 秒确认稳定后，临时拦截错误网关 IP 并强断 → 等重连回固定节点
    //  · 切回过程中若发现游戏连去了外地区节点（进了论剑）→ 立即删规则、停手
    //  · 重新开始刷线（重新选节点）或「取消固定」即解除
    // ============================================================
    public static class PinGuard
    {
        static volatile bool running;
        static Thread th;
        static volatile bool abort;
        static volatile bool busy;
        static DateTime nextTryAt = DateTime.MinValue;
        static DateTime wrongSince = DateTime.MinValue;
        static string lastNote = "";

        public static bool IsBusy { get { return busy; } }

        public static string PinIp { get { return Convert.ToString(Settings.Get("pinIp", "")); } }
        public static int PinPort { get { return Settings.GetInt("pinPort", 0); } }
        public static double PinMs
        {
            get { double v = 0; try { v = Convert.ToDouble(Settings.Get("pinMs", 0)); } catch { } return v; }
        }
        public static string PinAt { get { return Convert.ToString(Settings.Get("pinAt", "")); } }
        public static bool AutoOn { get { return Settings.GetBool("pinAuto", true); } }
        public static bool IsEnabled { get { return AutoOn && PinIp.Length > 0; } }

        public static Dictionary<string, object> Payload()
        {
            return Util.Obj("ip", PinIp, "port", PinPort, "ms", Math.Round(PinMs, 1), "at", PinAt, "auto", AutoOn);
        }
        static void SendPin() { Ui.Send("pin", Payload()); }

        public static void SetPin(string ip, int port, double ms)
        {
            Settings.Set("pinIp", ip);
            Settings.Set("pinPort", port);
            Settings.Set("pinMs", Math.Round(ms, 1));
            Settings.Set("pinAt", DateTime.Now.ToString("HH:mm"));
            nextTryAt = DateTime.MinValue;
            wrongSince = DateTime.MinValue;
            lastNote = "";
            L.Write("PinGuard set " + ip + ":" + port + " " + ms.ToString("0.0") + "ms");
            SendPin();
        }

        public static void ClearPin()
        {
            Settings.Set("pinIp", ""); Settings.Set("pinPort", 0); Settings.Set("pinMs", 0); Settings.Set("pinAt", "");
            nextTryAt = DateTime.MinValue;
            wrongSince = DateTime.MinValue;
            lastNote = "";
            L.Write("PinGuard cleared");
            SendPin();
        }

        public static void SetAuto(bool on)
        {
            Settings.Set("pinAuto", on);
            L.Write("PinGuard auto=" + on);
            SendPin();
        }

        // 刷线刚开始（重新选节点）：放弃正在进行的切回，把防火墙规则让给刷线线程
        public static void Abort()
        {
            abort = true;
            for (int i = 0; i < 25 && busy; i++) Thread.Sleep(100);
            abort = false;
            try { Firewall.Delete(Firewall.TempRule); } catch { }
        }

        // 刷线会话结束：把结束时所在的线路固定下来
        public static void OnSessionEnd(string ip, int port, double ms)
        {
            if (string.IsNullOrEmpty(ip) || port <= 0 || ms <= 0) return;
            if (!AutoOn) return;
            SetPin(ip, port, ms);
            Ui.Send("pintoast", Util.Obj("msg", "已自动固定本次选好的节点：" + ip + ":" + port + "（" + ms.ToString("0.0") + " ms）；之后被意外切走会自动切回", "kind", "ok"));
        }

        public static void Start()
        {
            if (running) return;
            running = true;
            th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }
        public static void Stop() { running = false; }

        static bool HasPin(List<Native.TcpConn> lines, string pinIp)
        {
            foreach (Native.TcpConn c in lines) if (c.ip == pinIp) return true;
            return false;
        }

        // ---- 网关池网段：固定节点所在 /24 + 实测节点历史里的 /24 ----
        static string PrefixOf(string ip)
        {
            string[] parts = ip.Split('.');
            if (parts.Length != 4) return "";
            return parts[0] + "." + parts[1] + "." + parts[2] + ".";
        }

        static List<string> GatewayPrefixes(string pinIp)
        {
            List<string> l = new List<string>();
            string p = PrefixOf(pinIp);
            if (p.Length > 0) l.Add(p);
            try
            {
                foreach (Dictionary<string, object> n in Relay.NodesPayload())
                {
                    string ep = Util.GetS(n, "ep", "");
                    int ci = ep.LastIndexOf(':');
                    string ip = ci > 0 ? ep.Substring(0, ci) : ep;
                    string pf = PrefixOf(ip);
                    if (pf.Length > 0 && !l.Contains(pf)) l.Add(pf);
                }
            }
            catch { }
            return l;
        }

        static bool IsGatewayLike(string ip, List<string> prefixes)
        {
            for (int i = 0; i < prefixes.Count; i++) if (ip.StartsWith(prefixes[i])) return true;
            return false;
        }

        static void Note(string msg)
        {
            if (msg == lastNote) return;
            lastNote = msg;
            if (msg.Length > 0) Log("info", msg);
        }

        static void Loop()
        {
            while (running)
            {
                try
                {
                    Thread.Sleep(3000);
                    if (busy) continue;
                    if (!IsEnabled || Relay.IsRunning || abort) { wrongSince = DateTime.MinValue; continue; }
                    if (DateTime.Now < nextTryAt) continue;
                    int pid = Probe.FindGamePid();
                    if (pid == 0) { wrongSince = DateTime.MinValue; continue; }
                    string pinIp = PinIp;
                    if (pinIp.Length == 0) continue;
                    List<Native.TcpConn> lines = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), false);
                    if (lines.Count == 0) { wrongSince = DateTime.MinValue; continue; }
                    if (HasPin(lines, pinIp)) { wrongSince = DateTime.MinValue; Note(""); continue; }

                    // 固定节点不在：区分「回到了网关池但选错节点」 vs 「被拉到外地区节点（论剑/对局）」
                    List<string> prefixes = GatewayPrefixes(pinIp);
                    HashSet<string> wrongGw = new HashSet<string>();
                    List<string> foreign = new List<string>();
                    foreach (Native.TcpConn c in lines)
                    {
                        if (c.ip == pinIp) continue;
                        if (IsGatewayLike(c.ip, prefixes)) wrongGw.Add(c.ip);
                        else foreign.Add(c.ip + ":" + c.port);
                    }
                    if (wrongGw.Count == 0)
                    {
                        // 外地区节点：可能在论剑/对局，只观察、绝不操作
                        wrongSince = DateTime.MinValue;
                        Note("固定节点守护：当前线路 " + string.Join(" / ", foreign.ToArray()) + " 不是常规网关池（可能在论剑/对局中被拉到其他地区节点）→ 不操作，等它自己换回");
                        continue;
                    }
                    // 回到了网关池但不是固定节点：先观察 6 秒确认稳定
                    if (wrongSince == DateTime.MinValue)
                    {
                        wrongSince = DateTime.Now;
                        Note("固定节点守护：已回到网关池但不是固定节点（" + string.Join(" / ", new List<string>(wrongGw).ToArray()) + "，固定节点 " + pinIp + "），观察 6 秒确认稳定后切回…");
                        continue;
                    }
                    if ((DateTime.Now - wrongSince).TotalSeconds < 6) continue;
                    Note("");
                    busy = true;
                    try { ForceBack(pinIp, prefixes); }
                    finally { busy = false; wrongSince = DateTime.MinValue; }
                }
                catch (Exception ex) { busy = false; L.Write("PinGuard err " + ex.Message); }
            }
        }

        static void ForceBack(string pinIp, List<string> prefixes)
        {
            int attempts = 0;
            bool back = false;
            while (running && attempts < 3 && !abort && IsEnabled && !Relay.IsRunning)
            {
                int pid = Probe.FindGamePid();
                if (pid == 0) break;
                List<Native.TcpConn> lines = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), false);
                if (lines.Count == 0) { Thread.Sleep(1000); continue; }
                if (HasPin(lines, pinIp)) { back = true; break; }
                attempts++;
                HashSet<string> wrongGw = new HashSet<string>();
                foreach (Native.TcpConn c in lines) if (c.ip != pinIp && IsGatewayLike(c.ip, prefixes)) wrongGw.Add(c.ip);
                if (wrongGw.Count == 0)
                {
                    Log("info", "固定节点守护：线路又不在常规网关池了（可能又进了论剑/对局），停止本次切回");
                    return;
                }
                List<string> wrong = new List<string>(wrongGw);
                string wrongTxt = string.Join(" / ", wrong.ToArray());
                Log("warn", "固定节点守护：当前在网关池的错误节点 " + wrongTxt + "（固定节点 " + pinIp + "），正在断开并切回…（第 " + attempts + " 次）");
                bool added = Firewall.AddBlock(Firewall.TempRule, wrong);
                if (!added)
                {
                    Log("error", "固定节点守护：创建拦截规则失败（需要管理员权限），已放弃本次切回");
                    nextTryAt = DateTime.Now.AddSeconds(60);
                    return;
                }
                Native.KillTcpIp(pid, wrongGw);
                // 等它重连：连回固定节点 = 成功；20 秒没等到 = 下一轮；期间连去外地区节点 = 立刻停手
                DateTime end = DateTime.Now.AddSeconds(20);
                while (DateTime.Now < end && running && !abort && IsEnabled && !Relay.IsRunning)
                {
                    Thread.Sleep(300);
                    pid = Probe.FindGamePid();
                    if (pid == 0) continue;
                    List<Native.TcpConn> cur = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), false);
                    if (HasPin(cur, pinIp)) { back = true; break; }
                    if (cur.Count > 0)
                    {
                        bool anyGw = false;
                        foreach (Native.TcpConn c2 in cur) if (IsGatewayLike(c2.ip, prefixes)) { anyGw = true; break; }
                        if (!anyGw)
                        {
                            Firewall.Delete(Firewall.TempRule);
                            Log("info", "固定节点守护：重连到了非网关节点（可能进入论剑/对局），停止本次切回");
                            return;
                        }
                    }
                }
                Firewall.Delete(Firewall.TempRule);
                if (back) break;
                Thread.Sleep(800);
            }
            Firewall.Delete(Firewall.TempRule);
            if (abort || Relay.IsRunning) return;
            if (back)
            {
                // 轻量测一下固定节点现在的延迟，更新显示
                double ms = -1;
                try
                {
                    int pid2 = Probe.FindGamePid();
                    if (pid2 != 0)
                    {
                        foreach (Native.TcpConn c in Probe.GameLineCandidates(Probe.GamePublicTcp(pid2), false))
                        {
                            if (c.ip != pinIp) continue;
                            TcpStat st = Probe.Tcping(c.ip, c.port, 3, 120, 1200);
                            if (st.ok > 0) { ms = st.avg; Settings.Set("pinMs", Math.Round(ms, 1)); Settings.Set("pinPort", c.port); }
                            break;
                        }
                    }
                }
                catch { }
                string m = ms > 0 ? ("（实测 " + ms.ToString("0.0") + " ms）") : "";
                Log("success", "固定节点守护：已切回固定节点 " + pinIp + m);
                Ui.Send("pintoast", Util.Obj("msg", "已自动切回固定节点：" + pinIp + m, "kind", "ok"));
                SendPin();
            }
            else if (!back)
            {
                Log("warn", "固定节点守护：尝试 " + attempts + " 次后仍没切回固定节点（固定节点可能暂时不可用或已下线），60 秒后再试；也可点「取消固定」停止自动回连");
                nextTryAt = DateTime.Now.AddSeconds(60);
            }
        }

        static void Log(string level, string msg)
        {
            L.Write("PinGuard " + level + " " + msg);
            Ui.Send("log", Util.Obj("level", level, "msg", msg));
        }
    }
}
