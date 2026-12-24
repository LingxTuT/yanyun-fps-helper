using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace LatencyReducer
{
    // ============================================================
    //  战斗帧时间监测（ETW 实时消费，只读）
    //  · 开启一个 ETW 实时会话，启用 Microsoft-Windows-DXGI 提供程序，
    //    读取 dxgi 的 Present 事件（Event ID 42）→ 相邻两次 Present 的时间差 = 帧时间
    //  · 只统计「游戏进程 yysls.exe」的 Present，不注入游戏、不读游戏内存
    //  · 每秒输出：FPS、平均帧时间、1% low、最大帧时间、掉帧尖峰次数（帧时间 > 2× 中位数）
    //  · 需要管理员权限（ETW 实时会话）；失败时给出状态但不影响其它功能
    // ============================================================
    public static class FrameMon
    {
        const string SessionName = "YanYunFrameMon_v1";
        const uint PROCESS_TRACE_MODE_REAL_TIME = 0x100;
        const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        // 实测（Win11 22631）：EVENT_TRACE_LOGFILEW 的 EventRecordCallback 字段偏移 = 424
        const int OFF_LOGGER_NAME = 8;
        const int OFF_MODE = 28;
        const int OFF_RECORD_CALLBACK = 424;
        const int OFF_RECORD_PID = 12;
        const int OFF_RECORD_EVENTID = 40;
        const int OFF_RECORD_TIME = 16;
        const int DXGI_PRESENT_START = 42;

        static readonly Guid DxgiProvider = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint StartTraceW(out ulong TraceHandle, string InstanceName, IntPtr Properties);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint ControlTraceW(ulong TraceHandle, string InstanceName, IntPtr Properties, uint ControlCode);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern uint EnableTraceEx2(ulong TraceHandle, ref Guid ProviderId, uint ControlCode, byte Level, ulong MatchAnyKeyword, ulong MatchAllKeyword, uint Timeout, IntPtr EnableParameters);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr OpenTraceW(IntPtr Logfile);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern uint ProcessTrace(IntPtr HandleArray, uint HandleCount, IntPtr StartTime, IntPtr EndTime);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern uint CloseTrace(ulong TraceHandle);

        delegate void EventRecordCallback(IntPtr EventRecord);

        static EventRecordCallback cbKeep;          // 防止委托被 GC
        static volatile bool running;
        static Thread worker;
        static volatile int gamePid;
        static readonly object lk = new object();
        static readonly long[] ring = new long[8192];
        static int ringHead, ringCount;
        static volatile string state = "off";
        static volatile string stateMsg = "";
        static int lastFps, lastLow, lastSpikes;
        static double lastMs, lastMaxMs;
        static readonly List<double> history = new List<double>(); // 每秒平均帧时间，最多 60 个
        static long seenEvents = 0, matchedEvents = 0;
        static int lastSeenId = -1, lastSeenPid = -1;
        static long lastMatchedTs = 0;

        public static bool IsRunning { get { return running; } }

        public static Dictionary<string, object> StatusPayload()
        {
            return Util.Obj("on", running, "state", state, "msg", stateMsg,
                "fps", lastFps, "ms", lastMs, "low", lastLow, "max", lastMaxMs, "spikes", lastSpikes,
                "curve", CurveCopy());
        }

        static List<double> CurveCopy()
        {
            lock (lk) { return new List<double>(history); }
        }

        static void SendState()
        {
            Ui.Send("framemon", StatusPayload());
        }

        public static void Start()
        {
            if (running) return;
            running = true;
            state = "starting"; stateMsg = "";
            gamePid = 0;
            lock (lk) { ringHead = 0; ringCount = 0; history.Clear(); }
            lastFps = 0; lastLow = 0; lastSpikes = 0; lastMs = 0; lastMaxMs = 0;
            SendState();
            worker = new Thread(Loop);
            worker.IsBackground = true;
            worker.Start();
        }

        public static void Stop()
        {
            if (!running) return;
            running = false;
            state = "off"; stateMsg = "";
            lastFps = 0; lastMs = 0; lastLow = 0; lastSpikes = 0; lastMaxMs = 0;
            SendState();
        }

        static IntPtr BuildProps(string name)
        {
            int total = 1024;
            IntPtr p = Marshal.AllocHGlobal(total);
            for (int i = 0; i < total; i++) Marshal.WriteByte(p, i, 0);
            Marshal.WriteInt32(p, 0, total);                                   // Wnode.BufferSize
            byte[] gb = new Guid("7B1C9D42-5A61-4E7B-9E2D-3F8A6C1D5B90").ToByteArray();
            Marshal.Copy(gb, 0, (IntPtr)(p.ToInt64() + 24), 16);                // Wnode.Guid
            Marshal.WriteInt32(p, 40, 1);                                      // Wnode.ClientContext = QPC
            Marshal.WriteInt32(p, 44, 0x00020000);                             // Wnode.Flags = TRACED_GUID
            Marshal.WriteInt32(p, 48, 64);                                     // BufferSize
            Marshal.WriteInt32(p, 52, 64);                                     // MinimumBuffers
            Marshal.WriteInt32(p, 56, 128);                                    // MaximumBuffers
            Marshal.WriteInt32(p, 64, 0x100);                                  // LogFileMode = REAL_TIME
            Marshal.WriteInt32(p, 68, 1);                                      // FlushTimer = 1s
            Marshal.WriteInt32(p, 112, 0);                                     // LogFileNameOffset
            Marshal.WriteInt32(p, 116, 120);                                   // LoggerNameOffset
            byte[] nb = Encoding.Unicode.GetBytes(name + "\0");
            Marshal.Copy(nb, 0, (IntPtr)(p.ToInt64() + 120), nb.Length);
            return p;
        }

        static void OnRecord(IntPtr rec)
        {
            try
            {
                int id = Marshal.ReadInt16(rec, OFF_RECORD_EVENTID);
                int pid = Marshal.ReadInt32(rec, OFF_RECORD_PID);
                seenEvents++;
                lastSeenId = id; lastSeenPid = pid;
                if (id != DXGI_PRESENT_START) return;
                int gp = gamePid;
                if (gp == 0 || pid != gp) return;
                matchedEvents++;
                long ts = Marshal.ReadInt64(rec, OFF_RECORD_TIME);
                lastMatchedTs = ts;
                lock (lk)
                {
                    ring[ringHead] = ts;
                    ringHead = (ringHead + 1) % ring.Length;
                    if (ringCount < ring.Length) ringCount++;
                }
            }
            catch { }
        }

        static void Loop()
        {
            IntPtr props = IntPtr.Zero;
            IntPtr lf = IntPtr.Zero;
            IntPtr namePtr = IntPtr.Zero;
            ulong hTrace = 0;
            try
            {
                if (!Util.IsAdmin())
                {
                    state = "noadmin"; stateMsg = "需要管理员权限（ETW 帧时间采集）";
                    running = false; SendState();
                    return;
                }
                props = BuildProps(SessionName);
                // 先清掉上次异常退出可能残留的同名会话
                try { ControlTraceW(0, SessionName, props, 1); } catch { }
                uint r = StartTraceW(out hTrace, SessionName, props);
                if (r != 0)
                {
                    state = "error"; stateMsg = "ETW 会话启动失败（错误码 " + r + "）";
                    L.Write("FrameMon StartTrace failed " + r);
                    running = false; SendState();
                    return;
                }
                Guid prov = DxgiProvider;
                uint r2 = EnableTraceEx2(hTrace, ref prov, 1, 5, 0xFFFFFFFFFFFFFFFFUL, 0, 0, IntPtr.Zero);
                if (r2 != 0)
                {
                    state = "error"; stateMsg = "启用 DXGI 事件失败（错误码 " + r2 + "）";
                    L.Write("FrameMon EnableTraceEx2 failed " + r2);
                    try { ControlTraceW(0, SessionName, props, 1); } catch { }
                    running = false; SendState();
                    return;
                }
                lf = Marshal.AllocHGlobal(1024);
                for (int i = 0; i < 1024; i++) Marshal.WriteByte(lf, i, 0);
                namePtr = Marshal.StringToHGlobalUni(SessionName);
                Marshal.WriteIntPtr(lf, OFF_LOGGER_NAME, namePtr);
                Marshal.WriteInt32(lf, OFF_MODE, (int)(PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD));
                cbKeep = new EventRecordCallback(OnRecord);
                IntPtr cbPtr = Marshal.GetFunctionPointerForDelegate(cbKeep);
                Marshal.WriteIntPtr(lf, OFF_RECORD_CALLBACK, cbPtr);

                IntPtr th = OpenTraceW(lf);
                if (th == IntPtr.Zero || th == new IntPtr(-1))
                {
                    int err = Marshal.GetLastWin32Error();
                    state = "error"; stateMsg = "打开实时跟踪失败（错误码 " + err + "）";
                    L.Write("FrameMon OpenTrace failed " + err);
                    try { ControlTraceW(0, SessionName, props, 1); } catch { }
                    running = false; SendState();
                    return;
                }
                ulong thv = (ulong)th.ToInt64();
                IntPtr arr = Marshal.AllocHGlobal(8);
                Marshal.WriteInt64(arr, 0, th.ToInt64());
                Thread pt = new Thread(delegate()
                {
                    try { ProcessTrace(arr, 1, IntPtr.Zero, IntPtr.Zero); } catch { }
                });
                pt.IsBackground = true;
                pt.Start();
                state = "ok"; stateMsg = "";
                SendState();
                L.Write("FrameMon ETW started");

                while (running)
                {
                    Thread.Sleep(1000);
                    if (!running) break;
                    int pid = Probe.FindGamePid();
                    gamePid = pid;
                    ComputeAndSend(pid);
                }
            }
            catch (Exception ex)
            {
                state = "error"; stateMsg = "帧时间监测异常：" + ex.Message;
                L.Write("FrameMon err " + ex);
                running = false;
                try { SendState(); } catch { }
            }
            finally
            {
                try { CloseTrace(hTrace); } catch { }
                Thread.Sleep(200);
                try { if (props != IntPtr.Zero) ControlTraceW(0, SessionName, props, 1); } catch { }
                try { if (lf != IntPtr.Zero) Marshal.FreeHGlobal(lf); } catch { }
                try { if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr); } catch { }
                try { if (props != IntPtr.Zero) Marshal.FreeHGlobal(props); } catch { }
                L.Write("FrameMon stopped");
            }
        }

        static void ComputeAndSend(int pid)
        {
            try
            {
                // ETW EventHeader.TimeStamp 为 100ns 刻度（FILETIME 基准），与 Stopwatch 不同源 →
                // 以“最新一个 Present 的时间戳”为窗口右端，按 1 秒（1e7 × 100ns）向前取帧
                const double ETW_FREQ = 10000000.0;
                long newest = 0;
                lock (lk)
                {
                    if (ringCount > 0) newest = ring[(ringHead - 1 + ring.Length) % ring.Length];
                }
                long winStart = newest - (long)ETW_FREQ;
                List<long> ts = new List<long>(512);
                lock (lk)
                {
                    for (int i = 0; i < ringCount; i++)
                    {
                        int idx = (ringHead - 1 - i + ring.Length * 2) % ring.Length;
                        long t = ring[idx];
                        if (t < winStart) break;
                        ts.Add(t);
                    }
                }
                int fps = 0, low = 0, spikes = 0;
                double avgMs = 0, maxMs = 0;
                if (pid != 0 && ts.Count >= 3)
                {
                    ts.Sort();
                    double spanMs = (ts[ts.Count - 1] - ts[0]) * 1000.0 / ETW_FREQ;
                    double[] deltas = new double[ts.Count - 1];
                    for (int i = 1; i < ts.Count; i++) deltas[i - 1] = (ts[i] - ts[i - 1]) * 1000.0 / ETW_FREQ;
                    Array.Sort(deltas);
                    double med = deltas[deltas.Length / 2];
                    double sum = 0;
                    for (int i = 0; i < deltas.Length; i++) sum += deltas[i];
                    avgMs = sum / deltas.Length;
                    maxMs = deltas[deltas.Length - 1];
                    double p99 = deltas[Math.Min(deltas.Length - 1, (int)(deltas.Length * 0.99))];
                    fps = spanMs > 50 ? (int)Math.Round((ts.Count - 1) * 1000.0 / spanMs) : 0;
                    low = p99 > 0.5 ? (int)Math.Round(1000.0 / p99) : 0;
                    for (int i = 0; i < deltas.Length; i++) if (deltas[i] > Math.Max(med * 2.0, 4.0)) spikes++;
                }
                lastFps = fps; lastMs = avgMs; lastLow = low; lastSpikes = spikes; lastMaxMs = maxMs;
                if (fps > 0)
                {
                    lock (lk)
                    {
                        history.Add(Math.Round(avgMs, 2));
                        while (history.Count > 60) history.RemoveAt(0);
                    }
                }
                Ui.Send("frames", Util.Obj(
                    "on", running, "ok", pid != 0 && fps > 0, "waitgame", pid == 0,
                    "fps", fps, "ms", Math.Round(avgMs, 2), "low", low, "spikes", spikes,
                    "max", Math.Round(maxMs, 1), "n", ts.Count,
                    "curve", CurveCopy()));
            }
            catch { }
        }
    }
}
