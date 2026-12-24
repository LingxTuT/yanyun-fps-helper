using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Forms;

namespace LatencyReducer
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // 先注册 dll 解析 + 解压内嵌资源，保证后续 JIT 加载 MainForm/WebView2 时能找到程序集
            AppDomain.CurrentDomain.AssemblyResolve += Boot.Resolve;
            Boot.EnsureResources();
            Run(args);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Run(string[] args)
        {
            Settings.Load();
            if (args.Length >= 1 && args[0] == "--selftest")
            {
                string outp = args.Length >= 2 ? args[1] : Path.Combine(Path.GetTempPath(), "lr_selftest.json");
                SelfTest.Run(outp);
                return;
            }
            if (args.Length >= 1 && args[0] == "--battleverify")
            {
                string outp = args.Length >= 2 ? args[1] : Path.Combine(Path.GetTempPath(), "lr_battleverify.json");
                BattleVerify.Run(outp);
                return;
            }
            if (args.Length >= 1 && args[0] == "--frametest")
            {
                string outp = args.Length >= 2 ? args[1] : Path.Combine(Path.GetTempPath(), "lr_frametest.json");
                FrameMon.Start();
                List<object> snaps = new List<object>();
                for (int i = 0; i < 8; i++) { System.Threading.Thread.Sleep(1000); snaps.Add(FrameMon.StatusPayload()); }
                FrameMon.Stop();
                System.Threading.Thread.Sleep(300);
                File.WriteAllText(outp, Util.Js.Serialize(Util.Obj("pid", Probe.FindGamePid(), "frames", snaps)), Encoding.UTF8);
                return;
            }
            L.Write("==== app start ====");
            bool created;
            string mutexName = "Local\\YanYunHelper_SingleInstance_v1";
#if TESTBUILD
            mutexName = "Local\\YanYunHelper_SingleInstance_v1_TEST";
#endif
            using (System.Threading.Mutex mtx = new System.Threading.Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    MessageBox.Show("燕云帧率延迟小助手已经在运行了。", "燕云帧率延迟小助手", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(args));
            }
        }
    }

    static class BattleVerify
    {
        // 验证：百业战模式自动项都能识别/应用 → 退出时能还原；帧时间监测能启动
        public static void Run(string outPath)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            try
            {
                r["admin"] = Util.IsAdmin();
                r["before"] = Battle.Plan();
                r["enter"] = Battle.Enter();
                System.Threading.Thread.Sleep(3500);
                r["frameAfterEnter"] = FrameMon.StatusPayload();
                r["exit"] = Battle.Exit();
                System.Threading.Thread.Sleep(800);
                r["frameAfterExit"] = FrameMon.StatusPayload();
                r["after"] = Battle.Plan();
                r["checks"] = Battle.SelfChecks();
                r["settings"] = Util.Obj("frameMon", Settings.GetBool("frameMon", false), "battleOn", Settings.GetBool("battleOn", false),
                    "battleApplied", Convert.ToString(Settings.Get("battleApplied", "")), "wgLoose", Settings.Get("wgLoose", 3.0));
            }
            catch (Exception ex) { r["error"] = ex.ToString(); }
            File.WriteAllText(outPath, Util.Js.Serialize(r), Encoding.UTF8);
        }
    }

    static class SelfTest
    {
        public static void Run(string outPath)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            try
            {
                r["admin"] = Util.IsAdmin();
                r["hello"] = EnvProbe.HelloPayload();
                r["env"] = EnvProbe.Build();
                r["opt_net"] = Opt.ListPayload("net");
                r["opt_sys"] = Opt.ListPayload("sys");
                r["publicip"] = EnvProbe.PublicIp();
                r["gateway"] = JitterCheck.DefaultGateway();
                r["gamePid"] = Probe.FindGamePid();
                {
                    int gpid = Probe.FindGamePid();
                    List<string> allc = new List<string>();
                    string picked = "";
                    if (gpid != 0)
                    {
                        List<Native.TcpConn> gcs = Probe.GamePublicTcp(gpid);
                        foreach (Native.TcpConn c in gcs) allc.Add(c.ip + ":" + c.port);
                        Native.TcpConn tk = Probe.PickTarget(gcs);
                        if (tk != null) picked = tk.ip + ":" + tk.port;
                    }
                    r["gameConns"] = allc;
                    r["gameLinePicked"] = picked;
                }
                r["icmp_223"] = Native.IcmpPing("223.5.5.5", 1000);
                TcpStat st = Probe.Tcping("223.5.5.5", 443, 4, 100, 1000);
                r["tcping_223_443"] = Util.Obj("avg", Math.Round(st.avg, 1), "jitter", Math.Round(st.jitter, 1), "min", st.min, "max", st.max, "loss", st.loss, "ok", st.ok);
                r["firewall_rule_exists"] = Firewall.Exists(Firewall.TempRule);
                try { r["wifi"] = Diag.WifiInfo(); } catch (Exception wex) { r["wifi_error"] = wex.Message; }
                try { r["mtu"] = Diag.MtuProbe(); } catch (Exception mex) { r["mtu_error"] = mex.Message; }
                try
                {
                    string dbest; double dbestMs;
                    List<DnsSrv> dres = DnsBench.Run(out dbest, out dbestMs);
                    r["dnsbench"] = DnsBench.Payload(dres, dbest, dbestMs);
                }
                catch (Exception dex) { r["dnsbench_error"] = dex.Message; }
                r["autostart"] = EnvProbe.AutostartGet();
                r["nodes"] = Relay.NodesPayload();
            }
            catch (Exception ex) { r["error"] = ex.ToString(); }
            File.WriteAllText(outPath, Util.Js.Serialize(r), Encoding.UTF8);
        }
    }
}
