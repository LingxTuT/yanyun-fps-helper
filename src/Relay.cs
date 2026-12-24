using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LatencyReducer
{
    // ============================================================
    //  自动刷线
    //  原理：测当前线路延迟 -> 防火墙临时拦截当前游戏服务器 IP -> 强断当前 TCP 连接
    //       -> 游戏自动重连到新线路 -> 恢复规则 -> 再测 -> 循环，直到用户停手
    // ============================================================
    public static class Relay
    {
        static readonly object gate = new object();
        static volatile bool running;
        static Thread th;
        static int gapMs = 1500;
        static int samples = 10;
        static bool useMemory = true;
        static bool autoStopOn = true;
        static int autoWinRounds = 20;
        static double autoMarginMs = 0;
        static int attempts;
        static double bestAvg = -1;
        static DateTime startAt;
        static string lastIp = "";
        static int lastPort;

        public static bool IsRunning { get { return running; } }
        public static int GapMs { get { return gapMs; } }

        public static void Start(int gap, int samp, bool mem, bool autoOn, int autoWin, double autoMargin)
        {
            lock (gate)
            {
                if (running) return;
                gapMs = gap; samples = samp; useMemory = mem;
                autoStopOn = autoOn; autoWinRounds = autoWin; autoMarginMs = autoMargin;
                attempts = 0; bestAvg = -1; startAt = DateTime.Now;
                lastIp = ""; lastPort = 0;
                running = true;
                th = new Thread(Loop);
                th.IsBackground = true;
                th.Start();
            }
        }

        public static void Stop() { running = false; }

        public static void OnHotkey(string label)
        {
            string txt = string.IsNullOrEmpty(label) ? "热键" : label;
            if (running)
            {
                running = false;
                Ui.Send("hotkey", Util.Obj("action", "stop", "text", txt));
            }
            else
            {
                Ui.Send("hotkey", Util.Obj("action", "idle", "text", txt));
            }
        }

        static void State(string st, string detail)
        {
            L.Write("Relay state " + st + " " + detail);
            Ui.Send("state", Util.Obj("state", st, "detail", detail));
        }

        static void Log(string level, string msg)
        {
            L.Write("Relay " + level + " " + msg);
            Ui.Send("log", Util.Obj("level", level, "msg", msg));
        }

        static void SleepInt(int ms)
        {
            int left = ms;
            while (left > 0 && running)
            {
                int step = Math.Min(100, left);
                Thread.Sleep(step);
                left -= step;
            }
        }

        static void Loop()
        {
            int round = 0;
            double prevAvg = -1;
            bool autoStopped = false;
            double autoStoppedAvg = -1;
            double lastAvg = -1;
            List<double> recent = new List<double>(); // 最近若干轮实测值（用于自动对比）
            try
            {
                while (running)
                {
                    State("init", "正在定位燕云十六声…");
                    int pid = Probe.FindGamePid();
                    if (pid == 0)
                    {
                        State("waitgame", "未检测到燕云十六声（yysls.exe）—— 请先启动游戏并进入角色");
                        SleepInt(1500);
                        continue;
                    }
                    List<Native.TcpConn> conns = Probe.GamePublicTcp(pid);
                    if (conns.Count == 0)
                    {
                        State("waitconn", "游戏已运行，但还没有找到对外连接（请进入角色/来到局内）");
                        SleepInt(1200);
                        continue;
                    }

                    Native.TcpConn target = Probe.PickTarget(conns);
                    if (target == null) { SleepInt(800); continue; }
                    lastIp = target.ip; lastPort = target.port;

                    State("measuring", "测速 " + target.ip + ":" + target.port + "（" + samples + " 个采样点）");
                    Probe.TcpOnce(target.ip, target.port, 1200); // 预热一次握手（丢弃），避开首包的路由/ARP/排队抖动
                    Thread.Sleep(120);
                    TcpStat st = Probe.Tcping(target.ip, target.port, samples, 120, 1200);
                    bool pass = st.ok > 0;
                    Ui.Send("sample", Util.Obj(
                        "avg", Math.Round(st.avg, 1),
                        "jitter", Math.Round(Math.Max(0, st.jitter), 1),
                        "min", Math.Round(st.min, 1),
                        "max", Math.Round(st.max, 1),
                        "loss", Math.Round(st.loss, 1),
                        "ok", st.ok,
                        "total", st.total,
                        "ip", target.ip,
                        "port", target.port,
                        "pass", pass));
                    if (st.ok > 0)
                    {
                        RecordNode(target.ip + ":" + target.port, st.avg);
                        if (bestAvg < 0 || st.avg < bestAvg) bestAvg = st.avg;
                        lastAvg = st.avg;

                        // ===== 自动对比：本轮 ≤ 前 N 轮最低（且低出的幅度 ≥ 设定阈值）→ 自动停止并弹窗 =====
                        if (autoStopOn && recent.Count >= 1)
                        {
                            double prevMin = recent[0];
                            for (int i = 1; i < recent.Count; i++) if (recent[i] < prevMin) prevMin = recent[i];
                            if (st.avg <= prevMin - autoMarginMs + 1e-9)
                            {
                                autoStopped = true;
                                autoStoppedAvg = st.avg;
                                string cmp = "低于" + prevMin.ToString("0.0") + " ms";
                                if (Math.Abs(st.avg - prevMin) < 0.05) cmp = "与前 " + recent.Count + " 轮最低持平";
                                Log("success", "达到前 " + recent.Count + " 轮最低延迟：" + target.ip + ":" + target.port + " 实测 " + st.avg.ToString("0.0") + " ms（" + cmp + "）→ 自动停止");
                                Dictionary<string, object> ap = Util.Obj(
                                    "ip", target.ip, "port", target.port,
                                    "avg", Math.Round(st.avg, 1), "prevMin", Math.Round(prevMin, 1),
                                    "window", recent.Count, "round", round, "margin", autoMarginMs);
                                Ui.Send("autostop", ap);
                                break;
                            }
                        }
                        recent.Add(st.avg);
                        while (recent.Count > autoWinRounds && recent.Count > 0) recent.RemoveAt(0);

                        if (round >= 1 && prevAvg >= 0)
                        {
                            double diff = st.avg - prevAvg;
                            if (Math.Abs(diff) <= 3)
                                Log("info", "新线路 " + target.ip + ":" + target.port + " 实测 " + st.avg.ToString("0.0") + " ms，与上一条（" + prevAvg.ToString("0.0") + " ms）基本相同 —— 当前地区可换的网关可能只有这几条，继续刷通常不会更低");
                            else if (diff < 0)
                                Log("success", "新线路比上一条低 " + Math.Abs(diff).ToString("0.0") + " ms（网络层实测）");
                            else
                                Log("warn", "新线路比上一条高 " + diff.ToString("0.0") + " ms，可以继续刷");
                        }
                        prevAvg = st.avg;
                    }
                    else
                    {
                        Log("warn", "这一轮测速没有成功样本（线路可能已断），1.5 秒后重试");
                        SleepInt(1500);
                        continue;
                    }

                    // 断线前间隔
                    Ui.Send("gap", Util.Obj("ms", gapMs));
                    State("gap", "间隔 " + gapMs + " ms 后断开当前线路");
                    SleepInt(gapMs);
                    if (!running) break;

                    // 收集当前游戏「线路」IP（排除 443/80 等网页/接口连接，不动它们）-> 加防火墙拦截规则
                    int pidNow = Probe.FindGamePid();
                    List<Native.TcpConn> cur = Probe.GamePublicTcp(pidNow == 0 ? pid : pidNow);
                    List<Native.TcpConn> lines = Probe.GameLineCandidates(cur, false);
                    HashSet<string> blocked = new HashSet<string>();
                    blocked.Add(target.ip);
                    foreach (Native.TcpConn c in lines) blocked.Add(c.ip);
                    List<string> blockList = new List<string>(blocked);

                    round++;
                    attempts = round;
                    Ui.Send("attempt", Util.Obj("n", round));
                    State("blocking", "阻断 " + string.Join(" / ", blockList.ToArray()) + "，强制当前连接断开");
                    Util.RunHidden("ipconfig.exe", "/flushdns", 4000); // 让游戏重连时重新解析网关
                    bool added = Firewall.AddBlock(Firewall.TempRule, blockList);
                    if (!added)
                    {
                        Log("error", "添加防火墙拦截规则失败（请确认以管理员身份运行）");
                        break;
                    }

                    // 强制断开当前游戏线路连接（RST），让游戏立刻触发重连；443/80 网页连接不动
                    int killed = Native.KillGameTcp(pid, true);
                    L.Write("Relay killed tcp rows=" + killed);
                    Ui.Send("relayblocked", Util.Obj("ips", blockList, "killed", killed));

                    State("waitreconnect", "已断线，等待游戏自动重连到新线路…");
                    Native.TcpConn newConn = WaitNewConn(blocked, 25000);
                    Firewall.Delete(Firewall.TempRule);

                    if (!running) break;
                    if (newConn == null)
                    {
                        Log("warn", "25 秒内没等到新线路，已恢复网络（规则已删除），继续下一轮");
                        SleepInt(1200);
                        continue;
                    }
                    lastIp = newConn.ip; lastPort = newConn.port;
                    Log("success", "第 " + round + " 轮换线成功：新线路 " + newConn.ip + ":" + newConn.port);
                    State("reconnected", "已换到新线路 " + newConn.ip + ":" + newConn.port + "，等游戏重连稳定后测速…");
                    // 刚重连的几秒内游戏在登录/加载、新连接在握手排队，立刻测会读到虚高值（实测出现过 +100ms 的假尖峰）
                    // 所以先等 3.5 秒稳定后再进入下一轮测速
                    SleepInt(3500);
                }
            }
            catch (Exception ex)
            {
                L.Write("Relay loop exception " + ex);
                Log("error", "刷线线程异常：" + ex.Message);
            }
            finally
            {
                Firewall.Delete(Firewall.TempRule);
                running = false;
                int elapsed = (int)(DateTime.Now - startAt).TotalSeconds;
                Ui.Send("result", Util.Obj(
                    "attempts", attempts,
                    "avg", Math.Round(bestAvg < 0 ? 0 : bestAvg, 1),
                    "elapsed", elapsed,
                    "auto", autoStopped,
                    "autoAvg", Math.Round(autoStoppedAvg, 1)));
                State("idle", autoStopped ? "已刷到最低延迟 · 自动停止" : "已停止");
                // 刷线结束：自动把结束时所处的线路固定下来（供「固定节点守护」使用）
                try { PinGuard.OnSessionEnd(lastIp, lastPort, lastAvg); } catch { }
            }
        }

        static Native.TcpConn WaitNewConn(HashSet<string> blockedIps, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && running)
            {
                Thread.Sleep(250);
                int pid = Probe.FindGamePid();
                if (pid == 0) continue;
                List<Native.TcpConn> cs = Probe.GamePublicTcp(pid);
                foreach (Native.TcpConn c in cs)
                {
                    if (blockedIps.Contains(c.ip)) continue;
                    if (Probe.IsWebPort(c.port)) continue; // 443/80 网页连接不算换线，不能当新线路
                    return c;
                }
            }
            return null;
        }

        // ---------------- 实测节点记忆 ----------------
        public class NodeRec { public double ms; public int n; public string last; }

        static readonly Dictionary<string, NodeRec> nodes = new Dictionary<string, NodeRec>();
        static bool nodesLoaded;

        static void EnsureNodes()
        {
            if (nodesLoaded) return;
            nodesLoaded = true;
            try
            {
                if (File.Exists(AppPaths.NodesFile))
                {
                    Dictionary<string, object> d = Util.ParseObj(File.ReadAllText(AppPaths.NodesFile, Encoding.UTF8));
                    foreach (KeyValuePair<string, object> kv in d)
                    {
                        Dictionary<string, object> o = kv.Value as Dictionary<string, object>;
                        if (o == null) continue;
                        // 旧版本可能把 443 网页连接误记成节点，这里直接丢弃
                        int ci = kv.Key.LastIndexOf(':');
                        int pp;
                        if (ci > 0 && int.TryParse(kv.Key.Substring(ci + 1), out pp) && Probe.IsWebPort(pp)) continue;
                        NodeRec r = new NodeRec();
                        r.ms = Convert.ToDouble(o["ms"]);
                        r.n = Convert.ToInt32(o["n"]);
                        r.last = Convert.ToString(o["last"]);
                        nodes[kv.Key] = r;
                    }
                }
            }
            catch { }
        }

        static void RecordNode(string endpoint, double ms)
        {
            // 443/80 等网页/接口连接不计入实测节点（它不是游戏线路）
            int ci = endpoint.LastIndexOf(':');
            int wp;
            if (ci > 0 && int.TryParse(endpoint.Substring(ci + 1), out wp) && Probe.IsWebPort(wp)) return;
            lock (nodes)
            {
                EnsureNodes();
                NodeRec r;
                if (!nodes.TryGetValue(endpoint, out r)) { r = new NodeRec(); nodes[endpoint] = r; }
                if (r.ms <= 0 || ms < r.ms) r.ms = ms;
                if (useMemory) { r.n++; r.last = DateTime.Now.ToString("MM-dd HH:mm"); }
                try
                {
                    Dictionary<string, object> outD = new Dictionary<string, object>();
                    foreach (KeyValuePair<string, NodeRec> kv in nodes)
                    {
                        outD[kv.Key] = Util.Obj("ms", kv.Value.ms, "n", kv.Value.n, "last", kv.Value.last);
                    }
                    File.WriteAllText(AppPaths.NodesFile, Util.Js.Serialize(outD), Encoding.UTF8);
                }
                catch { }
                Ui.Send("nodes", NodesPayload());
            }
        }

        public static void NoteNode(string ip, int port, double avg)
        {
            RecordNode(ip + ":" + port, avg);
        }

        public static void ClearNodes()
        {
            lock (nodes)
            {
                EnsureNodes();
                nodes.Clear();
                try { File.WriteAllText(AppPaths.NodesFile, "{}", Encoding.UTF8); } catch { }
            }
            Ui.Send("nodes", NodesPayload());
        }

        public static List<Dictionary<string, object>> NodesPayload()
        {
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            lock (nodes)
            {
                EnsureNodes();
                foreach (KeyValuePair<string, NodeRec> kv in nodes)
                {
                    list.Add(Util.Obj("ep", kv.Key, "ms", Math.Round(kv.Value.ms, 1), "n", kv.Value.n, "last", kv.Value.last ?? ""));
                }
            }
            list.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return Convert.ToDouble(a["ms"]).CompareTo(Convert.ToDouble(b["ms"]));
            });
            return list;
        }
    }

    // ============================================================
    //  游戏优先级守护
    // ============================================================
    public static class Guard
    {
        static volatile bool running;
        static Thread th;

        public static bool IsRunning { get { return running; } }

        public static void Start()
        {
            if (running) return;
            running = true;
            th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }
        public static void Stop() { running = false; }

        static void Loop()
        {
            while (running)
            {
                try
                {
                    int pid = Probe.FindGamePid();
                    if (pid != 0)
                    {
                        IntPtr h = Native.OpenProcess(0x0200, false, pid); // PROCESS_SET_INFORMATION
                        if (h != IntPtr.Zero)
                        {
                            uint cur = Native.GetPriorityClass(h);
                            if (cur == 0x20 || cur == 0x4000 || cur == 0x40) // Normal / BelowNormal / Idle
                            {
                                bool ok = Native.SetPriorityClass(h, 0x80); // HIGH_PRIORITY_CLASS
                                L.Write("Guard set HIGH pid=" + pid + " ok=" + ok);
                            }
                            Native.CloseHandle(h);
                        }
                    }
                }
                catch { }
                Thread.Sleep(5000);
            }
        }
    }

    // ============================================================
    //  实时状态监控（CPU / 内存 / 游戏内存）
    // ============================================================
    public static class Monitor
    {
        static volatile bool running;
        static Thread th;
        public static bool IsRunning { get { return running; } }
        static PerCoreSampler coreSampler = new PerCoreSampler();
        static PerformanceCounterCategory gpuMemCat;
        static PerformanceCounterCategory gpuEngCat;
        static PerformanceCounterCategory netCat;
        static readonly Dictionary<string, PerformanceCounter> gpuPcs = new Dictionary<string, PerformanceCounter>();
        static readonly Dictionary<string, PerformanceCounter> netPcs = new Dictionary<string, PerformanceCounter>();
        static double lastDed = -1, lastShared = -1, lastGpu = -1, lastNetMbps = -1, linkMbps = 0;
        static DateTime lastNetWarn = DateTime.MinValue;
        static long totalVramMb = 0;

        static ulong F64(Native.FILETIME ft) { return ((ulong)ft.high << 32) | ft.low; }

        public static void Start()
        {
            if (running) return;
            running = true;
            th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }
        public static void Stop() { running = false; }

        static void SampleGpu()
        {
            try
            {
                if (gpuMemCat == null) gpuMemCat = new PerformanceCounterCategory("GPU Adapter Memory");
                double ded = 0, sh = 0;
                InstanceDataCollectionCollection cc = gpuMemCat.ReadCategory();
                foreach (InstanceDataCollection idc in cc.Values)
                {
                    string cn = idc.CounterName ?? "";
                    bool isDed = cn.IndexOf("Dedicated", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isSh = cn.IndexOf("Shared", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!isDed && !isSh) continue;
                    foreach (DictionaryEntry e in (IDictionary)idc)
                    {
                        InstanceData d = e.Value as InstanceData;
                        if (d == null) continue;
                        double v = Convert.ToDouble(d.RawValue) / 1048576.0;
                        if (isDed) ded += v; else sh += v;
                    }
                }
                lastDed = ded; lastShared = sh;
            }
            catch { }
            try
            {
                if (gpuEngCat == null) gpuEngCat = new PerformanceCounterCategory("GPU Engine");
                double util = 0;
                string[] names = gpuEngCat.GetInstanceNames();
                for (int i = 0; i < names.Length; i++)
                {
                    string n = names[i];
                    if (n.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    PerformanceCounter pc;
                    if (!gpuPcs.TryGetValue(n, out pc)) { try { pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true); gpuPcs[n] = pc; } catch { continue; } }
                    try { util += pc.NextValue(); } catch { }
                }
                if (gpuPcs.Count > 400)
                {
                    HashSet<string> seen = new HashSet<string>(names);
                    List<string> dead = new List<string>();
                    foreach (string k in gpuPcs.Keys) if (!seen.Contains(k)) dead.Add(k);
                    foreach (string k in dead) { try { gpuPcs[k].Dispose(); } catch { } gpuPcs.Remove(k); }
                }
                lastGpu = Math.Min(100.0, util);
            }
            catch { }
        }

        static void SampleNet()
        {
            try
            {
                if (netCat == null) netCat = new PerformanceCounterCategory("Network Interface");
                string[] names = netCat.GetInstanceNames();
                double bytes = 0;
                for (int i = 0; i < names.Length; i++)
                {
                    string n = names[i];
                    string low = n.ToLowerInvariant();
                    if (low.IndexOf("isatap") >= 0 || low.IndexOf("loopback") >= 0 || low.IndexOf("teredo") >= 0 || low.IndexOf("pseudo") >= 0 || low.IndexOf("tunnel") >= 0 || low.IndexOf("tap") >= 0 || low.IndexOf("virtual") >= 0) continue;
                    PerformanceCounter pc;
                    if (!netPcs.TryGetValue(n, out pc)) { try { pc = new PerformanceCounter("Network Interface", "Bytes Total/sec", n, true); netPcs[n] = pc; } catch { continue; } }
                    try { bytes += pc.NextValue(); } catch { }
                }
                lastNetMbps = bytes * 8.0 / 1000000.0;
            }
            catch { }
        }

        static void CalcLink()
        {
            try
            {
                double sum = 0;
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string d = (ni.Description ?? "").ToLowerInvariant();
                    if (d.IndexOf("tap") >= 0 || d.IndexOf("virtual") >= 0 || d.IndexOf("pseudo") >= 0) continue;
                    if (ni.Speed > 0) sum += ni.Speed / 1000000.0;
                }
                linkMbps = sum;
            }
            catch { }
        }

        static void Loop()
        {
            Native.FILETIME i0, k0, u0, i1, k1, u1;
            Native.GetSystemTimes(out i0, out k0, out u0);
            CalcLink();
            // 显存总量（注册表 qwMemorySize）
            try
            {
                using (Microsoft.Win32.RegistryKey k = Util.OpenKey("HKLM", @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", false))
                {
                    if (k != null)
                    {
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            using (Microsoft.Win32.RegistryKey s = k.OpenSubKey(sub, false))
                            {
                                if (s == null) continue;
                                object desc = s.GetValue("DriverDesc");
                                if (desc == null) continue;
                                object sz = s.GetValue("HardwareInformation.qwMemorySize");
                                if (sz != null) { try { long v = Convert.ToInt64(sz); if (v > totalVramMb) totalVramMb = v / 1048576L; } catch { } }
                            }
                        }
                    }
                }
            }
            catch { }
            int tick = 0;
            while (running)
            {
                Thread.Sleep(1000);
                tick++;
                Native.GetSystemTimes(out i1, out k1, out u1);
                ulong di = F64(i1) - F64(i0);
                ulong dk = F64(k1) - F64(k0);
                ulong du = F64(u1) - F64(u0);
                i0 = i1; k0 = k1; u0 = u1;
                double cpu = 0;
                ulong tot = dk + du;
                if (tot > 0 && tot > di) cpu = 100.0 * (double)(tot - di) / tot;
                Native.MEMORYSTATUSEX ms = Native.MemStatus();
                double totalGb = ms.ullTotalPhys / 1073741824.0;
                double availGb = ms.ullAvailPhys / 1073741824.0;
                double gameMb = 0;
                double gamePrivMb = 0;
                int pid = Probe.FindGamePid();
                if (pid != 0)
                {
                    try { using (Process p = Process.GetProcessById(pid)) { gameMb = p.WorkingSet64 / 1048576.0; gamePrivMb = p.PrivateMemorySize64 / 1048576.0; } } catch { }
                }
                double commitGb = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                double commitLimGb = ms.ullTotalPageFile / 1073741824.0;
                if (tick % 3 == 1) SampleGpu();
                if (tick % 2 == 1) SampleNet();
                if (tick % 30 == 0) CalcLink();
                List<int> cores = new List<int>();
                double[] cu = coreSampler.Sample();
                for (int ci = 0; ci < cu.Length && ci < 32; ci++) cores.Add((int)Math.Round(cu[ci]));
                // 网络占用过高提醒
                if (lastNetMbps > 80 && linkMbps > 0 && lastNetMbps > linkMbps * 0.4 && pid != 0 && (DateTime.Now - lastNetWarn).TotalMinutes >= 10)
                {
                    lastNetWarn = DateTime.Now;
                    string nm = "网络流量较高（当前约 " + lastNetMbps.ToString("0") + " Mbps / 链路 " + linkMbps.ToString("0") + " Mbps）：如有下载/视频/更新在跑，建议暂停，避免延迟抖动";
                    L.Write(nm);
                    Ui.Send("log", Util.Obj("level", "warn", "msg", nm));
                    Ui.Send("pintoast", Util.Obj("msg", nm, "kind", "warn"));
                }
                Ui.Send("monitor", Util.Obj(
                    "cpu", Math.Round(cpu, 1),
                    "memPct", Math.Round(totalGb > 0 ? (totalGb - availGb) / totalGb * 100.0 : 0, 1),
                    "memUsedGb", Math.Round(totalGb - availGb, 1),
                    "memTotalGb", Math.Round(totalGb, 1),
                    "gameMb", Math.Round(gameMb, 1),
                    "gamePrivMb", Math.Round(gamePrivMb, 1),
                    "commitGb", Math.Round(commitGb, 1),
                    "commitLimitGb", Math.Round(commitLimGb, 1),
                    "gpuPct", Math.Round(lastGpu, 1),
                    "vramDedMb", Math.Round(lastDed),
                    "vramSharedMb", Math.Round(lastShared),
                    "vramTotalMb", totalVramMb,
                    "netMbps", Math.Round(lastNetMbps, 1),
                    "linkMbps", Math.Round(linkMbps),
                    "cores", cores,
                    "game", pid != 0));
            }
        }
    }

    // ============================================================
    //  线路体检（路由器段 / 公网段 / 游戏段）
    // ============================================================
    public static class JitterCheck
    {
        static volatile bool running;
        static Thread th;
        public static bool IsRunning { get { return running; } }

        public const int TOTAL_SEC = 30;

        public static string DefaultGateway()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (GatewayIPAddressInformation gw in ni.GetIPProperties().GatewayAddresses)
                    {
                        string s = gw.Address.ToString();
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork && !s.StartsWith("0.")) return s;
                    }
                }
            }
            catch { }
            return "";
        }

        public static void Start()
        {
            if (running) return;
            running = true;
            th = new Thread(Run);
            th.IsBackground = true;
            th.Start();
        }
        public static void Stop() { running = false; }

        static void Run()
        {
            string gwIp = DefaultGateway();
            string gameIp = "";
            int gamePort = 0;
            int pid = Probe.FindGamePid();
            if (pid != 0)
            {
                List<Native.TcpConn> cs = Probe.GamePublicTcp(pid);
                if (cs.Count > 0)
                {
                    Native.TcpConn t = Probe.PickTarget(cs);
                    if (t != null) { gameIp = t.ip; gamePort = t.port; }
                }
            }
            List<double> gws = new List<double>();
            List<double> pubs = new List<double>();
            List<double> games = new List<double>();
            // 公网段探测目标：有些网络会封/限 223.5.5.5，依次换备用公共 DNS
            string pubIp = "";
            string[] pubCands = new string[] { "223.5.5.5", "119.29.29.29", "114.114.114.114" };
            for (int i = 0; i < pubCands.Length; i++)
            {
                if (Native.IcmpPing(pubCands[i], 1000) >= 0) { pubIp = pubCands[i]; break; }
            }
            if (pubIp.Length == 0) pubIp = "223.5.5.5";
            Stopwatch sw = Stopwatch.StartNew();
            int lastSec = -1;
            while (running && sw.Elapsed.TotalSeconds < TOTAL_SEC)
            {
                if (!string.IsNullOrEmpty(gwIp)) { double v = Native.IcmpPing(gwIp, 1000); if (v >= 0) gws.Add(v); }
                { double v = Native.IcmpPing(pubIp, 1000); if (v >= 0) pubs.Add(v); }
                if (!string.IsNullOrEmpty(gameIp)) { double v = Probe.TcpOnce(gameIp, gamePort, 1000); if (v >= 0) games.Add(v); }
                int sec = (int)sw.Elapsed.TotalSeconds;
                if (sec != lastSec)
                {
                    lastSec = sec;
                    Ui.Send("jitterprogress", Util.Obj(
                        "elapsed", sec,
                        "total", TOTAL_SEC,
                        "t", (int)Math.Min(1000, sw.ElapsedMilliseconds * 1000.0 / (TOTAL_SEC * 1000.0)),
                        "samples", Math.Max(gws.Count, Math.Max(pubs.Count, games.Count)),
                        "gwSamples", gws.Count, "pubSamples", pubs.Count, "gameSamples", games.Count));
                }
                Thread.Sleep(800);
            }
            running = false;
            double gwAvg = 0, gwMax = 0, pubAvg = 0, pubMax = 0, gAvg = 0, gMax = 0;
            int gwPeaks = 0, pubPeaks = 0, gPeaks = 0;
            Stats(gws, out gwAvg, out gwMax, out gwPeaks);
            Stats(pubs, out pubAvg, out pubMax, out pubPeaks);
            Stats(games, out gAvg, out gMax, out gPeaks);

            string verdict;
            if (gws.Count == 0 && pubs.Count == 0 && games.Count == 0)
                verdict = "这次一个样本都没采到：检查是否断网，或游戏是否已进入角色。";
            else if (gwPeaks >= 2)
                verdict = "本机 / 路由器段有抖动尖峰（路由器段最高 " + gwMax.ToString("0.#") + "ms）：优先排查 Wi-Fi 信号、路由器负载、后台下载/上传。";
            else if (pubAvg > 0 && gwAvg > 0 && pubAvg - gwAvg > 30)
                verdict = "公网出口段比局域网段高 " + (pubAvg - gwAvg).ToString("0.#") + "ms：瓶颈在宽带出口/运营商侧。";
            else if (gAvg > 0 && pubAvg > 0 && gAvg - pubAvg > 40)
                verdict = "游戏段比公网段高 " + (gAvg - pubAvg).ToString("0.#") + "ms：游戏线路绕路或拥塞，建议用「自动刷线」换一条线路。";
            else if (gPeaks >= 2)
                verdict = "游戏段偶发尖峰（最高 " + gMax.ToString("0.#") + "ms）：多为线路拥塞，可以试试刷线。";
            else
                verdict = "三段延迟都平稳，当前线路质量良好。";

            Ui.Send("jitterdone", Util.Obj(
                "ok", true,
                "gw", Math.Round(gwAvg, 1), "gwMax", Math.Round(gwMax, 1), "gwPeaks", gwPeaks, "gwN", gws.Count,
                "pub", Math.Round(pubAvg, 1), "pubMax", Math.Round(pubMax, 1), "pubPeaks", pubPeaks, "pubN", pubs.Count,
                "game", Math.Round(gAvg, 1), "gameMax", Math.Round(gMax, 1), "gamePeaks", gPeaks, "gameN", games.Count,
                "gwIp", gwIp, "gameIp", gameIp, "gamePort", gamePort,
                "verdict", verdict));
        }

        static void Stats(List<double> v, out double avg, out double max, out int peaks)
        {
            avg = 0; max = 0; peaks = 0;
            if (v.Count == 0) return;
            double sum = 0;
            for (int i = 0; i < v.Count; i++) { sum += v[i]; if (v[i] > max) max = v[i]; }
            avg = sum / v.Count;
            double thr = avg + Math.Max(20, avg * 0.5);
            for (int i = 0; i < v.Count; i++) if (v[i] > thr) peaks++;
        }
    }

    // ============================================================
    //  优化项守护：本工具应用过的项被系统/其它软件改回时，自动重新应用并提示
    // ============================================================
    public static class OptGuard
    {
        static volatile bool running;
        static Thread th;
        public static bool IsRunning { get { return running; } }

        public static void Start()
        {
            if (running) return;
            running = true;
            th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }
        public static void Stop() { running = false; }

        static void Loop()
        {
            int tick = 0;
            while (running)
            {
                Thread.Sleep(1000);
                tick++;
                if (tick < 45) continue; // 每 45 秒检查一次
                tick = 0;
                try
                {
                    if (!Settings.GetBool("optGuard", false)) continue;
                    List<string> ids = Opt.JournalList();
                    if (ids.Count == 0) continue;
                    List<string> keep = new List<string>();
                    List<string> healed = new List<string>();
                    foreach (string id in ids)
                    {
                        if (id.Length == 0) continue;
                        OptItem it = Opt.Find(id);
                        if (it == null || it.revert == null || it.apply == null) continue;
                        OptItemState st = it.check();
                        if (st.state == "on") { keep.Add(id); continue; }
                        if (st.state == "na" || st.state == "ro") { keep.Add(id); continue; }
                        // 状态变成「未应用」→ 判定为被改回，自动重新应用
                        string msg = it.apply();
                        OptItemState st2 = it.check();
                        L.Write("OptGuard re-apply " + id + " -> " + st2.state + " | " + msg);
                        if (st2.state == "on") { healed.Add(it.title); keep.Add(id); }
                    }
                    Settings.Set("appliedIds", string.Join(",", keep.ToArray()));
                    if (healed.Count > 0)
                    {
                        string names = string.Join("；", healed.ToArray());
                        L.Write("OptGuard healed: " + names);
                        Ui.Send("log", Util.Obj("level", "warn", "msg", "守护：检测到 " + healed.Count + " 项被系统/其它软件改回，已自动恢复（" + names + "）"));
                        Ui.Send("optlist", Util.Obj("group", "net", "items", Opt.ListPayload("net")));
                        Ui.Send("optlist", Util.Obj("group", "sys", "items", Opt.ListPayload("sys")));
                    }
                }
                catch (Exception ex) { L.Write("OptGuard err " + ex.Message); }
            }
        }
    }
}
