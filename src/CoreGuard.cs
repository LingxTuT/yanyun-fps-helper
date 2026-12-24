using System;
using System.Threading;

namespace LatencyReducer
{
    // ============================================================
    //  核心守护：把游戏绑大核（P 核）
    //  · 拓扑：Windows 把大核线程排在前面；P 核数 = 逻辑数 − 核心数（带超线程的大小核 CPU）
    //     例：i7-14650HX 16 核 24 线程 → P 核 8 个 ×2 线程 = 逻辑 0~15；E 核 8 个 = 逻辑 16~23
    //  · 只对 yysls 自身设置 CPU 亲和性（限定在大核）；不改动、不影响任何其它程序
    //  · 游戏退出 / 关闭守护时把游戏恢复为原来的亲和性
    // ============================================================
    public static class CoreGuard
    {
        public class Topo
        {
            public int logical;
            public int cores;
            public int pThreads;
            public int eThreads;
            public bool hybrid;
            public long pMask;
            public long eMask;
            public long allMask;
            public string note = "";
        }

        static volatile bool running;
        static Thread th;
        static Topo cached;
        static readonly object lk = new object();
        static int gameOrigPid;
        static IntPtr gameOrigMask = IntPtr.Zero;

        public static Topo Detect()
        {
            Topo t = new Topo();
            t.logical = Environment.ProcessorCount;
            int cores = 0;
            try { int.TryParse(Util.Ps("(Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty NumberOfCores)", 8000).Trim(), out cores); } catch { }
            t.cores = cores;
            t.allMask = (t.logical >= 63) ? long.MaxValue : ((1L << t.logical) - 1);
            if (cores > 0 && t.logical > cores)
            {
                int pCores = t.logical - cores;
                int eCores = cores - pCores;
                if (pCores > 0 && eCores > 0)
                {
                    t.hybrid = true;
                    t.pThreads = pCores * 2;
                    t.eThreads = t.logical - t.pThreads;
                }
            }
            if (t.hybrid)
            {
                t.pMask = (t.pThreads >= 63) ? long.MaxValue : ((1L << t.pThreads) - 1);
                t.eMask = t.allMask & ~t.pMask;
                t.note = "检测到大小核：大核(P) " + (t.pThreads / 2) + " 个 = 逻辑 0~" + (t.pThreads - 1) + "；小核(E) " + t.eThreads + " 个 = 逻辑 " + t.pThreads + "~" + (t.logical - 1);
            }
            else
            {
                t.pThreads = t.logical; t.eThreads = 0;
                t.pMask = t.allMask; t.eMask = 0;
                t.note = "未检测到大小核（或无法识别拓扑）：不绑核（共 " + t.logical + " 个逻辑处理器）";
            }
            return t;
        }

        public static Topo DetectCached()
        {
            lock (lk)
            {
                if (cached == null) cached = Detect();
                return cached;
            }
        }

        public static void Start()
        {
            lock (lk)
            {
                if (running) return;
                running = true;
                th = new Thread(Loop);
                th.IsBackground = true;
                th.Start();
            }
        }

        public static void Stop()
        {
            running = false;
            try { RestoreGame(); } catch { }
        }

        static void Loop()
        {
            while (running)
            {
                try
                {
                    if (!Settings.GetBool("coreGuard", false)) { Thread.Sleep(1000); continue; }
                    Topo t = DetectCached();
                    int pid = Probe.FindGamePid();
                    if (pid != 0)
                    {
                        // 只改游戏自己：绑到大核（非大小核时不绑，保持全部核心）
                        if (t.hybrid)
                        {
                            IntPtr h = Native.OpenProcess(0x0200 | 0x0400, false, pid);
                            if (h != IntPtr.Zero)
                            {
                                try
                                {
                                    IntPtr cur, sys;
                                    if (Native.GetProcessAffinityMask(h, out cur, out sys))
                                    {
                                        long want = t.pMask;
                                        if (cur.ToInt64() != want)
                                        {
                                            if (pid != gameOrigPid) { gameOrigPid = pid; gameOrigMask = cur; }
                                            bool ok = Native.SetProcessAffinityMask(h, new IntPtr(want));
                                            L.Write("CoreGuard game pid=" + pid + " affinity -> " + want.ToString("X") + " ok=" + ok);
                                            Ui.Send("log", Util.Obj("level", "info", "msg", "核心守护：已把游戏绑到大核（P 核，逻辑 0~" + (t.pThreads - 1) + "）"));
                                        }
                                    }
                                }
                                finally { Native.CloseHandle(h); }
                            }
                        }
                    }
                    else
                    {
                        RestoreGame();
                    }
                }
                catch (Exception ex) { L.Write("CoreGuard err " + ex.Message); }
                Thread.Sleep(5000);
            }
        }

        static void RestoreGame()
        {
            if (gameOrigPid == 0) return;
            try
            {
                IntPtr h = Native.OpenProcess(0x0200 | 0x0400, false, gameOrigPid);
                if (h != IntPtr.Zero)
                {
                    try { Native.SetProcessAffinityMask(h, gameOrigMask); } finally { Native.CloseHandle(h); }
                    L.Write("CoreGuard restored game affinity pid=" + gameOrigPid);
                }
            }
            catch { }
            gameOrigPid = 0; gameOrigMask = IntPtr.Zero;
        }
    }
}
