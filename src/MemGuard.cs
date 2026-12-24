using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace LatencyReducer
{
    // ============================================================
    //  内存守护（线程常驻，各项按设置开关独立工作）
    //  ★ 只整理「游戏进程 yysls.exe」的工作集（EmptyWorkingSet），绝不碰其它任何程序
    //    （不会动直播 / 录屏 / 浏览器 / 加速器等后台进程）
    //   · 内存曲线：每 60 秒采样一次（刚启动前 3 个点 5 秒一个）；内存中保留最近 180 个点；
    //                开启 memGuard 时另写 memory.log
    //   · 内存看门狗 memGuard：可用物理 < 3GB 温和整理游戏工作集；
    //                可用 < 1.5GB 或 系统提交 > 88% 强力整理游戏工作集（都只动游戏，仅冷却时间不同）
    //   · 内存预警 memAlert（默认开）：游戏运行时 提交 ≥ 85% 或 可用 < 1.5GB → 提示（10 分钟一次）
    //   · 重启提醒 restartRemindMin：游戏连续运行超过设定分钟 → 提醒重启（每次运行只提醒一次）
    // ============================================================
    public static class MemGuard
    {
        static volatile bool running;
        static Thread th;
        static readonly object curveLk = new object();
        static readonly List<Dictionary<string, object>> curve = new List<Dictionary<string, object>>();
        static DateTime lastSample = DateTime.MinValue;
        static DateTime lastTier1 = DateTime.MinValue;
        static DateTime lastTier2 = DateTime.MinValue;
        static DateTime lastAlert = DateTime.MinValue;
        static DateTime lastRemindedStart = DateTime.MinValue;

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
                try
                {
                    int pid = Probe.FindGamePid();
                    // ---- 每 60 秒：内存曲线（刚启动前 3 个点改成 5 秒一个，方便尽快看到曲线）+ 重启提醒 ----
                    int sampleEvery = 60;
                    lock (curveLk) { if (curve.Count < 3) sampleEvery = 5; }
                    if ((DateTime.Now - lastSample).TotalSeconds >= sampleEvery)
                    {
                        lastSample = DateTime.Now;
                        SampleNow(pid);
                        if (pid != 0 && Settings.GetBool("memGuard", false)) WriteLog();
                        RemindCheck(pid);
                    }
                    // ---- 每 15 秒：内存预警 ----
                    if (tick % 15 == 0) AlertCheck(pid);
                    // ---- 每 2 秒：看门狗分级整理（只整理游戏工作集）----
                    if (tick % 2 == 0 && Settings.GetBool("memGuard", false)) TierTrim(pid);
                }
                catch (Exception ex) { L.Write("MemGuard err " + ex.Message); }
            }
        }

        static void SampleNow(int pid)
        {
            try
            {
                double ws = 0, priv = 0;
                if (pid != 0)
                {
                    try { using (Process p = Process.GetProcessById(pid)) { ws = p.WorkingSet64 / 1048576.0; priv = p.PrivateMemorySize64 / 1048576.0; } } catch { }
                }
                Native.MEMORYSTATUSEX ms = Native.MemStatus();
                double free = ms.ullAvailPhys / 1073741824.0;
                double commit = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                double lim = ms.ullTotalPageFile / 1073741824.0;
                Dictionary<string, object> pt = Util.Obj(
                    "t", DateTime.Now.ToString("HH:mm"),
                    "ws", Math.Round(ws), "cm", Math.Round(priv),
                    "fr", Math.Round(free, 1), "sc", Math.Round(commit, 1), "sl", Math.Round(lim, 1), "g", pid != 0 ? 1 : 0);
                lock (curveLk)
                {
                    curve.Add(pt);
                    while (curve.Count > 180) curve.RemoveAt(0);
                }
                Ui.Send("memcurve", CurvePayload());
            }
            catch { }
        }

        public static Dictionary<string, object> CurvePayload()
        {
            lock (curveLk)
            {
                return Util.Obj("samples", new List<Dictionary<string, object>>(curve));
            }
        }

        static void WriteLog()
        {
            try
            {
                double ws = 0, priv = 0;
                int pid = Probe.FindGamePid();
                if (pid != 0)
                {
                    try { using (Process p = Process.GetProcessById(pid)) { ws = p.WorkingSet64 / 1048576.0; priv = p.PrivateMemorySize64 / 1048576.0; } } catch { }
                }
                Native.MEMORYSTATUSEX ms = Native.MemStatus();
                double free = ms.ullAvailPhys / 1073741824.0;
                double commit = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                double lim = ms.ullTotalPageFile / 1073741824.0;
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  game=" + (pid != 0 ? "yes" : "no")
                    + "  gameWS=" + ws.ToString("0") + "MB  gameCommit=" + priv.ToString("0") + "MB"
                    + "  free=" + free.ToString("0.0") + "GB  commit=" + commit.ToString("0.0") + "/" + lim.ToString("0.0") + "GB";
                File.AppendAllText(AppPaths.MemLogFile, line + "\r\n", Encoding.UTF8);
            }
            catch { }
        }

        static void RemindCheck(int pid)
        {
            try
            {
                int mins = Settings.GetInt("restartRemindMin", 120);
                if (mins <= 0 || pid == 0) return;
                DateTime st = DateTime.MinValue;
                try { using (Process p = Process.GetProcessById(pid)) st = p.StartTime; } catch { return; }
                if (st == lastRemindedStart) return;
                double played = (DateTime.Now - st).TotalMinutes;
                if (played < mins) return;
                lastRemindedStart = st;
                double priv = 0;
                try { using (Process p = Process.GetProcessById(pid)) priv = p.PrivateMemorySize64 / 1048576.0; } catch { }
                string m = "已连续游玩 " + (int)played + " 分钟（游戏提交内存 " + (priv / 1024.0).ToString("0.0") + " GB）——建议重启游戏释放内存；体检诊断页有「重启游戏」按钮";
                L.Write("Remind: " + m);
                Ui.Send("log", Util.Obj("level", "warn", "msg", m));
                Ui.Send("pintoast", Util.Obj("msg", m, "kind", "warn"));
                Ui.Notify("燕云帧率延迟小助手 · 重启提醒", m);
            }
            catch { }
        }

        static void AlertCheck(int pid)
        {
            try
            {
                if (!Settings.GetBool("memAlert", true)) return;
                if (pid == 0) return;
                if ((DateTime.Now - lastAlert).TotalMinutes < 10) return;
                Native.MEMORYSTATUSEX ms = Native.MemStatus();
                double free = ms.ullAvailPhys / 1073741824.0;
                double commit = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                double lim = ms.ullTotalPageFile / 1073741824.0;
                double pct = lim > 0 ? commit * 100.0 / lim : 0;
                if (pct < 85 && free >= 1.5) return;
                lastAlert = DateTime.Now;
                string m = "内存预警：系统提交 " + commit.ToString("0.0") + "/" + lim.ToString("0.0") + " GB（" + pct.ToString("0") + "%），可用物理 " + free.ToString("0.0")
                    + " GB —— 接近上限容易卡顿/闪退，建议尽快重启游戏（体检诊断页 → 重启游戏）";
                L.Write(m);
                Ui.Send("log", Util.Obj("level", "warn", "msg", m));
                Ui.Send("pintoast", Util.Obj("msg", m, "kind", "warn"));
                Ui.Notify("燕云帧率延迟小助手 · 内存预警", m);
            }
            catch { }
        }

        // 只整理指定进程（游戏）的工作集：EmptyWorkingSet 把该进程不常用页面挪出物理内存，
        // 不会结束进程、不会丢数据、不会影响其它任何程序
        static bool TrimPid(int pid, out double beforeMb, out double afterMb)
        {
            beforeMb = 0; afterMb = 0;
            try { using (Process p = Process.GetProcessById(pid)) beforeMb = p.WorkingSet64 / 1048576.0; } catch { return false; }
            IntPtr h = Native.OpenProcess(0x0100 | 0x0400, false, pid);
            if (h == IntPtr.Zero) return false;
            bool ok = Native.EmptyWorkingSet(h);
            Native.CloseHandle(h);
            try { using (Process p = Process.GetProcessById(pid)) afterMb = p.WorkingSet64 / 1048576.0; } catch { }
            return ok;
        }

        static double CfgD(string k, double def)
        {
            try { return Convert.ToDouble(Settings.Get(k, def)); } catch { return def; }
        }

        static void TierTrim(int pid)
        {
            try
            {
                if (pid == 0) return;
                Native.MEMORYSTATUSEX ms = Native.MemStatus();
                double free = ms.ullAvailPhys / 1073741824.0;
                double commit = (ms.ullTotalPageFile - ms.ullAvailPageFile) / 1073741824.0;
                double lim = ms.ullTotalPageFile / 1073741824.0;
                double pct = lim > 0 ? commit * 100.0 / lim : 0;
                // 阈值可调（体检诊断页）：温和 wgLoose / 强力 wgStrong / 提交阈值 wgCommit(%)
                double loose = CfgD("wgLoose", 3.0), strong = CfgD("wgStrong", 1.5), commitPct = CfgD("wgCommit", 88.0);
                // 百业战模式期间「放宽」：阈值下调、提交阈值上调，避免战斗中途整理造成卡顿（进战前已自动整理一次）
                if (Settings.GetBool("battleOn", false))
                {
                    loose = Math.Min(loose, 1.0);
                    strong = Math.Min(strong, 0.6);
                    commitPct = Math.Max(commitPct, 95.0);
                }
                bool tier2 = free < strong || pct > commitPct;
                if (tier2)
                {
                    if ((DateTime.Now - lastTier2).TotalMinutes < 3) return;
                    double gb, ga;
                    if (!TrimPid(pid, out gb, out ga)) return;
                    lastTier2 = DateTime.Now;
                    string m = "内存看门狗【强力】：可用 " + free.ToString("0.0") + " GB / 提交 " + pct.ToString("0") + "% → 已整理游戏工作集 "
                        + gb.ToString("0") + "→" + ga.ToString("0") + " MB（只整理游戏进程，不动任何其它程序；提交内存不变）";
                    L.Write(m);
                    Ui.Send("log", Util.Obj("level", "warn", "msg", m));
                    Ui.Send("pintoast", Util.Obj("msg", m, "kind", "warn"));
                }
                else if (free < loose)
                {
                    if ((DateTime.Now - lastTier1).TotalMinutes < 5) return;
                    double gb, ga;
                    if (!TrimPid(pid, out gb, out ga)) return;
                    lastTier1 = DateTime.Now;
                    string m = "内存看门狗【温和】：可用 " + free.ToString("0.0") + " GB → 已整理游戏工作集 " + gb.ToString("0") + "→" + ga.ToString("0") + " MB（只整理游戏进程，不动任何其它程序）";
                    L.Write(m);
                    Ui.Send("log", Util.Obj("level", "info", "msg", m));
                }
            }
            catch { }
        }

        // 手动「整理游戏内存」：只对 yysls.exe 做工作集整理
        public static Dictionary<string, object> TrimGameNow()
        {
            int pid = Probe.FindGamePid();
            if (pid == 0) return Util.Obj("ok", false, "msg", "燕云十六声没在运行，无需整理");
            double before = 0, after = 0;
            try { using (Process p = Process.GetProcessById(pid)) before = p.WorkingSet64 / 1048576.0; } catch { }
            IntPtr h = Native.OpenProcess(0x0100 | 0x0400, false, pid);
            if (h == IntPtr.Zero) return Util.Obj("ok", false, "msg", "打不开游戏进程（需要管理员权限，或游戏以更高权限运行）");
            bool ok = Native.EmptyWorkingSet(h);
            Native.CloseHandle(h);
            try { using (Process p = Process.GetProcessById(pid)) after = p.WorkingSet64 / 1048576.0; } catch { }
            string msg = "已整理游戏工作集：" + before.ToString("0") + " MB → " + after.ToString("0") + " MB（释放 " + Math.Max(0, before - after).ToString("0") + " MB 物理内存；只动游戏进程，其它程序不受影响；提交内存不变）";
            L.Write("TrimGameNow ok=" + ok + " " + before.ToString("0") + "->" + after.ToString("0"));
            return Util.Obj("ok", ok && (before - after) > 1, "msg", msg, "before", Math.Round(before), "after", Math.Round(after));
        }
    }
}
