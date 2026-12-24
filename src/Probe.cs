using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace LatencyReducer
{
    public class TcpStat
    {
        public double avg;
        public double jitter;
        public double min;
        public double max;
        public double loss;
        public int ok;
        public int total;
        public string ip;
        public int port;
        public double connectMs; // 单次 TCP 建连耗时（用于挑选目标）
    }

    public static class Probe
    {
        static readonly string[] GameNames = new string[] { "yysls", "yysls_x64", "WhereWindsMeet" };

        public static int FindGamePid()
        {
            for (int i = 0; i < GameNames.Length; i++)
            {
                try
                {
                    Process[] ps = Process.GetProcessesByName(GameNames[i]);
                    if (ps.Length > 0)
                    {
                        int pid = ps[0].Id;
                        for (int k = 0; k < ps.Length; k++) { try { ps[k].Dispose(); } catch { } }
                        return pid;
                    }
                }
                catch { }
            }
            return 0;
        }

        public static string FindGamePath()
        {
            try
            {
                int pid = FindGamePid();
                if (pid == 0) return "";
                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        string f = p.MainModule.FileName;
                        if (!string.IsNullOrEmpty(f)) return f;
                    }
                }
                catch { }
                return Native.QueryProcessPath(pid);
            }
            catch { return ""; }
        }

        // ===== 找游戏安装位置（用于一键启动 / 全屏优化 / DSCP 标记） =====
        public static string FindGameExe()
        {
            string cached = "";
            try { cached = Convert.ToString(Settings.Get("gameExe", "")); } catch { }
            if (!string.IsNullOrEmpty(cached) && File.Exists(cached)) return cached;

            string p = FindGamePath();
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) { try { Settings.Set("gameExe", p); } catch { } return p; }

            // 1) 卸载项 / App Paths 注册表
            string[] roots = new string[] {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"
            };
            string[] hives = new string[] { "HKLM", "HKCU" };
            for (int h = 0; h < hives.Length; h++)
            {
                for (int r = 0; r < roots.Length; r++)
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = Util.OpenKey(hives[h], roots[r], false))
                        {
                            if (k == null) continue;
                            foreach (string sub in k.GetSubKeyNames())
                            {
                                using (Microsoft.Win32.RegistryKey s = k.OpenSubKey(sub, false))
                                {
                                    if (s == null) continue;
                                    string dn = Convert.ToString(s.GetValue("DisplayName") ?? s.GetValue("") ?? "");
                                    string loc = Convert.ToString(s.GetValue("InstallLocation") ?? "");
                                    string icon = Convert.ToString(s.GetValue("DisplayIcon") ?? "");
                                    bool hit = dn.IndexOf("yysls", StringComparison.OrdinalIgnoreCase) >= 0
                                        || dn.IndexOf("燕云") >= 0
                                        || dn.IndexOf("Where Winds Meet", StringComparison.OrdinalIgnoreCase) >= 0
                                        || loc.IndexOf("yysls", StringComparison.OrdinalIgnoreCase) >= 0
                                        || icon.IndexOf("yysls", StringComparison.OrdinalIgnoreCase) >= 0;
                                    if (!hit) continue;
                                    string exe = IconToExe(icon);
                                    if (exe.Length > 0 && File.Exists(exe)) { try { Settings.Set("gameExe", exe); } catch { } return exe; }
                                    if (loc.Length > 0)
                                    {
                                        string found = SearchYysls(loc.TrimEnd('\\'));
                                        if (found.Length > 0) { try { Settings.Set("gameExe", found); } catch { } return found; }
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            // 2) 常见位置：各固定盘根目录 + Program Files / Games / SteamLibrary 等
            try
            {
                string[] parents = new string[] { "", "Program Files", "Program Files (x86)", "Games", "Game", "WeGameApps", "SteamLibrary\\steamapps\\common", "Program Files (x86)\\Steam\\steamapps\\common", "Program Files\\Steam\\steamapps\\common" };
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                    string root = d.RootDirectory.FullName;
                    for (int pi = 0; pi < parents.Length; pi++)
                    {
                        string baseDir = parents[pi].Length == 0 ? root : Path.Combine(root, parents[pi]);
                        string found = ScanGameDirs(baseDir);
                        if (found.Length > 0) { try { Settings.Set("gameExe", found); } catch { } return found; }
                    }
                }
            }
            catch { }
            return "";
        }

        static string ScanGameDirs(string baseDir)
        {
            if (string.IsNullOrEmpty(baseDir)) return "";
            try
            {
                if (!Directory.Exists(baseDir)) return "";
                string[] dirs = Directory.GetDirectories(baseDir);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string nm = Path.GetFileName(dirs[i]).ToLowerInvariant();
                    if (nm.IndexOf("yysls") < 0 && nm.IndexOf("燕云") < 0 && nm.IndexOf("wherewinds") < 0) continue;
                    string found = SearchYysls(dirs[i]);
                    if (found.Length > 0) return found;
                }
            }
            catch { }
            return "";
        }

        static string IconToExe(string icon)
        {
            if (string.IsNullOrEmpty(icon)) return "";
            string s = icon.Trim();
            int c = s.IndexOf(',');
            if (c > 0) s = s.Substring(0, c);
            return s.Trim().Trim('"');
        }

        static string SearchYysls(string dir)
        {
            try
            {
                Queue<string> q = new Queue<string>();
                Queue<int> qd = new Queue<int>();
                q.Enqueue(dir); qd.Enqueue(0);
                int visited = 0;
                while (q.Count > 0 && visited < 5000)
                {
                    string d = q.Dequeue(); int dep = qd.Dequeue(); visited++;
                    try { string f = Path.Combine(d, "yysls.exe"); if (File.Exists(f)) return f; } catch { }
                    if (dep >= 7) continue;
                    string[] subs;
                    try { subs = Directory.GetDirectories(d); } catch { continue; }
                    for (int i = 0; i < subs.Length; i++)
                    {
                        string nm = Path.GetFileName(subs[i]).ToLowerInvariant();
                        if (nm == "content" || nm == "paks" || nm == "saved" || nm == "logs") continue;
                        q.Enqueue(subs[i]); qd.Enqueue(dep + 1);
                    }
                }
            }
            catch { }
            return "";
        }

        public static bool IsPublicIp(string ip)
        {
            IPAddress a;
            if (!IPAddress.TryParse(ip, out a)) return false;
            byte[] b = a.GetAddressBytes();
            if (b.Length != 4) return false;
            if (b[0] == 10 || b[0] == 127 || b[0] == 0) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
            if (b[0] >= 224) return false;
            return true;
        }

        // ===== 线路识别 =====
        // 燕云常挂：对局/登录网关走非常规端口（实测 21308；论剑 11802），而 443/80 是网页/接口连接
        // （商城、活动、鉴权等），它的握手快不代表游戏内延迟低，不能当「当前线路」。
        public static readonly int[] KnownGamePorts = new int[] { 21308, 11802 };
        public static bool IsWebPort(int port) { return port == 80 || port == 443 || port == 8080 || port == 8443; }
        public static bool IsKnownGamePort(int port)
        {
            for (int i = 0; i < KnownGamePorts.Length; i++) if (KnownGamePorts[i] == port) return true;
            return false;
        }

        static readonly Dictionary<string, DateTime> firstSeen = new Dictionary<string, DateTime>();
        static readonly object seenLk = new object();
        static void TouchSeen(List<Native.TcpConn> conns)
        {
            DateTime now = DateTime.UtcNow;
            lock (seenLk)
            {
                foreach (Native.TcpConn c in conns)
                {
                    string k = c.pid + "|" + c.ip + ":" + c.port;
                    if (!firstSeen.ContainsKey(k)) firstSeen[k] = now;
                }
                if (firstSeen.Count > 240)
                {
                    List<string> ks = new List<string>(firstSeen.Keys);
                    foreach (string k in ks) if ((now - firstSeen[k]).TotalMinutes > 30) firstSeen.Remove(k);
                }
            }
        }
        public static double AgeSec(Native.TcpConn c)
        {
            lock (seenLk)
            {
                DateTime t;
                if (firstSeen.TryGetValue(c.pid + "|" + c.ip + ":" + c.port, out t)) return (DateTime.UtcNow - t).TotalSeconds;
            }
            return 0;
        }
        // 游戏线路候选：去掉 80/443/8080/8443 这些网页/接口端口
        public static List<Native.TcpConn> GameLineCandidates(List<Native.TcpConn> conns, bool fallbackAll)
        {
            List<Native.TcpConn> list = new List<Native.TcpConn>();
            foreach (Native.TcpConn c in conns) if (!IsWebPort(c.port)) list.Add(c);
            if (list.Count == 0 && fallbackAll) list.AddRange(conns);
            return list;
        }

        public static List<Native.TcpConn> GamePublicTcp(int pid)
        {
            List<Native.TcpConn> res = new List<Native.TcpConn>();
            foreach (Native.TcpConn c in Native.GetTcpConns((uint)pid))
            {
                if (c.state != 5) continue;
                if (!IsPublicIp(c.ip)) continue;
                res.Add(c);
            }
            TouchSeen(res);
            return res;
        }

        public static double TcpOnce(string ip, int port, int timeoutMs)
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect(ip, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return -1;
                    c.EndConnect(ar);
                    sw.Stop();
                    return sw.Elapsed.TotalMilliseconds;
                }
            }
            catch { return -1; }
        }

        public static TcpStat Tcping(string ip, int port, int count, int intervalMs, int timeoutMs)
        {
            List<double> sws = new List<double>();
            int fail = 0;
            for (int i = 0; i < count; i++)
            {
                double ms = TcpOnce(ip, port, timeoutMs);
                if (ms >= 0) sws.Add(ms); else fail++;
                if (i < count - 1) Thread.Sleep(intervalMs);
            }
            return Summarize(sws, fail, count, ip, port);
        }

        public static TcpStat Summarize(List<double> sws, int fail, int total, string ip, int port)
        {
            TcpStat st = new TcpStat();
            st.ip = ip; st.port = port; st.total = total; st.ok = sws.Count;
            st.loss = total > 0 ? fail * 100.0 / total : 100;
            if (sws.Count == 0) { st.avg = -1; st.min = -1; st.max = -1; st.jitter = -1; return st; }
            double sum = 0, mn = double.MaxValue, mx = 0;
            for (int i = 0; i < sws.Count; i++)
            {
                sum += sws[i];
                if (sws[i] < mn) mn = sws[i];
                if (sws[i] > mx) mx = sws[i];
            }
            st.avg = sum / sws.Count;
            st.min = mn;
            st.max = mx;
            if (sws.Count > 1)
            {
                double j = 0;
                for (int i = 1; i < sws.Count; i++) j += Math.Abs(sws[i] - sws[i - 1]);
                st.jitter = j / (sws.Count - 1);
            }
            else st.jitter = 0;
            return st;
        }

        // 在游戏的所有对外连接中，找出「当前线路」：
        //   1) 只从非常规端口（排除 443/80 等网页/接口连接）里选；
        //   2) 已知游戏端口（21308/11802）优先；
        //   3) 同优先级下，建立时间更久的连接优先（对局连接是长连接，网页连接多为瞬时）；
        //   4) 再按延迟低排序。
        public static Native.TcpConn PickTarget(List<Native.TcpConn> conns)
        {
            if (conns == null || conns.Count == 0) return null;
            List<Native.TcpConn> cands = GameLineCandidates(conns, true);
            Native.TcpConn best = null;
            double bestScore = double.MaxValue;
            HashSet<string> seen = new HashSet<string>();
            int tried = 0;
            foreach (Native.TcpConn c in cands)
            {
                string key = c.ip + ":" + c.port;
                if (!seen.Add(key)) continue;
                double ms = TcpOnce(c.ip, c.port, 1200);
                if (ms < 0) ms = 9999;
                int known = IsKnownGamePort(c.port) ? 0 : 1;
                double age = Math.Min(AgeSec(c), 7200);
                double score = known * 1e7 - age * 100 + ms;
                if (score < bestScore) { bestScore = score; best = c; }
                tried++;
                if (tried >= 8) break;
            }
            if (best == null) best = conns[0];
            return best;
        }

        public static string DescribeConn(Native.TcpConn c)
        {
            if (c == null) return "";
            return c.ip + ":" + c.port;
        }
    }

    // ============================================================
    //  防火墙临时拦截规则
    // ============================================================
    public static class Firewall
    {
        public const string TempRule = "LatencyReducer_TempBlock";

        public static bool AddBlock(string ruleName, List<string> ips)
        {
            if (ips == null || ips.Count == 0) return false;
            string ipList = string.Join(",", ips.ToArray());
            string outp = Util.RunHidden("netsh.exe",
                "advfirewall firewall add rule name=\"" + ruleName + "\" dir=out action=block remoteip=" + ipList +
                " enable=yes profile=any protocol=any", 8000);
            string show = Util.RunHidden("netsh.exe", "advfirewall firewall show rule name=\"" + ruleName + "\"", 8000);
            bool ok = show.IndexOf(ruleName, StringComparison.OrdinalIgnoreCase) >= 0;
            L.Write("Firewall add " + ipList + " ok=" + ok + " out=" + outp.Replace("\r", " ").Replace("\n", " "));
            return ok;
        }

        public static void Delete(string ruleName)
        {
            Util.RunHidden("netsh.exe", "advfirewall firewall delete rule name=\"" + ruleName + "\"", 8000);
        }

        public static bool Exists(string ruleName)
        {
            string show = Util.RunHidden("netsh.exe", "advfirewall firewall show rule name=\"" + ruleName + "\"", 8000);
            return show.IndexOf(ruleName, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
