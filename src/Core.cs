using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace LatencyReducer
{
    // ============================================================
    //  UI 消息桥
    // ============================================================
    public static class Ui
    {
        public static Action<string, object> Sink;
        public static Action<string, string> Balloon; // 托盘气泡提示（标题, 内容）
        public static void Send(string kind, object payload)
        {
            Action<string, object> s = Sink;
            if (s == null) return;
            try { s(kind, payload); } catch { }
        }
        public static void Notify(string title, string tip)
        {
            Action<string, string> b = Balloon;
            if (b == null) return;
            try { b(title, tip); } catch { }
        }
    }

    // ============================================================
    //  路径 / 日志
    // ============================================================
    public static class AppPaths
    {
        public static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string ResourceDir { get { return Path.Combine(DataDir, "app"); } }
        // UI 目录：优先 exe 同目录下的 ui（开发时改界面不用重编译）；否则用内嵌资源自解压的目录（单 exe 便携模式）
        public static string UiDir
        {
            get
            {
                string local = Path.Combine(BaseDir, "ui");
                if (Directory.Exists(local)) return local;
                return Path.Combine(ResourceDir, "ui");
            }
        }
        public static string IconFile
        {
            get
            {
                string local = Path.Combine(BaseDir, "app.ico");
                if (File.Exists(local)) return local;
                return Path.Combine(ResourceDir, "app.ico");
            }
        }
        public static string DataDir
        {
            get
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LatencyReducer");
                try { Directory.CreateDirectory(p); } catch { }
                return p;
            }
        }
        public static string LogFile { get { return Path.Combine(DataDir, "app.log"); } }
        public static string SettingsFile { get { return Path.Combine(DataDir, "settings.json"); } }
        public static string NodesFile { get { return Path.Combine(DataDir, "nodes.json"); } }
        public static string MemLogFile { get { return Path.Combine(DataDir, "memory.log"); } }
        public static string DnsBackupFile { get { return Path.Combine(DataDir, "dns_backup.json"); } }
        public static string FastDnsBackupFile { get { return Path.Combine(DataDir, "fastdns_backup.json"); } }
        public static string NicBackupFile { get { return Path.Combine(DataDir, "nic_adv_backup.txt"); } }
    }

    // ============================================================
    //  启动引导：把内嵌资源（WebView2 的 dll / ui / 图标）解压到 %LOCALAPPDATA%\LatencyReducer\app
    //  → 单 exe 拷到任何电脑都能跑（只要装了 .NET 4.x 和 WebView2 运行时）
    //  若 exe 同目录已自带 dll/ui，则优先用同目录的（开发时改 ui 不用重新编译）
    // ============================================================
    public static class Boot
    {
        static readonly object lk = new object();
        static bool done;

        public static bool EnsureResources()
        {
            lock (lk)
            {
                if (done) return true;
                done = true;
                try
                {
                    string res = AppPaths.ResourceDir;
                    string exeDir = AppPaths.BaseDir;
                    bool localDlls = File.Exists(Path.Combine(exeDir, "Microsoft.Web.WebView2.Core.dll"));
                    bool localUi = Directory.Exists(Path.Combine(exeDir, "ui"));
                    if (localDlls && localUi) return true;

                    string exePath = Process.GetCurrentProcess().MainModule.FileName;
                    FileInfo fi = new FileInfo(exePath);
                    string stamp = fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                    string stampFile = Path.Combine(res, "stamp.txt");
                    bool ready = false;
                    try
                    {
                        if (File.Exists(stampFile) && File.ReadAllText(stampFile).Trim() == stamp
                            && File.Exists(Path.Combine(res, "ui", "index.html"))
                            && File.Exists(Path.Combine(res, "Microsoft.Web.WebView2.Core.dll"))) ready = true;
                    }
                    catch { }
                    if (!ready)
                    {
                        Directory.CreateDirectory(Path.Combine(res, "ui"));
                        Extract("res.ui.index.html", Path.Combine(res, "ui", "index.html"));
                        Extract("res.app.ico", Path.Combine(res, "app.ico"));
                        Extract("res.Microsoft.Web.WebView2.Core.dll", Path.Combine(res, "Microsoft.Web.WebView2.Core.dll"));
                        Extract("res.Microsoft.Web.WebView2.WinForms.dll", Path.Combine(res, "Microsoft.Web.WebView2.WinForms.dll"));
                        Extract("res.WebView2Loader.dll", Path.Combine(res, "WebView2Loader.dll"));
                        try { File.WriteAllText(stampFile, stamp); } catch { }
                        L.Write("Boot extracted resources to " + res);
                    }
                    // 同目录没有原生 WebView2Loader.dll → 从解压目录预加载（DllImport 会匹配已加载模块）
                    if (!localDlls)
                    {
                        string loader = Path.Combine(res, "WebView2Loader.dll");
                        if (File.Exists(loader)) Native.LoadLibrary(loader);
                    }
                    return true;
                }
                catch (Exception ex) { L.Write("Boot err " + ex); return false; }
            }
        }

        static void Extract(string name, string to)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return;
                using (FileStream fs = File.Create(to)) { s.CopyTo(fs); }
            }
        }

        // AssemblyResolve：从解压目录加载 WebView2 托管 dll
        public static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string nm = new AssemblyName(args.Name).Name + ".dll";
                string p = Path.Combine(AppPaths.ResourceDir, nm);
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
            catch { }
            return null;
        }
    }

    public static class L
    {
        static readonly object lk = new object();
        public static void Write(string s)
        {
            try
            {
                lock (lk)
                {
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + s + "\r\n";
                    File.AppendAllText(AppPaths.LogFile, line, Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    // ============================================================
    //  通用工具
    // ============================================================
    public static class Util
    {
        public static JavaScriptSerializer Js { get { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; } }

        // ---- 外部命令（隐藏窗口、捕获输出） ----
        public static string RunHidden(string file, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                Process p = new Process();
                p.StartInfo = psi;
                StringBuilder so = new StringBuilder();
                StringBuilder se = new StringBuilder();
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) so.AppendLine(e.Data); };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) se.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    try { p.WaitForExit(800); } catch { }
                }
                return (so.ToString() + "\n" + se.ToString()).Trim();
            }
            catch (Exception ex)
            {
                return "ERR: " + ex.Message;
            }
        }

        public static string Ps(string script, int timeoutMs)
        {
            return RunHidden("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"",
                timeoutMs);
        }

        // ---- HTTP GET ----
        public static string HttpGet(string url, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = "LatencyReducer/1.0";
                req.Method = "GET";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
            catch { return null; }
        }

        // ---- 注册表 ----
        public static RegistryKey OpenKey(string hive, string sub, bool writable)
        {
            RegistryHive h = hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
            return RegistryKey.OpenBaseKey(h, RegistryView.Registry64).OpenSubKey(sub, writable);
        }
        public static string RegStr(string hive, string sub, string name)
        {
            try { using (RegistryKey k = OpenKey(hive, sub, false)) { if (k == null) return null; object v = k.GetValue(name); return v == null ? null : v.ToString(); } }
            catch { return null; }
        }
        public static int? RegDword(string hive, string sub, string name)
        {
            try
            {
                using (RegistryKey k = OpenKey(hive, sub, false))
                {
                    if (k == null) return null;
                    object v = k.GetValue(name);
                    if (v == null) return null;
                    return Convert.ToInt32(v);
                }
            }
            catch { return null; }
        }
        public static string[] RegMulti(string hive, string sub, string name)
        {
            try { using (RegistryKey k = OpenKey(hive, sub, false)) { if (k == null) return null; return k.GetValue(name) as string[]; } }
            catch { return null; }
        }
        public static bool RegSetDword(string hive, string sub, string name, int val)
        {
            try
            {
                using (RegistryKey k = OpenKey(hive, sub, true))
                {
                    if (k == null)
                    {
                        RegistryHive h = hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
                        using (RegistryKey baseK = RegistryKey.OpenBaseKey(h, RegistryView.Registry64))
                        {
                            RegistryKey c = baseK.CreateSubKey(sub);
                            if (c == null) return false;
                            using (c) { c.SetValue(name, val, RegistryValueKind.DWord); }
                            return true;
                        }
                    }
                    k.SetValue(name, val, RegistryValueKind.DWord);
                    return true;
                }
            }
            catch (Exception ex) { L.Write("RegSetDword " + sub + " " + name + " err " + ex.Message); return false; }
        }
        public static bool RegSetStr(string hive, string sub, string name, string val)
        {
            try
            {
                using (RegistryKey k = OpenKey(hive, sub, true))
                {
                    if (k == null)
                    {
                        RegistryHive h = hive == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
                        using (RegistryKey baseK = RegistryKey.OpenBaseKey(h, RegistryView.Registry64))
                        {
                            RegistryKey c = baseK.CreateSubKey(sub);
                            if (c == null) return false;
                            using (c) { c.SetValue(name, val, RegistryValueKind.String); }
                            return true;
                        }
                    }
                    k.SetValue(name, val, RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception ex) { L.Write("RegSetStr " + sub + " " + name + " err " + ex.Message); return false; }
        }
        public static bool RegDeleteTree(string hive, string sub, string child)
        {
            try
            {
                using (RegistryKey k = OpenKey(hive, sub, true))
                {
                    if (k == null) return true;
                    k.DeleteSubKeyTree(child, false);
                    return true;
                }
            }
            catch { return false; }
        }
        public static bool RegDelete(string hive, string sub, string name)
        {
            try
            {
                using (RegistryKey k = OpenKey(hive, sub, true))
                {
                    if (k == null) return true;
                    k.DeleteValue(name, false);
                    return true;
                }
            }
            catch { return false; }
        }

        // ---- JSON ----
        public static Dictionary<string, object> ParseObj(string json)
        {
            try
            {
                Dictionary<string, object> d = Js.DeserializeObject(json) as Dictionary<string, object>;
                return d ?? new Dictionary<string, object>();
            }
            catch { return new Dictionary<string, object>(); }
        }
        public static string GetS(Dictionary<string, object> d, string k, string def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v);
            return def;
        }
        public static int GetI(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                try { return Convert.ToInt32(v); } catch { return def; }
            }
            return def;
        }
        public static bool GetB(Dictionary<string, object> d, string k, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { return def; }
            }
            return def;
        }
        public static string Msg(string kind, object payload)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["kind"] = kind;
            d["payload"] = payload;
            return Js.Serialize(d);
        }
        public static List<Dictionary<string, object>> ListOf(params Dictionary<string, object>[] items)
        {
            return new List<Dictionary<string, object>>(items);
        }
        public static Dictionary<string, object> Obj(params object[] kv)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[Convert.ToString(kv[i])] = kv[i + 1];
            return d;
        }
        public static bool IsAdmin()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal p = new System.Security.Principal.WindowsPrincipal(id);
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
    }

    // ============================================================
    //  设置
    // ============================================================
    public static class Settings
    {
        static Dictionary<string, object> data = new Dictionary<string, object>();
        static readonly object lk = new object();
        public static void Load()
        {
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                {
                    Dictionary<string, object> d = Util.ParseObj(File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8));
                    if (d != null) data = d;
                }
            }
            catch { }
        }
        public static void Save()
        {
            try { File.WriteAllText(AppPaths.SettingsFile, Util.Js.Serialize(data), Encoding.UTF8); } catch { }
        }
        public static object Get(string k, object def)
        {
            lock (lk) { object v; return data.TryGetValue(k, out v) ? v : def; }
        }
        public static void Set(string k, object v)
        {
            lock (lk) { data[k] = v; }
            Save();
        }
        public static int GetInt(string k, int def)
        {
            lock (lk)
            {
                object v;
                if (data.TryGetValue(k, out v) && v != null) { try { return Convert.ToInt32(v); } catch { } }
                return def;
            }
        }
        public static bool GetBool(string k, bool def)
        {
            lock (lk)
            {
                object v;
                if (data.TryGetValue(k, out v) && v != null) { try { return Convert.ToBoolean(v); } catch { } }
                return def;
            }
        }
        public static Dictionary<string, object> All()
        {
            lock (lk) { return new Dictionary<string, object>(data); }
        }
    }

    // ============================================================
    //  P/Invoke
    // ============================================================
    public static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MIB_TCPROW_OWNER_PID
        {
            public uint state;
            public uint localAddr;
            public uint localPort;
            public uint remoteAddr;
            public uint remotePort;
            public uint owningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MIB_TCPROW
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        static extern uint SetTcpEntry(IntPtr pTcpRow);

        [DllImport("iphlpapi.dll")]
        static extern IntPtr IcmpCreateFile();

        [DllImport("iphlpapi.dll")]
        static extern bool IcmpCloseHandle(IntPtr icmpHandle);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint IcmpSendEcho(IntPtr icmpHandle, uint destinationAddress, byte[] requestData, short requestSize, IntPtr requestOptions, byte[] replyBuffer, int replySize, int timeout);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint low;
            public uint high;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

        [DllImport("psapi.dll")]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetPriorityClass(IntPtr hProcess, uint cls);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetPriorityClass(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessAffinityMask(IntPtr hProcess, out IntPtr processAffinityMask, out IntPtr systemAffinityMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetProcessAffinityMask(IntPtr hProcess, IntPtr processAffinityMask);

        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int retLen);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

        public static string QueryProcessPath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int sz = sb.Capacity;
                if (QueryFullProcessImageNameW(h, 0, sb, ref sz)) return sb.ToString();
                return "";
            }
            finally { CloseHandle(h); }
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Ansi)]
        public static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        public class TcpConn
        {
            public string ip;
            public int port;
            public int state;
            public int pid;
            public uint localAddr;
            public uint localPort;
            public uint remoteAddr;
            public uint remotePort;
        }

        static int PortOf(uint raw)
        {
            return (ushort)IPAddress.NetworkToHostOrder((short)(raw & 0xFFFF));
        }
        static string AddrOf(uint raw)
        {
            return new IPAddress(BitConverter.GetBytes(raw)).ToString();
        }

        public static List<TcpConn> GetTcpConns(uint pidFilter)
        {
            List<TcpConn> list = new List<TcpConn>();
            for (int pass = 0; pass < 2; pass++)
            {
                int len = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref len, true, 2, 5, 0);
                if (len <= 0) len = 4096;
                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    uint ret = GetExtendedTcpTable(buf, ref len, true, 2, 5, 0);
                    if (ret == 122) continue;
                    if (ret != 0) break;
                    int n = Marshal.ReadInt32(buf, 0);
                    int rowSize = Marshal.SizeOf(typeof(MIB_TCPROW_OWNER_PID));
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr p = new IntPtr(buf.ToInt64() + 4 + (long)i * rowSize);
                        MIB_TCPROW_OWNER_PID r = (MIB_TCPROW_OWNER_PID)Marshal.PtrToStructure(p, typeof(MIB_TCPROW_OWNER_PID));
                        if (pidFilter != 0 && r.owningPid != pidFilter) continue;
                        TcpConn c = new TcpConn();
                        c.ip = AddrOf(r.remoteAddr);
                        c.port = PortOf(r.remotePort);
                        c.state = (int)r.state;
                        c.pid = (int)r.owningPid;
                        c.localAddr = r.localAddr;
                        c.localPort = r.localPort;
                        c.remoteAddr = r.remoteAddr;
                        c.remotePort = r.remotePort;
                        list.Add(c);
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return list;
        }

        public static int KillGameTcp(int pid, bool excludeWebPorts)
        {
            int n = 0;
            foreach (TcpConn c in GetTcpConns((uint)pid))
            {
                if (c.state != 5) continue;
                if (c.ip.StartsWith("127.") || c.ip.StartsWith("10.") || c.ip.StartsWith("192.168.") || c.ip.StartsWith("169.254.") || c.ip.StartsWith("172.")) continue;
                if (excludeWebPorts && Probe.IsWebPort(c.port)) continue; // 不动 443/80 等网页/接口连接
                if (KillRow(c)) n++;
            }
            return n;
        }

        // 只断开指定 IP 的非网页连接（固定节点守护切回时使用，不误伤其它服务连接）
        public static int KillTcpIp(int pid, HashSet<string> ips)
        {
            int n = 0;
            if (ips == null) return 0;
            foreach (TcpConn c in GetTcpConns((uint)pid))
            {
                if (c.state != 5) continue;
                if (Probe.IsWebPort(c.port)) continue;
                if (!ips.Contains(c.ip)) continue;
                if (KillRow(c)) n++;
            }
            return n;
        }

        static bool KillRow(TcpConn c)
        {
            MIB_TCPROW row = new MIB_TCPROW();
            row.dwState = 12; // MIB_TCP_STATE_DELETE_TCB
            row.dwLocalAddr = c.localAddr;
            row.dwLocalPort = c.localPort;
            row.dwRemoteAddr = c.remoteAddr;
            row.dwRemotePort = c.remotePort;
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(MIB_TCPROW)));
            try
            {
                Marshal.StructureToPtr(row, p, false);
                uint r = SetTcpEntry(p);
                L.Write("SetTcpEntry " + c.ip + ":" + c.port + " ret=" + r);
                return r == 0;
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        public static double IcmpPing(string ip, int timeoutMs)
        {
            try
            {
                IPAddress a = IPAddress.Parse(ip);
                IntPtr h = IcmpCreateFile();
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return -1;
                try
                {
                    byte[] data = new byte[16];
                    byte[] reply = new byte[256];
                    uint r = IcmpSendEcho(h, BitConverter.ToUInt32(a.GetAddressBytes(), 0), data, (short)data.Length, IntPtr.Zero, reply, reply.Length, timeoutMs);
                    if (r == 0) return -1;
                    int status = BitConverter.ToInt32(reply, 4);
                    if (status != 0) return -1;
                    return BitConverter.ToInt32(reply, 8);
                }
                finally { IcmpCloseHandle(h); }
            }
            catch { return -1; }
        }

        public static Native.MEMORYSTATUSEX MemStatus()
        {
            Native.MEMORYSTATUSEX ms = new Native.MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            Native.GlobalMemoryStatusEx(ref ms);
            return ms;
        }
    }

    // ============================================================
    //  每核 CPU 负载采样（NtQuerySystemInformation SystemProcessorPerformanceInformation）
    // ============================================================
    public class PerCoreSampler
    {
        [StructLayout(LayoutKind.Sequential)]
        struct ProcPerf
        {
            public long IdleTime;
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public uint InterruptCount;
        }
        long[] prevIdle; long[] prevKernel; long[] prevUser;

        public double[] Sample()
        {
            int n = Environment.ProcessorCount;
            double[] usage = new double[n];
            try
            {
                int sz = Marshal.SizeOf(typeof(ProcPerf));
                IntPtr buf = Marshal.AllocHGlobal(sz * n);
                try
                {
                    int ret;
                    int st = Native.NtQuerySystemInformation(8, buf, sz * n, out ret);
                    if (st != 0) return new double[0];
                    if (prevIdle == null)
                    {
                        prevIdle = new long[n]; prevKernel = new long[n]; prevUser = new long[n];
                        for (int i = 0; i < n; i++)
                        {
                            ProcPerf p = (ProcPerf)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + (long)i * sz), typeof(ProcPerf));
                            prevIdle[i] = p.IdleTime; prevKernel[i] = p.KernelTime; prevUser[i] = p.UserTime;
                        }
                        return usage;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        ProcPerf p = (ProcPerf)Marshal.PtrToStructure(new IntPtr(buf.ToInt64() + (long)i * sz), typeof(ProcPerf));
                        long di = p.IdleTime - prevIdle[i];
                        long dk = p.KernelTime - prevKernel[i];
                        long du = p.UserTime - prevUser[i];
                        long tot = dk + du;
                        usage[i] = tot > 0 ? Math.Max(0, Math.Min(100, 100.0 * (tot - di) / tot)) : 0;
                        prevIdle[i] = p.IdleTime; prevKernel[i] = p.KernelTime; prevUser[i] = p.UserTime;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return new double[0]; }
            return usage;
        }
    }
}
