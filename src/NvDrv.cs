using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LatencyReducer
{
    // ============================================================
    //  NVIDIA 驱动 3D 设置（百业战模式 · 自动写入驱动配置档）
    //  · 通过 NVAPI 的 DRS（Driver Settings）接口读写本机显卡驱动里
    //    「燕云十六声」的程序配置档（与 NVIDIA 控制面板 / NVIDIA App 里
    //     「程序设置」是同一份数据；profile 名：Where Winds Meet，含 yysls.exe）
    //  · 写入前记录原值（nvBackup），退出百业战模式时逐个还原/删除
    //  · 低延迟模式（Ultra Low Latency）的驱动设置 ID 在当前驱动(621.40)已被拒绝(-160)，
    //    无法由软件写入 → 指引里保留手动步骤
    //  · 非 NVIDIA 显卡 / 找不到配置档时：跳过并返回说明，不影响其它功能
    // ============================================================
    public static class NvDrv
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibrary(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr h, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr QueryInterfaceDel(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitDel();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CreateSessionDel(out IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DestroySessionDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int LoadSettingsDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SaveSettingsDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FindAppByNameDel(IntPtr s, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, ref IntPtr p, IntPtr app);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetSettingDel(IntPtr s, IntPtr p, uint id, IntPtr setting, IntPtr extra);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SetSettingDel(IntPtr s, IntPtr p, IntPtr setting, uint x, uint y);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DeleteSettingDel(IntPtr s, IntPtr p, uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetSettingNameDel(uint id, IntPtr nameBuf);

        [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
        struct NVDRS_APPLICATION_V4
        {
            public uint version;
            public uint isPredefined;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string appName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string userFriendlyName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string launcher;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string fileInFolder;
            public uint bitvector1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)] public string commandLine;
        }

        const int SETTING_SIZE = 12320;
        const uint SETTING_VER = 12320u | (1u << 16);

        public class DrvSet
        {
            public string key, title, valText;
            public uint id, val;
            public bool onlyIfLower; // 仅当当前值 < val 时才写入（用于着色器缓存：默认 16GB 就不动）
        }

        static readonly DrvSet[] Sets = new DrvSet[]
        {
            new DrvSet { key = "prerender", id = 0x007BA09E, val = 1, title = "最大预渲染帧数", valText = "1" },
            new DrvSet { key = "powermode", id = 0x1057EB71, val = 1, title = "电源管理模式", valText = "最高性能优先" },
            new DrvSet { key = "shadercache", id = 0x00AC8497, val = 0x2800, title = "着色器缓存大小", valText = "10 GB", onlyIfLower = true },
            new DrvSet { key = "texfilter", id = 0x00CE2691, val = 0x14, title = "纹理过滤质量", valText = "高性能" },
            new DrvSet { key = "vsync", id = 0x00A879CF, val = 0x08416747, title = "垂直同步", valText = "关" }
        };

        // ---------------- 加载 NVAPI ----------------
        static IntPtr lib;
        static QueryInterfaceDel qi;
        static InitDel fInit;
        static CreateSessionDel fCreate;
        static DestroySessionDel fDestroy;
        static LoadSettingsDel fLoad;
        static SaveSettingsDel fSave;
        static FindAppByNameDel fFindApp;
        static GetSettingDel fGet;
        static SetSettingDel fSet;
        static DeleteSettingDel fDelete;
        static GetSettingNameDel fName;
        static bool tried, ok;
        static string initMsg = "";

        static bool EnsureApi()
        {
            if (tried) return ok;
            tried = true;
            try
            {
                lib = LoadLibrary("nvapi64.dll");
                if (lib == IntPtr.Zero) { initMsg = "未检测到 NVIDIA 驱动（AMD / Intel 显卡不支持自动写入）"; return false; }
                IntPtr qp = GetProcAddress(lib, "nvapi_QueryInterface");
                if (qp == IntPtr.Zero) { initMsg = "NVIDIA 驱动接口不可用"; return false; }
                qi = (QueryInterfaceDel)Marshal.GetDelegateForFunctionPointer(qp, typeof(QueryInterfaceDel));
                fInit = Del<InitDel>(0x0150E828);
                if (fInit == null) { initMsg = "NVIDIA 驱动接口不完整"; return false; }
                int r = fInit();
                if (r != 0) { initMsg = "NVIDIA 驱动初始化失败（" + r + "）"; return false; }
                fCreate = Del<CreateSessionDel>(0x0694D52E);
                fDestroy = Del<DestroySessionDel>(0xDAD9CFF8);
                fLoad = Del<LoadSettingsDel>(0x375DBD6B);
                fSave = Del<SaveSettingsDel>(0xFCBC7E14);
                fFindApp = Del<FindAppByNameDel>(0xEEE566B2);
                fGet = Del<GetSettingDel>(0x73BF8338);
                fSet = Del<SetSettingDel>(0x577DD202);
                fDelete = Del<DeleteSettingDel>(0xE4A26362);
                fName = Del<GetSettingNameDel>(0xD61CBE6E);
                if (fCreate == null || fDestroy == null || fLoad == null || fSave == null || fFindApp == null || fGet == null || fSet == null || fDelete == null)
                {
                    initMsg = "NVIDIA DRS 接口不可用（驱动太旧？）"; return false;
                }
                ok = true;
                return true;
            }
            catch (Exception ex) { initMsg = "NVIDIA 接口异常：" + ex.Message; return false; }
        }

        static T Del<T>(uint id) where T : class
        {
            try
            {
                IntPtr p = qi(id);
                if (p == IntPtr.Zero) return null;
                return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
            }
            catch { return null; }
        }

        // ---------------- 会话 + 配置档 ----------------
        class Session : IDisposable
        {
            public IntPtr sess, prof;
            public string profileName = "";
            public bool open;
            public int Open(string exePath)
            {
                if (!EnsureApi()) return -1000;
                int r = fCreate(out sess);
                if (r != 0) return r;
                r = fLoad(sess);
                if (r != 0) { try { fDestroy(sess); } catch { } return r; }
                open = true;
                // 先按 exe 路径找包含该程序的配置档
                int v4size = Marshal.SizeOf(typeof(NVDRS_APPLICATION_V4));
                uint v4ver = (uint)v4size | (4u << 16);
                IntPtr appBuf = Marshal.AllocHGlobal(v4size + 64);
                try
                {
                    string[] names = new string[] { exePath, "yysls.exe" };
                    foreach (string nm in names)
                    {
                        if (string.IsNullOrEmpty(nm)) continue;
                        for (int i = 0; i < v4size + 64; i++) Marshal.WriteByte(appBuf, i, 0);
                        Marshal.WriteInt32(appBuf, 0, (int)v4ver);
                        IntPtr ph = IntPtr.Zero;
                        int ra = fFindApp(sess, new StringBuilder(nm), ref ph, appBuf);
                        if (ra == 0 && ph != IntPtr.Zero)
                        {
                            prof = ph;
                            profileName = Marshal.PtrToStringUni((IntPtr)(appBuf.ToInt64() + 8));
                            if (profileName == null) profileName = "yysls";
                            return 0;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(appBuf); }
                return -163; // PROFILE_NOT_FOUND
            }
            public void Dispose()
            {
                if (open) { try { fDestroy(sess); } catch { } open = false; }
            }
        }

        static IntPtr extraBuf = IntPtr.Zero;
        static IntPtr Extra()
        {
            if (extraBuf == IntPtr.Zero) { extraBuf = Marshal.AllocHGlobal(8); Marshal.WriteInt64(extraBuf, 0, 0); }
            return extraBuf;
        }

        // 读：ret 0 成功；-160 表示该配置档未显式设置（用默认值）
        static int ReadRaw(IntPtr sess, IntPtr prof, uint id, out uint val, out int loc)
        {
            val = 0; loc = -1;
            IntPtr buf = Marshal.AllocHGlobal(SETTING_SIZE);
            try
            {
                for (int i = 0; i < SETTING_SIZE; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt32(buf, 0, (int)SETTING_VER);
                Marshal.WriteInt32(buf, 4100, (int)id);
                int r = fGet(sess, prof, id, buf, Extra());
                if (r == 0)
                {
                    val = (uint)Marshal.ReadInt32(buf, 8220);
                    loc = Marshal.ReadInt32(buf, 4108);
                }
                return r;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        static int WriteRaw(IntPtr sess, IntPtr prof, uint id, uint val)
        {
            IntPtr buf = Marshal.AllocHGlobal(SETTING_SIZE);
            try
            {
                for (int i = 0; i < SETTING_SIZE; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.WriteInt32(buf, 0, (int)SETTING_VER);
                Marshal.WriteInt32(buf, 4100, (int)id);
                Marshal.WriteInt32(buf, 4104, 0); // NVDRS_DWORD_TYPE
                Marshal.WriteInt32(buf, 4108, 0); // NVDRS_CURRENT_PROFILE_LOCATION
                Marshal.WriteInt32(buf, 8220, (int)val);
                return fSet(sess, prof, buf, 0, 0);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ---------------- 对外：只读状态 ----------------
        public static Dictionary<string, object> Status()
        {
            List<Dictionary<string, object>> items = new List<Dictionary<string, object>>();
            string profName = "";
            bool found = false;
            string msg = "";
            try
            {
                string exe = "";
                try { exe = Probe.FindGamePath(); } catch { }
                using (Session s = new Session())
                {
                    int r = s.Open(exe);
                    if (r == 0)
                    {
                        found = true; profName = s.profileName;
                        foreach (DrvSet d in Sets)
                        {
                            uint v; int loc;
                            int rr = ReadRaw(s.sess, s.prof, d.id, out v, out loc);
                            string cur;
                            if (rr == 0) cur = "0x" + v.ToString("X8");
                            else cur = "未设置（驱动默认）";
                            items.Add(Util.Obj("key", d.key, "title", d.title, "want", d.valText, "current", cur, "set", loc == 0));
                        }
                    }
                    else if (r == -1000) msg = initMsg;
                    else msg = "未找到 NVIDIA 配置档（非 NVIDIA 显卡？）";
                }
            }
            catch (Exception ex) { msg = "读取 NVIDIA 设置失败：" + ex.Message; }
            return Util.Obj("ok", found, "profile", profName, "msg", msg, "items", items);
        }

        static List<Dictionary<string, object>> LoadBackup()
        {
            List<Dictionary<string, object>> l = new List<Dictionary<string, object>>();
            try
            {
                string s = Convert.ToString(Settings.Get("nvBackup", ""));
                if (!string.IsNullOrEmpty(s))
                {
                    object o = Util.Js.DeserializeObject(s);
                    object[] arr = o as object[];
                    if (arr != null)
                    {
                        foreach (object x in arr)
                        {
                            Dictionary<string, object> d = x as Dictionary<string, object>;
                            if (d != null) l.Add(d);
                        }
                    }
                }
            }
            catch { }
            return l;
        }

        // ---------------- 对外：应用（记录原值便于还原） ----------------
        public static List<string> Apply()
        {
            List<string> msgs = new List<string>();
            try
            {
                string exe = "";
                try { exe = Probe.FindGamePath(); } catch { }
                using (Session s = new Session())
                {
                    int r = s.Open(exe);
                    if (r == -1000)
                    {
                        msgs.Add("NVIDIA 驱动设置：跳过（" + initMsg + "）");
                        return msgs;
                    }
                    if (r != 0)
                    {
                        msgs.Add("NVIDIA 驱动设置：未找到游戏对应的 NVIDIA 配置档，跳过（可在 NVIDIA App 里手动添加 yysls.exe）");
                        return msgs;
                    }
                    List<Dictionary<string, object>> backup = LoadBackup();
                    HashSet<uint> backedUp = new HashSet<uint>();
                    foreach (Dictionary<string, object> b in backup) { try { backedUp.Add(Convert.ToUInt32(b["id"])); } catch { } }

                    bool changed = false;
                    foreach (DrvSet d in Sets)
                    {
                        uint cur; int loc;
                        int rr = ReadRaw(s.sess, s.prof, d.id, out cur, out loc);
                        bool explicitNow = rr == 0 && loc == 0;
                        if (explicitNow && cur == d.val)
                        {
                            msgs.Add("NVIDIA " + d.title + "：已是「" + d.valText + "」，保持");
                            continue;
                        }
                        if (d.onlyIfLower && rr == 0 && cur >= d.val)
                        {
                            msgs.Add("NVIDIA " + d.title + "：当前默认值已≥" + d.valText + "，保持不动");
                            continue;
                        }
                        if (!backedUp.Contains(d.id))
                        {
                            backup.Add(Util.Obj("id", d.id, "loc", rr == 0 ? loc : -1, "val", rr == 0 ? cur : 0u));
                            backedUp.Add(d.id);
                        }
                        int wr = WriteRaw(s.sess, s.prof, d.id, d.val);
                        if (wr == 0)
                        {
                            changed = true;
                            msgs.Add("NVIDIA " + d.title + " → " + d.valText + "：已写入驱动配置档（" + (s.profileName.Length > 0 ? s.profileName : "yysls") + "）");
                        }
                        else msgs.Add("NVIDIA " + d.title + "：写入失败（错误码 " + wr + "）");
                    }
                    if (changed)
                    {
                        int sr = fSave(s.sess);
                        if (sr != 0) msgs.Add("NVIDIA 设置保存失败（错误码 " + sr + "）");
                    }
                    Settings.Set("nvBackup", Util.Js.Serialize(backup));
                    msgs.Add("NVIDIA 低延迟模式：当前驱动不接受该项的程序化写入 → 请在 NVIDIA App → 图形 → 程序设置 → 燕云十六声 里手动设为「超高」");
                }
            }
            catch (Exception ex) { msgs.Add("NVIDIA 驱动设置异常：" + ex.Message); }
            return msgs;
        }

        // ---------------- 对外：还原 ----------------
        public static List<string> Restore()
        {
            List<string> msgs = new List<string>();
            try
            {
                List<Dictionary<string, object>> backup = LoadBackup();
                if (backup.Count == 0) { return msgs; }
                string exe = "";
                try { exe = Probe.FindGamePath(); } catch { }
                using (Session s = new Session())
                {
                    int r = s.Open(exe);
                    if (r != 0)
                    {
                        msgs.Add("NVIDIA 驱动设置：找不到配置档，无法还原（备份已保留）");
                        return msgs;
                    }
                    bool changed = false;
                    foreach (Dictionary<string, object> b in backup)
                    {
                        uint id = 0; int loc = -1; uint val = 0;
                        try { id = Convert.ToUInt32(b["id"]); loc = Convert.ToInt32(b["loc"]); val = Convert.ToUInt32(b["val"]); } catch { continue; }
                        string title = ("0x" + id.ToString("X8"));
                        foreach (DrvSet d in Sets) if (d.id == id) title = d.title;
                        int rr;
                        if (loc == 0) rr = WriteRaw(s.sess, s.prof, id, val);
                        else rr = fDelete(s.sess, s.prof, id);
                        if (rr == 0) { changed = true; msgs.Add("NVIDIA " + title + "：已还原"); }
                        else msgs.Add("NVIDIA " + title + "：还原失败（错误码 " + rr + "）");
                    }
                    if (changed) fSave(s.sess);
                }
                Settings.Set("nvBackup", "");
            }
            catch (Exception ex) { msgs.Add("NVIDIA 驱动设置还原异常：" + ex.Message); }
            return msgs;
        }
    }
}
