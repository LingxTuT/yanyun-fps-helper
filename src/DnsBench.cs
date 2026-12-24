using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LatencyReducer
{
    public class DnsSrv
    {
        public string ip;
        public string name;
        public double avg = -1;
        public double min = -1;
        public double loss = 100;
        public int ok;
        public int total;
    }

    // ============================================================
    //  公共 DNS 实测（真实 UDP 查询计时）
    // ============================================================
    public static class DnsBench
    {
        static readonly string[] IPs = new string[] {
            "223.5.5.5", "223.6.6.6", "119.29.29.29", "119.28.28.28",
            "180.76.76.76", "114.114.114.114", "1.2.4.8", "210.2.4.8",
            "101.226.4.6", "8.8.8.8", "1.1.1.1"
        };
        static readonly string[] Labels = new string[] {
            "阿里 DNS", "阿里 DNS 备", "腾讯 DNSPod", "DNSPod 备",
            "百度 DNS", "114 DNS", "CNNIC", "CNNIC 备",
            "电信 DNS·上海", "Google", "Cloudflare"
        };
        static readonly string[] Domains = new string[] { "www.baidu.com", "www.qq.com", "www.163.com" };
        const int PerServer = 3;
        const int QueryTimeout = 1200;

        static byte[] BuildQuery(string domain, ushort id)
        {
            List<byte> b = new List<byte>(64);
            b.Add((byte)(id >> 8));
            b.Add((byte)(id & 0xff));
            b.Add(0x01); b.Add(0x00); // RD=1
            b.Add(0x00); b.Add(0x01); // QDCOUNT=1
            b.Add(0); b.Add(0); b.Add(0); b.Add(0); b.Add(0); b.Add(0);
            string[] parts = domain.Split('.');
            for (int i = 0; i < parts.Length; i++)
            {
                byte[] pb = Encoding.ASCII.GetBytes(parts[i]);
                b.Add((byte)pb.Length);
                b.AddRange(pb);
            }
            b.Add(0);
            b.Add(0x00); b.Add(0x01); // QTYPE A
            b.Add(0x00); b.Add(0x01); // QCLASS IN
            return b.ToArray();
        }

        static double QueryOnce(string server, string domain, ushort id, int timeoutMs)
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                using (UdpClient udp = new UdpClient())
                {
                    udp.Client.ReceiveTimeout = timeoutMs;
                    udp.Client.SendTimeout = timeoutMs;
                    IPEndPoint ep = new IPEndPoint(IPAddress.Parse(server), 53);
                    byte[] q = BuildQuery(domain, id);
                    udp.Send(q, q.Length, ep);
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref from);
                    sw.Stop();
                    if (resp == null || resp.Length < 12) return -1;
                    if (((resp[0] << 8) | resp[1]) != id) return -1;
                    if ((resp[2] & 0x80) == 0) return -1; // 必须是响应包
                    return sw.Elapsed.TotalMilliseconds;
                }
            }
            catch { return -1; }
        }

        static DnsSrv MeasureOne(string ip, string label)
        {
            DnsSrv s = new DnsSrv();
            s.ip = ip; s.name = label; s.total = PerServer;
            List<double> ok = new List<double>();
            int fail = 0;
            ushort id = (ushort)((ip.GetHashCode() & 0x3FFF) + 1000);
            for (int i = 0; i < PerServer; i++)
            {
                id++;
                double ms = QueryOnce(ip, Domains[i % Domains.Length], id, QueryTimeout);
                if (ms >= 0) ok.Add(ms);
                else
                {
                    fail++;
                    if (ok.Count == 0 && i == 0) { fail = PerServer; break; } // 首个查询超时：直接判不可用
                }
                Thread.Sleep(30);
            }
            s.ok = ok.Count;
            s.loss = PerServer > 0 ? fail * 100.0 / PerServer : 100;
            if (ok.Count > 0)
            {
                double sum = 0, mn = double.MaxValue;
                for (int i = 0; i < ok.Count; i++) { sum += ok[i]; if (ok[i] < mn) mn = ok[i]; }
                s.avg = sum / ok.Count;
                s.min = mn;
            }
            return s;
        }

        public static List<DnsSrv> Run(out string bestIp, out double bestMs)
        {
            List<DnsSrv> list = new List<DnsSrv>();
            object lk = new object();
            List<Thread> threads = new List<Thread>();
            for (int i = 0; i < IPs.Length; i++)
            {
                string ip = IPs[i];
                string label = Labels[i];
                Thread t = new Thread(delegate()
                {
                    DnsSrv r = MeasureOne(ip, label);
                    lock (lk) { list.Add(r); }
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }
            for (int i = 0; i < threads.Count; i++) threads[i].Join(6000);

            list.Sort(delegate(DnsSrv a, DnsSrv b)
            {
                bool fa = a.avg < 0, fb = b.avg < 0;
                if (fa != fb) return fa ? 1 : -1;
                if (fa) return string.CompareOrdinal(a.ip, b.ip);
                return a.avg.CompareTo(b.avg);
            });

            bestIp = ""; bestMs = -1;
            if (list.Count > 0 && list[0].avg >= 0)
            {
                bestIp = list[0].ip;
                bestMs = list[0].avg;
                try
                {
                    Settings.Set("dnsBestIp", bestIp);
                    Settings.Set("dnsBestMs", Math.Round(bestMs, 1));
                    Settings.Set("dnsBenchTs", DateTime.Now.ToString("MM-dd HH:mm"));
                }
                catch { }
            }
            L.Write("DnsBench best=" + bestIp + " ms=" + bestMs.ToString("0.0") + " n=" + list.Count);
            return list;
        }

        public static Dictionary<string, object> Payload(List<DnsSrv> list, string bestIp, double bestMs)
        {
            List<Dictionary<string, object>> arr = new List<Dictionary<string, object>>();
            if (list != null)
            {
                foreach (DnsSrv s in list)
                {
                    arr.Add(Util.Obj(
                        "ip", s.ip, "name", s.name,
                        "avg", Math.Round(s.avg, 1), "min", Math.Round(s.min, 1),
                        "loss", Math.Round(s.loss, 0), "ok", s.ok, "total", s.total));
                }
            }
            return Util.Obj("ok", bestIp.Length > 0, "best", bestIp, "bestMs", Math.Round(bestMs, 1),
                "list", arr, "ts", DateTime.Now.ToString("HH:mm:ss"));
        }

        // 校园网 / 单位网判断：活动网卡带域名后缀（AD 域）视为内网环境，自动跳过
        public static string CampusReason()
        {
            try
            {
                List<NetworkInterface> nics = Opt.ActiveNics();
                foreach (NetworkInterface ni in nics)
                {
                    string suffix = "";
                    try { suffix = ni.GetIPProperties().DnsSuffix; } catch { }
                    if (string.IsNullOrEmpty(suffix)) continue;
                    string low = suffix.ToLowerInvariant();
                    // 家用路由器偶尔也会下发 lan/home 之类后缀，不算单位网
                    if (low == "lan" || low == "home" || low == "local" || low == "localdomain" || low == "home.arpa" || low == "router" || low == "gateway") continue;
                    return "域名后缀 " + suffix;
                }
            }
            catch { }
            return "";
        }
    }
}
