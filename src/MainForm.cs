using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LatencyReducer
{
    public class MainForm : Form
    {
        WebView2 wv;
        CoreWebView2 core;
        const int HOTKEY_ID = 1;
        volatile bool closing;
        string devJs;
        int hotkeyVk = 0x76;
        string hotkeyName = "F7";
        NotifyIcon tray;
        bool reallyExit;

        public MainForm(string[] args)
        {
            Text = "燕云帧率延迟小助手";
            Width = 1200; Height = 800;
            MinimumSize = new Size(1024, 700);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(10, 13, 18);
            try
            {
                string ico = AppPaths.IconFile;
                if (File.Exists(ico)) Icon = new Icon(ico);
            }
            catch { }
            wv = new WebView2();
            wv.Dock = DockStyle.Fill;
            Controls.Add(wv);
            bool minimized = false;
            devJs = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--min") minimized = true;
                if (args[i].StartsWith("--devjs=")) devJs = args[i].Substring(8);
            }
            if (devJs != null) L.Write("devjs=" + devJs);
            Shown += delegate { if (minimized) WindowState = FormWindowState.Minimized; };
            Load += async delegate { await InitAsync(); };
            Ui.Sink = Post;
            Ui.Balloon = delegate(string title, string tip)
            {
                try
                {
                    BeginInvoke(new Action(delegate()
                    {
                        try { if (tray != null) tray.ShowBalloonTip(4000, title, tip, ToolTipIcon.Info); } catch { }
                    }));
                }
                catch { }
            };
            hotkeyVk = Settings.GetInt("hotkeyVk", 0x76);
            hotkeyName = Convert.ToString(Settings.Get("hotkeyName", "F7"));
            try
            {
                tray = new NotifyIcon();
                tray.Icon = this.Icon ?? SystemIcons.Application;
                tray.Text = "燕云帧率延迟小助手";
                ContextMenuStrip menu = new ContextMenuStrip();
                menu.Items.Add("显示主界面", null, delegate { ShowFromTray(); });
                menu.Items.Add("退出（停止刷线并清理规则）", null, delegate { reallyExit = true; Close(); });
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate { ShowFromTray(); };
                tray.Visible = true;
            }
            catch { }
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                L.Write("FormClosing reason=" + e.CloseReason + " reallyExit=" + reallyExit);
                bool canMin = !reallyExit && (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.TaskManagerClosing || e.CloseReason == CloseReason.None);
                if (canMin)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                closing = true;
                try { if (tray != null) { tray.Visible = false; tray.Dispose(); } } catch { }
                OptGuard.Stop();
                Relay.Stop();
                Monitor.Stop();
                JitterCheck.Stop();
                Firewall.Delete(Firewall.TempRule);
            };
        }

        void HideToTray()
        {
            try
            {
                ShowInTaskbar = false;
                Hide();
                L.Write("HideToTray ok");
                if (tray != null) tray.ShowBalloonTip(2500, "燕云帧率延迟小助手", "已最小化到托盘，仍在后台运行（刷线不受影响）。双击托盘图标恢复，右键托盘可彻底退出。", ToolTipIcon.Info);
            }
            catch (Exception ex) { L.Write("HideToTray err " + ex); }
        }

        void ShowFromTray()
        {
            Show();
            ShowInTaskbar = true;
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        async System.Threading.Tasks.Task InitAsync()
        {
            try
            {
                string udf = Path.Combine(AppPaths.DataDir, "WebView2");
#if TESTBUILD
                udf = Path.Combine(AppPaths.DataDir, "WebView2_test");
#endif
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, udf, null);
                await wv.EnsureCoreWebView2Async(env);
                core = wv.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.SetVirtualHostNameToFolderMapping("latency.local", AppPaths.UiDir, CoreWebView2HostResourceAccessKind.Allow);
                core.WebMessageReceived += OnWebMessage;
                core.NavigationCompleted += delegate(object s, CoreWebView2NavigationCompletedEventArgs e)
                {
                    L.Write("NavigationCompleted ok=" + e.IsSuccess + " err=" + e.WebErrorStatus);
                    if (devJs != null)
                    {
                        string js = devJs;
                        Thread dt = new Thread(delegate()
                        {
                            Thread.Sleep(1800);
                            try { BeginInvoke(new Action(delegate() { try { core.ExecuteScriptAsync(js); } catch (Exception ex) { L.Write("devjs err " + ex.Message); } })); }
                            catch { }
                        });
                        dt.IsBackground = true;
                        dt.Start();
                    }
                };
                core.Navigate("https://latency.local/index.html");
                L.Write("WebView2 ready, ui=" + AppPaths.UiDir);

                // 启动时清理上次异常退出可能残留的拦截规则
                ThreadPool.QueueUserWorkItem(delegate { Firewall.Delete(Firewall.TempRule); });
                if (Settings.GetBool("guard", false)) Guard.Start();
                if (Settings.GetBool("optGuard", false)) OptGuard.Start();
                MemGuard.Start();
                if (Settings.GetBool("coreGuard", false)) CoreGuard.Start();
                PinGuard.Start();
                HudOcr.StartPoller();
                if (Settings.GetBool("frameMon", false)) FrameMon.Start();
                Thread st = new Thread(StatusLoop);
                st.IsBackground = true;
                st.Start();
            }
            catch (Exception ex)
            {
                L.Write("InitAsync failed: " + ex);
                DialogResult dr = MessageBox.Show(
                    "界面初始化失败。\n\n最常见原因：这台电脑没有安装 Microsoft Edge WebView2 运行时（Win11 和打过补丁的 Win10 默认自带）。\n\n是否现在打开微软官方下载页？\n\n详细信息：" + ex.Message,
                    "燕云帧率延迟小助手", MessageBoxButtons.YesNo, MessageBoxIcon.Error);
                if (dr == DialogResult.Yes)
                {
                    try { Process.Start("https://go.microsoft.com/fwlink/p/?LinkId=2124703"); } catch { }
                }
                try { Application.Exit(); } catch { }
            }
        }

        void StatusLoop()
        {
            while (!closing)
            {
                try { SendStatus(); } catch { }
                for (int i = 0; i < 40 && !closing; i++) Thread.Sleep(100);
            }
        }

        void SendStatus()
        {
            int pid = Probe.FindGamePid();
            List<Dictionary<string, object>> conns = new List<Dictionary<string, object>>();
            if (pid != 0)
            {
                List<Native.TcpConn> cs = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), true);
                HashSet<string> seen = new HashSet<string>();
                int n = 0;
                foreach (Native.TcpConn c in cs)
                {
                    string key = c.ip + ":" + c.port;
                    if (!seen.Add(key)) continue;
                    double ms = Probe.TcpOnce(c.ip, c.port, 800);
                    conns.Add(Util.Obj("ip", c.ip, "port", c.port, "ms", Math.Round(ms, 1)));
                    n++;
                    if (n >= 8) break;
                }
            }
            Ui.Send("status", Util.Obj(
                "game", pid != 0, "pid", pid, "conns", conns,
                "relay", Relay.IsRunning, "admin", Util.IsAdmin()));
        }

        void Baseline()
        {
            int pid = Probe.FindGamePid();
            if (pid == 0) { Ui.Send("state", Util.Obj("state", "waitgame", "detail", "未检测到燕云十六声（yysls.exe）")); return; }
            List<Native.TcpConn> cs = Probe.GamePublicTcp(pid);
            if (cs.Count == 0) { Ui.Send("state", Util.Obj("state", "waitconn", "detail", "还没有找到游戏的对外连接")); return; }
            Native.TcpConn t = Probe.PickTarget(cs);
            if (t == null) return;
            TcpStat st = Probe.Tcping(t.ip, t.port, Math.Max(6, Settings.GetInt("sampleCount", 10)), 120, 1200);
            Ui.Send("sample", Util.Obj(
                "avg", Math.Round(st.avg, 1), "jitter", Math.Round(Math.Max(0, st.jitter), 1),
                "min", Math.Round(st.min, 1), "max", Math.Round(st.max, 1), "loss", Math.Round(st.loss, 1),
                "ok", st.ok, "total", st.total, "ip", t.ip, "port", t.port, "pass", st.ok > 0));
            if (st.ok > 0) Relay.NoteNode(t.ip, t.port, st.avg);
            Ui.Send("log", Util.Obj("level", "info", "msg", "基线测速完成：" + t.ip + ":" + t.port + " 平均 " + st.avg.ToString("0.0") + " ms，抖动 " + st.jitter.ToString("0.0") + " ms"));
        }

        void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string json = null;
            try { json = e.WebMessageAsJson; } catch { }
            if (json == null) return;
            Dictionary<string, object> m = Util.ParseObj(json);
            string cmd = Util.GetS(m, "cmd", "");
            if (cmd.Length == 0) return;
            L.Write("cmd " + cmd);
            try
            {
                switch (cmd)
                {
                    case "hello": Ui.Send("hello", EnvProbe.HelloPayload()); break;
                    case "status": ThreadPool.QueueUserWorkItem(delegate { try { SendStatus(); } catch { } }); break;
                    case "relay.start":
                        {
                            int gap = Util.GetI(m, "gapMs", 1500);
                            int samp = Util.GetI(m, "sampleCount", 10);
                            bool mem = Util.GetB(m, "useMemory", true);
                            bool autoOn = Util.GetB(m, "autoStop", true);
                            int autoWin = Util.GetI(m, "autoWindow", 20);
                            double autoMargin = 0;
                            object amv;
                            if (m.TryGetValue("autoMargin", out amv) && amv != null) { try { autoMargin = Convert.ToDouble(amv); } catch { autoMargin = 0; } }
                            if (gap < 200) gap = 200;
                            if (gap > 10000) gap = 10000;
                            if (samp < 2) samp = 2;
                            if (samp > 40) samp = 40;
                            if (autoWin < 2) autoWin = 2;
                            if (autoWin > 99) autoWin = 99;
                            if (autoMargin < 0) autoMargin = 0;
                            if (autoMargin > 100) autoMargin = 100;
                            Settings.Set("gapMs", gap);
                            Settings.Set("sampleCount", samp);
                            Settings.Set("useMemory", mem);
                            Settings.Set("autoStop", autoOn);
                            Settings.Set("autoWindow", autoWin);
                            Settings.Set("autoMargin", autoMargin);
                            // 重新开始选节点：放弃固定节点守护，清掉旧的固定
                            PinGuard.Abort();
                            PinGuard.ClearPin();
                            Thread t = new Thread(delegate() { Relay.Start(gap, samp, mem, autoOn, autoWin, autoMargin); });
                            t.IsBackground = true;
                            t.Start();
                            break;
                        }
                    case "relay.stop": Relay.Stop(); break;
                    case "baseline": ThreadPool.QueueUserWorkItem(delegate { try { Baseline(); } catch (Exception ex) { L.Write("baseline err " + ex); } }); break;
                    case "opt.list":
                        {
                            string grp = Util.GetS(m, "group", "net");
                            ThreadPool.QueueUserWorkItem(delegate { Ui.Send("optlist", Util.Obj("group", grp, "items", Opt.ListPayload(grp))); });
                            break;
                        }
                    case "opt.apply":
                        {
                            string id = Util.GetS(m, "id", "");
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                string msg = Opt.Apply(id);
                                Ui.Send("optdone", Util.Obj("id", id, "ok", true, "msg", msg));
                                Ui.Send("optlist", Util.Obj("group", GroupOf(id), "items", Opt.ListPayload(GroupOf(id))));
                            });
                            break;
                        }
                    case "opt.revert":
                        {
                            string id = Util.GetS(m, "id", "");
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                string msg = Opt.Revert(id);
                                Ui.Send("optdone", Util.Obj("id", id, "ok", true, "msg", msg));
                                Ui.Send("optlist", Util.Obj("group", GroupOf(id), "items", Opt.ListPayload(GroupOf(id))));
                            });
                            break;
                        }
                    case "opt.applyAll":
                        {
                            string grp = Util.GetS(m, "group", "net");
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                List<string> msgs = Opt.ApplyAll(grp);
                                Ui.Send("optdone", Util.Obj("all", true, "grp", grp, "msgs", msgs));
                                Ui.Send("optlist", Util.Obj("group", grp, "items", Opt.ListPayload(grp)));
                            });
                            break;
                        }
                    case "opt.revertAll":
                        {
                            string grp = Util.GetS(m, "group", "net");
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                List<string> msgs = Opt.RevertAll(grp);
                                Ui.Send("optdone", Util.Obj("all", true, "grp", grp, "msgs", msgs));
                                Ui.Send("optlist", Util.Obj("group", grp, "items", Opt.ListPayload(grp)));
                            });
                            break;
                        }
                    case "action":
                        {
                            string name = Util.GetS(m, "name", "");
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                string msg = Opt.Action(name);
                                Ui.Send("actiondone", Util.Obj("name", name, "msg", msg));
                            });
                            break;
                        }
                    case "env.get":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("env", Util.Obj("rows", EnvProbe.Build())); });
                        break;
                    case "dns.bench":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                string bestIp; double bestMs;
                                List<DnsSrv> res = DnsBench.Run(out bestIp, out bestMs);
                                Ui.Send("dnsbench", DnsBench.Payload(res, bestIp, bestMs));
                            }
                            catch (Exception ex) { L.Write("dns.bench err " + ex); Ui.Send("dnsbench", Util.Obj("ok", false, "best", "", "bestMs", -1, "list", new List<object>(), "ts", "")); }
                        });
                        break;
                    case "monitor.start": Monitor.Start(); break;
                    case "monitor.stop": Monitor.Stop(); break;
                    case "publicip":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("publicip", EnvProbe.PublicIp()); });
                        break;
                    case "jitter.start": JitterCheck.Start(); break;
                    case "jitter.stop": JitterCheck.Stop(); break;
#if TESTBUILD
                    case "test.autostop":
                        {
                            Dictionary<string, object> fake = Util.Obj("ip", "42.186.150.29", "port", 21308, "avg", 41.2, "prevMin", 42.1, "window", 20, "round", 7, "margin", 0.0);
                            Ui.Send("autostop", fake);
                            Ui.Send("log", Util.Obj("level", "success", "msg", "达到前 20 轮最低延迟：42.186.150.29:21308 实测 41.2 ms（低于 42.1 ms）→ 自动停止"));
                            Ui.Send("result", Util.Obj("attempts", 7, "avg", 41.2, "elapsed", 95, "auto", true, "autoAvg", 41.2));
                            Ui.Send("state", Util.Obj("state", "idle", "detail", "已刷到最低延迟 · 自动停止"));
                            break;
                        }
#endif
                    case "nodes.list": Ui.Send("nodes", Relay.NodesPayload()); break;
                    case "autostart":
                        {
                            bool on = Util.GetB(m, "on", false);
                            bool ok = EnvProbe.AutostartSet(on);
                            Ui.Send("autostart", Util.Obj("on", on, "ok", ok, "value", EnvProbe.AutostartGet()));
                            break;
                        }
                    case "hotkey.set":
                        {
                            int vk = Util.GetI(m, "vk", 0);
                            string nm = Util.GetS(m, "name", "");
                            if (!IsAllowedHotkey(vk)) { Ui.Send("hotkey", Util.Obj("ok", false, "name", hotkeyName, "msg", "不支持的按键")); break; }
                            int prevVk = hotkeyVk; string prevName = hotkeyName;
                            hotkeyVk = vk; hotkeyName = nm;
                            bool ok = false;
                            try { Native.UnregisterHotKey(Handle, HOTKEY_ID); ok = Native.RegisterHotKey(Handle, HOTKEY_ID, 0, (uint)vk); } catch { }
                            if (ok)
                            {
                                Settings.Set("hotkeyVk", vk); Settings.Set("hotkeyName", nm);
                                L.Write("hotkey set " + nm + " ok");
                                Ui.Send("hotkey", Util.Obj("ok", true, "name", nm, "msg", "停止热键已改为 " + nm));
                            }
                            else
                            {
                                hotkeyVk = prevVk; hotkeyName = prevName;
                                RegisterHotkeyNow();
                                Ui.Send("hotkey", Util.Obj("ok", false, "name", prevName, "msg", nm + " 被其它程序占用或注册失败，已保留 " + (prevName.Length == 0 ? "无热键" : prevName)));
                            }
                            break;
                        }
                    case "nodes.clear":
                        Relay.ClearNodes();
                        Ui.Send("log", Util.Obj("level", "info", "msg", "已清空实测节点记录"));
                        break;
                    case "repair.all":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            List<string> msgs = Opt.RepairAll();
                            Ui.Send("repairdone", Util.Obj("msgs", msgs));
                            Ui.Send("optlist", Util.Obj("group", "net", "items", Opt.ListPayload("net")));
                            Ui.Send("optlist", Util.Obj("group", "sys", "items", Opt.ListPayload("sys")));
                        });
                        break;
                    case "diag.export":
                        ThreadPool.QueueUserWorkItem(delegate { ExportDiag(); });
                        break;
                    case "game.launch":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                int gp = Probe.FindGamePid();
                                if (gp != 0) { Ui.Send("gamelaunch", Util.Obj("ok", false, "msg", "燕云十六声已经在运行了（PID " + gp + "）")); return; }
                                string exe = Probe.FindGameExe();
                                if (exe.Length == 0) { Ui.Send("gamelaunch", Util.Obj("ok", false, "msg", "没找到燕云十六声的安装目录（可先手动启动一次游戏，程序会自动记住路径）")); return; }
                                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(exe);
                                psi.UseShellExecute = true;
                                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                                System.Diagnostics.Process.Start(psi);
                                Ui.Send("gamelaunch", Util.Obj("ok", true, "msg", "已启动燕云十六声（" + exe + "）"));
                            }
                            catch (Exception ex) { Ui.Send("gamelaunch", Util.Obj("ok", false, "msg", "启动失败：" + ex.Message)); }
                        });
                        break;
                    case "game.restart":
                        ThreadPool.QueueUserWorkItem(delegate { DoRestartGame(); });
                        break;
                    case "mem.cfg":
                        {
                            string key = Util.GetS(m, "key", "");
                            if (key == "memAlert") Settings.Set("memAlert", Util.GetB(m, "on", true));
                            else if (key == "restartRemindMin") { int rm = Util.GetI(m, "value", 120); if (rm < 0) rm = 0; if (rm > 480) rm = 480; Settings.Set("restartRemindMin", rm); }
                            else if (key == "wgLoose") { double v = 3.0; try { v = Convert.ToDouble(m["value"]); } catch { } if (v < 1.0) v = 1.0; if (v > 12.0) v = 12.0; Settings.Set("wgLoose", v); }
                            else if (key == "wgStrong") { double v = 1.5; try { v = Convert.ToDouble(m["value"]); } catch { } if (v < 0.5) v = 0.5; if (v > 8.0) v = 8.0; Settings.Set("wgStrong", v); }
                            else if (key == "wgCommit") { double v = 88.0; try { v = Convert.ToDouble(m["value"]); } catch { } if (v < 60.0) v = 60.0; if (v > 99.0) v = 99.0; Settings.Set("wgCommit", v); }
                            Ui.Send("memcfg", Util.Obj("memAlert", Settings.GetBool("memAlert", true), "restartRemindMin", Settings.GetInt("restartRemindMin", 120),
                                "wgLoose", Settings.Get("wgLoose", 3.0), "wgStrong", Settings.Get("wgStrong", 1.5), "wgCommit", Settings.Get("wgCommit", 88.0)));
                            break;
                        }
                    case "mem.curve":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("memcurve", MemGuard.CurvePayload()); });
                        break;
                    case "wifi.info":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("wifi", Diag.WifiInfo()); });
                        break;
                    case "trace.start":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("trace", Diag.TraceRoute()); });
                        break;
                    case "mtu.probe":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("mtu", Diag.MtuProbe()); });
                        break;
                    case "proxy.off":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            string msg = Diag.ProxyOff();
                            Ui.Send("pintoast", Util.Obj("msg", msg, "kind", "ok"));
                            Ui.Send("log", Util.Obj("level", "success", "msg", msg));
                        });
                        break;
                    case "hud.set":
                        {
                            bool ho = Util.GetB(m, "on", false);
                            Settings.Set("hudOn", ho);
                            Ui.Send("hudcfg", Util.Obj("on", ho, "rect", Convert.ToString(Settings.Get("hudRect", ""))));
                            if (ho) ThreadPool.QueueUserWorkItem(delegate { Ui.Send("hudms", HudOcr.ReadOnce()); });
                            break;
                        }
                    case "hud.read":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("hudms", HudOcr.ReadOnce()); });
                        break;
                    case "hud.calibrate":
                        {
                            // 隐藏主窗口 → 让游戏回到前台露出 HUD → 显示不抢焦点的全屏框选浮层
                            Hide();
                            Application.DoEvents();
                            Thread.Sleep(900);
                            Rectangle sel = Rectangle.Empty;
                            try
                            {
                                using (RectPicker picker = new RectPicker())
                                {
                                    picker.Show();
                                    DateTime end = DateTime.Now.AddSeconds(60);
                                    while (picker.Visible && DateTime.Now < end)
                                    {
                                        Application.DoEvents();
                                        Thread.Sleep(15);
                                    }
                                    if (picker.Visible) picker.Close();
                                    if (picker.DialogResult == DialogResult.OK) sel = picker.Selected;
                                }
                            }
                            catch (Exception ex) { L.Write("hud.calibrate err " + ex.Message); }
                            Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; Activate();
                            if (sel.Width >= 16 && sel.Height >= 10)
                            {
                                string rs = sel.X + "," + sel.Y + "," + sel.Width + "," + sel.Height;
                                Settings.Set("hudRect", rs);
                                Settings.Set("hudOn", true);
                                Dictionary<string, object> r0 = HudOcr.ReadOnce();
                                Ui.Send("hudcfg", Util.Obj("on", true, "rect", rs));
                                Ui.Send("hudms", r0);
                                Ui.Send("hudcal", Util.Obj("ok", true, "rect", rs, "test", r0));
                                L.Write("hud.calibrate saved " + rs + " test=" + Util.GetS(r0, "ok", "") + " ms=" + Util.GetS(r0, "ms", ""));
                            }
                            else
                            {
                                Ui.Send("hudcal", Util.Obj("ok", false, "msg", "已取消框选"));
                            }
                            break;
                        }
#if TESTBUILD
                    case "hud.testfile":
                        {
                            string p = Util.GetS(m, "path", "");
                            int rx = Util.GetI(m, "x", 0), ry = Util.GetI(m, "y", 0), rw = Util.GetI(m, "w", 0), rh = Util.GetI(m, "h", 0);
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                try
                                {
                                    using (Bitmap full = new Bitmap(p))
                                    using (Bitmap crop = full.Clone(new Rectangle(rx, ry, rw, rh), full.PixelFormat))
                                    {
                                        Dictionary<string, object> rr = HudOcr.ReadFromBitmap(crop);
                                        L.Write("hudtest ok=" + Util.GetS(rr, "ok", "") + " ms=" + Util.GetS(rr, "ms", "") + " raw=" + Util.GetS(rr, "raw", "") + " msg=" + Util.GetS(rr, "msg", ""));
                                        Ui.Send("hudms", rr);
                                    }
                                }
                                catch (Exception ex) { L.Write("hudtest err " + ex.Message); }
                            });
                            break;
                        }
#endif
                    case "optguard.set":
                        {
                            bool g = Util.GetB(m, "on", false);
                            Settings.Set("optGuard", g);
                            if (g) OptGuard.Start(); else OptGuard.Stop();
                            Ui.Send("optguard", Util.Obj("on", g, "ok", true));
                            break;
                        }
                    case "pin.clear":
                        PinGuard.ClearPin();
                        Ui.Send("log", Util.Obj("level", "info", "msg", "已取消固定节点"));
                        break;
                    case "memguard.set":
                        {
                            bool mg = Util.GetB(m, "on", false);
                            Settings.Set("memGuard", mg);
                            if (mg) MemGuard.Start(); else MemGuard.Stop();
                            Ui.Send("memguard", Util.Obj("on", mg, "ok", true));
                            break;
                        }
                    case "game.trim":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            Dictionary<string, object> r = MemGuard.TrimGameNow();
                            Ui.Send("gametrim", r);
                        });
                        break;
                    case "pinauto.set":
                        PinGuard.SetAuto(Util.GetB(m, "on", false));
                        break;
                    case "battle.enter":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            Dictionary<string, object> r;
                            try { r = Battle.Enter(); }
                            catch (Exception ex) { L.Write("battle.enter err " + ex); r = Util.Obj("ok", false, "msg", "进入失败：" + ex.Message); }
                            Ui.Send("battle", r);
                            Ui.Send("framemon", FrameMon.StatusPayload());
                        });
                        break;
                    case "battle.exit":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            Dictionary<string, object> r;
                            try { r = Battle.Exit(); }
                            catch (Exception ex) { L.Write("battle.exit err " + ex); r = Util.Obj("ok", false, "msg", "退出失败：" + ex.Message); }
                            Ui.Send("battle", r);
                            Ui.Send("framemon", FrameMon.StatusPayload());
                        });
                        break;
                    case "battle.status":
                        ThreadPool.QueueUserWorkItem(delegate { Ui.Send("battlestatus", Util.Obj("status", Battle.StatusPayload(), "checks", Battle.SelfChecks(), "plan", Battle.Plan())); });
                        break;
                    case "framemon.set":
                        {
                            bool fmon = Util.GetB(m, "on", false);
                            Settings.Set("frameMon", fmon);
                            if (fmon) FrameMon.Start(); else FrameMon.Stop();
                            Ui.Send("framemon", FrameMon.StatusPayload());
                            break;
                        }
                    case "pin.current":
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                int pid = Probe.FindGamePid();
                                if (pid == 0) { Ui.Send("pintoast", Util.Obj("msg", "请先启动游戏并进入角色，再锁定当前线路", "kind", "warn")); return; }
                                List<Native.TcpConn> cs = Probe.GameLineCandidates(Probe.GamePublicTcp(pid), false);
                                if (cs.Count == 0) { Ui.Send("pintoast", Util.Obj("msg", "还没找到游戏的线路连接（请进入角色后再试）", "kind", "warn")); return; }
                                Native.TcpConn t = Probe.PickTarget(cs);
                                if (t == null) return;
                                TcpStat st = Probe.Tcping(t.ip, t.port, 5, 120, 1200);
                                double ms = st.ok > 0 ? st.avg : 0;
                                PinGuard.SetAuto(true);
                                PinGuard.SetPin(t.ip, t.port, ms);
                                Ui.Send("pintoast", Util.Obj("msg", "已锁定当前线路 " + t.ip + ":" + t.port + (ms > 0 ? "（实测 " + ms.ToString("0.0") + " ms）" : ""), "kind", "ok"));
                            }
                            catch (Exception ex) { L.Write("pin.current err " + ex.Message); }
                        });
                        break;
                }
            }
            catch (Exception ex)
            {
                L.Write("handle " + cmd + " err " + ex);
            }
        }

        static string GroupOf(string id)
        {
            foreach (OptItem it in Opt.Items) if (it.id == id) return it.group;
            return "net";
        }

        void ShowAutoStopPopup(Dictionary<string, object> p)
        {
            try
            {
                string ip = Util.GetS(p, "ip", "");
                int port = Util.GetI(p, "port", 0);
                string avg = Util.GetS(p, "avg", "?");
                string prevMin = Util.GetS(p, "prevMin", "?");
                string win = Util.GetS(p, "window", "?");
                Form f = new Form();
                f.Text = "燕云帧率延迟小助手";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.TopMost = true;
                f.ShowInTaskbar = true;
                f.ClientSize = new Size(460, 208);
                f.BackColor = Color.FromArgb(15, 21, 29);
                f.ForeColor = Color.FromArgb(232, 238, 246);
                f.Font = new Font("Microsoft YaHei UI", 10F);
                Label t = new Label();
                t.Text = "✔ 已刷到更低的线路延迟，自动停止";
                t.Font = new Font("Microsoft YaHei UI", 12.5F, FontStyle.Bold);
                t.ForeColor = Color.FromArgb(61, 220, 151);
                t.AutoSize = true;
                t.Location = new Point(24, 22);
                f.Controls.Add(t);
                Label l1 = new Label();
                l1.Text = "新线路：" + ip + ":" + port;
                l1.AutoSize = true;
                l1.Location = new Point(24, 66);
                f.Controls.Add(l1);
                Label l2 = new Label();
                l2.Text = "本轮实测：" + avg + " ms　（前 " + win + " 轮最低：" + prevMin + " ms）";
                l2.AutoSize = true;
                l2.Location = new Point(24, 94);
                f.Controls.Add(l2);
                Label l3 = new Label();
                l3.Text = "已自动停止刷线并清除临时拦截规则，网络已恢复。";
                l3.ForeColor = Color.FromArgb(150, 165, 185);
                l3.Font = new Font("Microsoft YaHei UI", 9F);
                l3.AutoSize = true;
                l3.Location = new Point(24, 124);
                f.Controls.Add(l3);
                Button ok = new Button();
                ok.Text = "知道了";
                ok.DialogResult = DialogResult.OK;
                ok.BackColor = Color.FromArgb(45, 205, 140);
                ok.ForeColor = Color.FromArgb(5, 20, 14);
                ok.FlatStyle = FlatStyle.Flat;
                ok.FlatAppearance.BorderSize = 0;
                ok.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
                ok.Size = new Size(110, 34);
                ok.Location = new Point(326, 158);
                ok.Cursor = Cursors.Hand;
                f.Controls.Add(ok);
                f.AcceptButton = ok;
                f.CancelButton = ok;
                System.Windows.Forms.Timer tm = new System.Windows.Forms.Timer();
                tm.Interval = 60000;
                tm.Tick += delegate { tm.Stop(); try { f.Close(); } catch { } };
                tm.Start();
                // 非模态窗体设置 DialogResult 不会自动关闭，必须自己挂 Click → Close（否则点「知道了」没反应，只能点右上角 X）
                ok.Click += delegate { try { tm.Stop(); f.Close(); } catch { } };
                f.FormClosed += delegate { try { tm.Stop(); tm.Dispose(); } catch { } };
                L.Write("AutoStopPopup shown " + ip + ":" + port + " avg=" + avg + " prevMin=" + prevMin);
                f.Shown += delegate { try { System.Media.SystemSounds.Exclamation.Play(); } catch { } };
                f.Show();
                f.Activate();
                f.BringToFront();
            }
            catch (Exception ex) { L.Write("AutoStopPopup err " + ex.Message); }
        }

        void Post(string kind, object payload)
        {
            if (closing) return;
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (InvokeRequired) { BeginInvoke(new Action<string, object>(Post), kind, payload); return; }
                CoreWebView2 c = core;
                if (c == null) return;
                c.PostWebMessageAsJson(Util.Msg(kind, payload));
                if (kind == "autostop")
                {
                    Dictionary<string, object> ap = payload as Dictionary<string, object>;
                    if (ap != null) ShowAutoStopPopup(ap);
                }
            }
            catch { }
        }

        void DoRestartGame()
        {
            try
            {
                int pid = Probe.FindGamePid();
                if (pid != 0)
                {
                    try { using (Process p = Process.GetProcessById(pid)) { p.CloseMainWindow(); p.WaitForExit(4000); } } catch { }
                    pid = Probe.FindGamePid();
                    if (pid != 0)
                    {
                        try { using (Process p = Process.GetProcessById(pid)) { p.Kill(); p.WaitForExit(6000); } } catch { }
                    }
                    for (int i = 0; i < 40 && Probe.FindGamePid() != 0; i++) Thread.Sleep(300);
                }
                string exe = Probe.FindGameExe();
                if (exe.Length == 0) { Ui.Send("gamerestart", Util.Obj("ok", false, "msg", "游戏已关闭，但没找到安装目录，请手动启动游戏")); return; }
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(exe);
                psi.UseShellExecute = true;
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                System.Diagnostics.Process.Start(psi);
                Ui.Send("gamerestart", Util.Obj("ok", true, "msg", "已重启燕云十六声，请等待登录"));
            }
            catch (Exception ex) { Ui.Send("gamerestart", Util.Obj("ok", false, "msg", "重启失败：" + ex.Message)); }
        }

        static bool IsAllowedHotkey(int vk)
        {
            if (vk >= 112 && vk <= 123) return true; // F1..F12
            int[] extra = new int[] { 36, 35, 45, 46, 19, 145, 33, 34 }; // Home End Ins Del Pause ScrLk PgUp PgDn
            for (int i = 0; i < extra.Length; i++) if (extra[i] == vk) return true;
            return false;
        }

        void RegisterHotkeyNow()
        {
            try { Native.UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
            if (hotkeyVk <= 0) return;
            try
            {
                bool ok = Native.RegisterHotKey(Handle, HOTKEY_ID, 0, (uint)hotkeyVk);
                L.Write("RegisterHotKey " + hotkeyName + " vk=" + hotkeyVk + " ok=" + ok);
            }
            catch { }
        }

        void ExportDiag()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("燕云帧率延迟小助手 诊断报告");
                sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("版本：1.0.0  管理员：" + Util.IsAdmin());
                sb.AppendLine();
                sb.AppendLine("==== 硬件与系统 ====");
                foreach (Dictionary<string, object> row in EnvProbe.Build())
                    sb.AppendLine(Util.GetS(row, "k", "") + "：" + Util.GetS(row, "v", ""));
                sb.AppendLine();
                sb.AppendLine("==== 优化项状态 ====");
                foreach (string grp in new string[] { "net", "sys" })
                {
                    sb.AppendLine("[" + (grp == "net" ? "网络优化" : "系统优化") + "]");
                    foreach (Dictionary<string, object> it in Opt.ListPayload(grp))
                        sb.AppendLine("  " + Util.GetS(it, "state", "") + " | " + Util.GetS(it, "title", "") + " | " + Util.GetS(it, "detail", ""));
                }
                sb.AppendLine();
                sb.AppendLine("==== 实测节点 ====");
                List<Dictionary<string, object>> nodes = Relay.NodesPayload();
                if (nodes.Count == 0) sb.AppendLine("  （无）");
                foreach (Dictionary<string, object> n in nodes)
                    sb.AppendLine("  " + Util.GetS(n, "ep", "") + "  最低 " + Util.GetS(n, "ms", "") + " ms × " + Util.GetS(n, "n", "0"));
                sb.AppendLine();
                sb.AppendLine("==== 设置 ====");
                sb.AppendLine(Util.Js.Serialize(Settings.All()));
                sb.AppendLine("防火墙临时规则存在：" + Firewall.Exists(Firewall.TempRule));
                sb.AppendLine();
                sb.AppendLine("==== 日志末尾 ====");
                try
                {
                    if (File.Exists(AppPaths.LogFile))
                    {
                        string[] lines = File.ReadAllLines(AppPaths.LogFile, Encoding.UTF8);
                        int from = Math.Max(0, lines.Length - 100);
                        for (int i = from; i < lines.Length; i++) sb.AppendLine(lines[i]);
                    }
                }
                catch { }
                string path = Path.Combine(AppPaths.DataDir, "诊断报告_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                L.Write("diag exported " + path);
                Ui.Send("diagexport", Util.Obj("ok", true, "path", path));
            }
            catch (Exception ex)
            {
                Ui.Send("diagexport", Util.Obj("ok", false, "path", "", "msg", ex.Message));
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterHotkeyNow();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { Native.UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == HOTKEY_ID)
            {
                Relay.OnHotkey(hotkeyName);
                return;
            }
            base.WndProc(ref m);
        }
    }
}
