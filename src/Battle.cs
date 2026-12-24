using System;
using System.Collections.Generic;
using System.Text;

namespace LatencyReducer
{
    // ============================================================
    //  百业战模式（30~60 人同屏）
    //  · 一键：电源/优先级/绑核/全屏优化/GameDVR/游戏模式 → 应用（只应用未开启的，记下来）
    //  · 同时：开启战斗帧时间监测、看门狗阈值放宽（battleOn 标志）、战前整理一次游戏内存
    //  · 退出：只还原本次由百业战模式开启的项 + 恢复帧时间监测原状态
    //  · 不碰 NVIDIA 控制面板 / 游戏内画质（那些只能手动改）→ 由「设置指引」列步骤
    // ============================================================
    public static class Battle
    {
        // 按顺序自动应用的系统项（与「系统优化」页同一批 Opt 项，可单独撤销）
        static readonly string[] AutoIds = { "powerplan", "gamedvr", "gamemode", "fso", "guard", "coreguard", "cpumins" };

        public static bool IsOn { get { return Settings.GetBool("battleOn", false); } }

        static string[] AppliedIds()
        {
            string s = Convert.ToString(Settings.Get("battleApplied", ""));
            if (string.IsNullOrEmpty(s)) return new string[0];
            return s.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        public static Dictionary<string, object> StatusPayload()
        {
            return Util.Obj("on", IsOn, "applied", AppliedIds(),
                "framemon", FrameMon.IsRunning,
                "wgLoose", WgGet("wgLoose", 3.0), "wgStrong", WgGet("wgStrong", 1.5), "wgCommit", WgGet("wgCommit", 88.0));
        }

        static double WgGet(string k, double def)
        {
            try { return Convert.ToDouble(Settings.Get(k, def)); } catch { return def; }
        }

        // 只读：列出每个自动项当前状态（用于验证/展示）
        public static List<Dictionary<string, object>> Plan()
        {
            List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
            foreach (string id in AutoIds)
            {
                OptItem it = Opt.Find(id);
                if (it == null) { l.Add(Util.Obj("id", id, "title", id, "state", "missing", "detail", "未找到该项")); continue; }
                OptItemState st;
                try { st = it.check(); } catch (Exception ex) { st = new OptItemState { state = "na", detail = "检测失败：" + ex.Message }; }
                l.Add(Util.Obj("id", id, "title", it.title, "state", st.state, "detail", st.detail ?? ""));
            }
            return l;
        }

        // 只读自检：小助手能确认的软件层面设置
        public static List<Dictionary<string, object>> SelfChecks()
        {
            List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
            // 1) Windows 图形设置：yysls.exe 是否首选高性能 GPU
            string pref = null;
            try { pref = Util.RegStr("HKCU", @"Software\Microsoft\DirectX\UserGpuPreferences", "yysls.exe"); } catch { }
            bool gpuOk = pref != null && pref.IndexOf("GpuPreference=2", StringComparison.OrdinalIgnoreCase) >= 0;
            l.Add(Util.Obj("k", "Windows 图形设置（yysls.exe 首选高性能 GPU）", "ok", gpuOk ? 1 : 0,
                "v", gpuOk ? ("已设置：" + pref) : "未检测到（可在 设置 → 系统 → 屏幕 → 显示卡 里添加 yysls.exe → 高性能）"));
            // 2) HAGS
            try
            {
                OptItem h = Opt.Find("hags");
                if (h != null)
                {
                    OptItemState st = h.check();
                    l.Add(Util.Obj("k", "硬件加速 GPU 计划（HAGS）", "ok", st.state == "on" ? 1 : 0, "v", st.detail ?? ""));
                }
            }
            catch { }
            // 3) NVIDIA 显卡与驱动
            try
            {
                string gpuName = null, drv = null;
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000"))
                {
                    if (k != null)
                    {
                        gpuName = Convert.ToString(k.GetValue("DriverDesc"));
                        drv = Convert.ToString(k.GetValue("DriverVersion"));
                    }
                }
                bool nv = gpuName != null && gpuName.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0;
                l.Add(Util.Obj("k", "显卡", "ok", nv ? 1 : 0, "v", (gpuName ?? "未识别") + (drv != null ? (" · 驱动 " + drv) : "")));
                // 3.5) NVIDIA 配置档（驱动 3D 设置）
                Dictionary<string, object> nvst = NvDrv.Status();
                bool nvok = Util.GetB(nvst, "ok", false);
                l.Add(Util.Obj("k", "NVIDIA 驱动配置档（3D 设置可自动写入）", "ok", nvok ? 1 : 0,
                    "v", nvok ? ("已找到配置档：" + Util.GetS(nvst, "profile", "") + "（含 yysls.exe）") : Util.GetS(nvst, "msg", "不可用")));
            }
            catch { }
            // 4) 管理权限
            l.Add(Util.Obj("k", "管理员权限（应用系统项 / 帧时间采集）", "ok", Util.IsAdmin() ? 1 : 0, "v", Util.IsAdmin() ? "已就绪" : "需要管理员权限"));
            return l;
        }

        public static Dictionary<string, object> Enter()
        {
            List<string> results = new List<string>();
            List<string> newly = new List<string>();
            List<string> failed = new List<string>();
            if (!Util.IsAdmin())
            {
                return Util.Obj("ok", false, "on", IsOn, "msg", "需要管理员权限：请以管理员身份运行本工具",
                    "results", results, "newly", newly, "failed", failed, "plan", Plan(), "checks", SelfChecks(),
                    "trim", "", "applied", AppliedIds());
            }
            // 1) 自动应用系统项（只动未开启的，已开启的跳过且不记入"本次"）
            foreach (string id in AutoIds)
            {
                OptItem it = Opt.Find(id);
                if (it == null || it.apply == null) continue;
                OptItemState st;
                try { st = it.check(); } catch (Exception ex) { results.Add(id + "：检测失败 " + ex.Message); continue; }
                if (st.state == "on") { results.Add(it.title + "：已开启（保持现状，退出时不还原）"); continue; }
                if (st.state != "off") { results.Add(it.title + "：不适用（" + st.detail + "）"); continue; }
                string msg;
                try { msg = Opt.Apply(id); } catch (Exception ex) { msg = "失败：" + ex.Message; }
                bool okNow = false;
                try { okNow = it.check().state == "on"; } catch { }
                if (okNow)
                {
                    newly.Add(id);
                    results.Add(it.title + "：已应用");
                }
                else
                {
                    failed.Add(id);
                    results.Add(it.title + "：未生效（" + msg + "）");
                }
            }
            // 1.5) NVIDIA 驱动 3D 设置（写入显卡驱动的程序配置档，可还原）
            try
            {
                List<string> nv = NvDrv.Apply();
                if (nv != null) results.AddRange(nv);
            }
            catch (Exception ex) { results.Add("NVIDIA 驱动设置异常：" + ex.Message); }
            // 2) 记录并保存状态
            bool prevOn = IsOn;
            List<string> allNew = new List<string>(AppliedIds());
            foreach (string id in newly) if (!allNew.Contains(id)) allNew.Add(id);
            Settings.Set("battleApplied", string.Join(",", allNew.ToArray()));
            // 3) 帧时间监测：记下原状态（只在首次进入时记），开启
            if (!prevOn) Settings.Set("battlePrevFrameMon", Settings.GetBool("frameMon", false));
            Settings.Set("battleOn", true);
            bool fmWas = Convert.ToBoolean(Settings.Get("battlePrevFrameMon", false));
            if (!fmWas)
            {
                Settings.Set("frameMon", true);
                if (!FrameMon.IsRunning) FrameMon.Start();
            }

            // 4) 战前整理一次游戏内存（只整理 yysls 的工作集）
            string trim = "";
            try
            {
                int pid = Probe.FindGamePid();
                if (pid != 0)
                {
                    Dictionary<string, object> tr = MemGuard.TrimGameNow();
                    trim = Util.GetS(tr, "msg", "");
                }
                else trim = "游戏未运行，跳过战前整理内存";
            }
            catch (Exception ex) { trim = "战前整理内存失败：" + ex.Message; }

            L.Write("Battle.Enter newly=" + string.Join(",", newly.ToArray()) + " failed=" + string.Join(",", failed.ToArray()));
            Ui.Send("optlist", Util.Obj("group", "net", "items", Opt.ListPayload("net")));
            Ui.Send("optlist", Util.Obj("group", "sys", "items", Opt.ListPayload("sys")));
            return Util.Obj("ok", true, "on", true, "msg", "已进入百业战模式", "results", results, "newly", newly,
                "failed", failed, "plan", Plan(), "checks", SelfChecks(), "trim", trim, "applied", allNew.ToArray());
        }

        public static Dictionary<string, object> Exit()
        {
            List<string> msgs = new List<string>();
            List<string> list = new List<string>(AppliedIds());
            Settings.Set("battleOn", false);
            Settings.Set("battleApplied", "");
            if (list.Count == 0) msgs.Add("没有需要还原的自动项");
            foreach (string id in list)
            {
                OptItem it = Opt.Find(id);
                if (it == null || it.revert == null) continue;
                try
                {
                    string m = Opt.Revert(id);
                    msgs.Add(it.title + "：已还原");
                }
                catch (Exception ex) { msgs.Add((it != null ? it.title : id) + "：还原失败 " + ex.Message); }
            }
            // 还原 NVIDIA 驱动 3D 设置（只还原本工具写入过的，见 nvBackup）
            try
            {
                List<string> nvr = NvDrv.Restore();
                if (nvr != null) msgs.AddRange(nvr);
            }
            catch (Exception ex) { msgs.Add("NVIDIA 还原异常：" + ex.Message); }
            // 恢复帧时间监测原状态
            bool prev = false;
            try { prev = Convert.ToBoolean(Settings.Get("battlePrevFrameMon", false)); } catch { }
            if (!prev)
            {
                Settings.Set("frameMon", false);
                if (FrameMon.IsRunning) FrameMon.Stop();
                msgs.Add("战斗帧时间监测：已关闭（进入前是关闭的）");
            }
            L.Write("Battle.Exit msgs=" + string.Join(" | ", msgs.ToArray()));
            Ui.Send("optlist", Util.Obj("group", "net", "items", Opt.ListPayload("net")));
            Ui.Send("optlist", Util.Obj("group", "sys", "items", Opt.ListPayload("sys")));
            return Util.Obj("ok", true, "on", false, "msg", "已退出百业战模式", "msgs", msgs, "applied", new string[0]);
        }
    }
}
