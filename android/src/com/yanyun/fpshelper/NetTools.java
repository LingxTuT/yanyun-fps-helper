package com.yanyun.fpshelper;

import android.app.ActivityManager;
import android.content.Context;
import android.content.pm.PackageManager;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.RouteInfo;
import android.net.wifi.WifiInfo;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.util.DisplayMetrics;
import android.view.Display;
import android.view.WindowManager;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.DataOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.net.ConnectException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.util.ArrayList;
import java.util.List;
import java.util.Random;

// 所有方法都是阻塞式，由调用方放到后台线程里执行
public class NetTools {

    // ---------------- 设备信息 ----------------
    public static JSONObject deviceInfo(Context c) {
        JSONObject o = new JSONObject();
        try {
            o.put("model", (Build.MANUFACTURER + " " + Build.MODEL).trim());
            o.put("android", Build.VERSION.RELEASE + "（API " + Build.VERSION.SDK_INT + "）");
            o.put("cores", Runtime.getRuntime().availableProcessors());
            ActivityManager am = (ActivityManager) c.getSystemService(Context.ACTIVITY_SERVICE);
            if (am != null) {
                ActivityManager.MemoryInfo mi = new ActivityManager.MemoryInfo();
                am.getMemoryInfo(mi);
                o.put("memTotal", Math.round(mi.totalMem / 1048576.0));
                o.put("memAvail", Math.round(mi.availMem / 1048576.0));
                o.put("lowMem", mi.lowMemory);
            }
            DisplayMetrics dm = c.getResources().getDisplayMetrics();
            o.put("dpi", dm.densityDpi);
            o.put("screen", dm.widthPixels + " x " + dm.heightPixels);
            o.put("density", Math.round(dm.density * 100) / 100.0);
            try {
                WindowManager wm = (WindowManager) c.getSystemService(Context.WINDOW_SERVICE);
                Display d = wm.getDefaultDisplay();
                o.put("refreshRate", Math.round(d.getRefreshRate() * 10) / 10.0);
                double max = 0;
                Display.Mode[] modes = d.getSupportedModes();
                if (modes != null) for (Display.Mode m : modes) if (m.getRefreshRate() > max) max = m.getRefreshRate();
                o.put("maxRefreshRate", Math.round(max * 10) / 10.0);
            } catch (Exception e) { }
        } catch (Exception e) { }
        return o;
    }

    // ---------------- 网络状态 / Wi-Fi ----------------
    public static JSONObject netInfo(Context c) {
        JSONObject o = new JSONObject();
        try {
            ConnectivityManager cm = (ConnectivityManager) c.getSystemService(Context.CONNECTIVITY_SERVICE);
            Network n = cm == null ? null : cm.getActiveNetwork();
            String type = "none";
            String gw = "", local = "", iface = "";
            JSONArray dns = new JSONArray();
            String privateDns = "";
            if (n != null) {
                NetworkCapabilities nc = cm.getNetworkCapabilities(n);
                type = "other";
                if (nc != null) {
                    if (nc.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) type = "wifi";
                    else if (nc.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR)) type = "cellular";
                    else if (nc.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)) type = "ethernet";
                    else if (nc.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) type = "vpn";
                }
                LinkProperties lp = cm.getLinkProperties(n);
                if (lp != null) {
                    iface = lp.getInterfaceName() == null ? "" : lp.getInterfaceName();
                    try {
                        for (RouteInfo r : lp.getRoutes()) {
                            if (r.isDefaultRoute() && r.getGateway() instanceof Inet4Address) { gw = r.getGateway().getHostAddress(); break; }
                        }
                    } catch (Exception e) { }
                    try {
                        for (LinkAddress la : lp.getLinkAddresses()) {
                            if (la.getAddress() instanceof Inet4Address) { local = la.getAddress().getHostAddress(); break; }
                        }
                    } catch (Exception e) { }
                    try {
                        for (InetAddress a : lp.getDnsServers()) dns.put(a.getHostAddress());
                    } catch (Exception e) { }
                    if (Build.VERSION.SDK_INT >= 28) {
                        try {
                            if (lp.isPrivateDnsActive()) privateDns = lp.getPrivateDnsServerName() == null ? "已开启" : lp.getPrivateDnsServerName();
                        } catch (Exception e) { }
                    }
                }
            }
            o.put("type", type);
            o.put("iface", iface);
            o.put("localIp", local);
            o.put("gateway", gw);
            o.put("dns", dns);
            o.put("privateDns", privateDns);

            boolean locOk = c.checkSelfPermission(android.Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED;
            o.put("locationPermission", locOk);

            WifiManager wm = (WifiManager) c.getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wm != null) {
                WifiInfo wi = wm.getConnectionInfo();
                if (wi != null) {
                    int rssi = wi.getRssi();
                    o.put("rssi", rssi);
                    o.put("linkSpeed", wi.getLinkSpeed());
                    int freq = wi.getFrequency();
                    o.put("freq", freq);
                    String band = "";
                    int channel = 0;
                    if (freq >= 2400 && freq < 2500) { band = "2.4GHz"; channel = Math.round((freq - 2407) / 5f); }
                    else if (freq >= 4900 && freq < 5900) { band = "5GHz"; channel = Math.round((freq - 5000) / 5f); }
                    else if (freq >= 5925 && freq < 7125) { band = "6GHz"; channel = Math.round((freq - 5950) / 5f); }
                    o.put("band", band);
                    o.put("channel", channel);
                    String ssid = "";
                    if (locOk) {
                        try { ssid = wi.getSSID(); if (ssid == null) ssid = ""; } catch (Exception e) { }
                    }
                    o.put("ssid", ssid);
                }
            }
        } catch (Exception e) { }
        return o;
    }

    // ---------------- TCP 延迟测试（tcping） ----------------
    public static JSONObject tcping(String host, int port, int count, int timeoutMs) {
        JSONObject o = new JSONObject();
        try {
            if (host == null) host = "";
            host = host.trim();
            if (count < 1) count = 1;
            if (count > 50) count = 50;
            if (port < 1 || port > 65535) port = 443;
            if (timeoutMs < 200) timeoutMs = 200;
            if (timeoutMs > 3000) timeoutMs = 3000;

            List<Double> rtts = new ArrayList<Double>();
            int lost = 0;
            InetAddress addr = null;
            try { addr = InetAddress.getByName(host); } catch (Exception e) { addr = null; }
            if (addr == null) {
                o.put("ok", false); o.put("msg", "解析地址失败：" + host); o.put("count", count);
                return o;
            }
            for (int i = 0; i < count; i++) {
                Socket s = new Socket();
                long t0 = System.nanoTime();
                boolean reached = false;
                try {
                    s.connect(new InetSocketAddress(addr, port), timeoutMs);
                    reached = true;
                } catch (SocketTimeoutException e) {
                    reached = false;
                } catch (ConnectException e) {
                    reached = true; // 对方回了 RST，也算到达（测的就是 RTT）
                } catch (Exception e) {
                    reached = false;
                } finally {
                    try { s.close(); } catch (Exception ig) { }
                }
                double ms = (System.nanoTime() - t0) / 1e6;
                if (reached) rtts.add(ms); else lost++;
                if (i < count - 1) { try { Thread.sleep(120); } catch (InterruptedException ie) { } }
            }
            o.put("ok", rtts.size() > 0);
            o.put("host", host);
            o.put("port", port);
            o.put("count", count);
            o.put("lost", lost);
            o.put("loss", Math.round(lost * 1000.0 / count) / 10.0);
            if (rtts.size() > 0) {
                double sum = 0, mn = 1e9, mx = 0;
                for (double v : rtts) { sum += v; if (v < mn) mn = v; if (v > mx) mx = v; }
                double avg = sum / rtts.size();
                double jitSum = 0;
                for (int i = 1; i < rtts.size(); i++) jitSum += Math.abs(rtts.get(i) - rtts.get(i - 1));
                double jitter = rtts.size() > 1 ? jitSum / (rtts.size() - 1) : 0;
                o.put("avg", Math.round(avg * 10) / 10.0);
                o.put("min", Math.round(mn * 10) / 10.0);
                o.put("max", Math.round(mx * 10) / 10.0);
                o.put("jitter", Math.round(jitter * 10) / 10.0);
                JSONArray curve = new JSONArray();
                for (double v : rtts) curve.put(Math.round(v * 10) / 10.0);
                o.put("curve", curve);
            } else {
                o.put("msg", "全部超时（目标不可达或端口被丢包）");
            }
        } catch (Exception e) {
            try { o.put("ok", false); o.put("msg", "异常：" + e.getMessage()); } catch (Exception ig) { }
        }
        return o;
    }

    // ---------------- DNS 测速（UDP 53 自建查询包） ----------------
    private static byte[] buildDnsQuery(int id, String domain) throws Exception {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        DataOutputStream d = new DataOutputStream(b);
        d.writeShort(id);
        d.writeShort(0x0100);
        d.writeShort(1);
        d.writeShort(0);
        d.writeShort(0);
        d.writeShort(0);
        for (String part : domain.split("\\.")) {
            d.writeByte(part.length());
            d.writeBytes(part);
        }
        d.writeByte(0);
        d.writeShort(1); // A
        d.writeShort(1); // IN
        d.flush();
        return b.toByteArray();
    }

    public static double dnsQueryMs(String server, String domain, int timeoutMs) {
        DatagramSocket sock = null;
        try {
            int id = new Random().nextInt(0xFFFE) + 1;
            byte[] q = buildDnsQuery(id, domain);
            sock = new DatagramSocket();
            sock.setSoTimeout(timeoutMs);
            long t0 = System.nanoTime();
            sock.send(new DatagramPacket(q, q.length, InetAddress.getByName(server), 53));
            byte[] buf = new byte[512];
            DatagramPacket r = new DatagramPacket(buf, buf.length);
            sock.receive(r);
            double ms = (System.nanoTime() - t0) / 1e6;
            if (r.getLength() < 12) return -1;
            int rid = ((buf[0] & 0xFF) << 8) | (buf[1] & 0xFF);
            if (rid != id) return -1;
            return ms;
        } catch (Exception e) {
            return -1;
        } finally {
            try { if (sock != null) sock.close(); } catch (Exception e) { }
        }
    }

    public static JSONObject dnsBench(String domain, int tries) {
        JSONObject o = new JSONObject();
        try {
            if (domain == null || domain.trim().length() == 0) domain = "www.baidu.com";
            if (tries < 1) tries = 1;
            if (tries > 5) tries = 5;
            String[] servers = { "223.5.5.5", "223.6.6.6", "119.29.29.29", "114.114.114.114", "180.76.76.76", "1.2.4.8", "8.8.8.8", "1.1.1.1" };
            String[] names = { "阿里 DNS", "阿里 DNS 备", "腾讯 DNSPod", "114 DNS", "百度 DNS", "CNNIC sDNS", "Google DNS", "Cloudflare" };
            JSONArray list = new JSONArray();
            for (int i = 0; i < servers.length; i++) {
                List<Double> ok = new ArrayList<Double>();
                int lost = 0;
                for (int t = 0; t < tries; t++) {
                    double ms = dnsQueryMs(servers[i], domain, 1500);
                    if (ms >= 0) ok.add(ms); else lost++;
                    try { Thread.sleep(30); } catch (InterruptedException ie) { }
                }
                JSONObject e = new JSONObject();
                e.put("ip", servers[i]);
                e.put("name", names[i]);
                e.put("loss", Math.round(lost * 100.0 / tries));
                if (ok.size() > 0) {
                    double sum = 0; for (double v : ok) sum += v;
                    e.put("avg", Math.round(sum / ok.size() * 10) / 10.0);
                    e.put("ok", true);
                } else {
                    e.put("avg", -1);
                    e.put("ok", false);
                }
                list.put(e);
            }
            o.put("ok", true);
            o.put("domain", domain);
            o.put("list", list);
        } catch (Exception e) {
            try { o.put("ok", false); o.put("msg", e.getMessage()); } catch (Exception ig) { }
        }
        return o;
    }

    // ---------------- HTTP 小工具 / 公网 IP ----------------
    public static String httpGet(String urlStr, int timeoutMs) {
        HttpURLConnection conn = null;
        InputStream in = null;
        try {
            URL u = new URL(urlStr);
            conn = (HttpURLConnection) u.openConnection();
            conn.setConnectTimeout(timeoutMs);
            conn.setReadTimeout(timeoutMs);
            conn.setRequestProperty("User-Agent", "yanyun-fps-helper-android/1.0");
            conn.setInstanceFollowRedirects(true);
            int code = conn.getResponseCode();
            if (code >= 200 && code < 300) in = conn.getInputStream();
            else in = conn.getErrorStream();
            if (in == null) return null;
            BufferedReader br = new BufferedReader(new InputStreamReader(in, "UTF-8"));
            StringBuilder sb = new StringBuilder();
            String line;
            while ((line = br.readLine()) != null) sb.append(line);
            br.close();
            return sb.toString();
        } catch (Exception e) {
            return null;
        } finally {
            try { if (in != null) in.close(); } catch (Exception e) { }
            try { if (conn != null) conn.disconnect(); } catch (Exception e) { }
        }
    }

    public static JSONObject publicIp() {
        JSONObject o = new JSONObject();
        try {
            // 1) ip-api（http，国内可用）
            String raw = httpGet("http://ip-api.com/json/?fields=query,country,regionName,city,isp&lang=zh-CN", 6000);
            if (raw != null) {
                JSONObject j = new JSONObject(raw);
                String ip = j.optString("query", "");
                if (ip.length() > 0) {
                    o.put("ok", true);
                    o.put("ip", ip);
                    String area = (j.optString("country", "") + j.optString("regionName", "") + j.optString("city", "")).trim();
                    o.put("area", area);
                    o.put("isp", j.optString("isp", ""));
                    return o;
                }
            }
        } catch (Exception e) { }
        try {
            // 2) ipify
            String raw = httpGet("https://api.ipify.org?format=json", 6000);
            if (raw != null) {
                JSONObject j = new JSONObject(raw);
                String ip = j.optString("ip", "");
                if (ip.length() > 0) { o.put("ok", true); o.put("ip", ip); o.put("area", ""); o.put("isp", ""); return o; }
            }
        } catch (Exception e) { }
        try { o.put("ok", false); o.put("msg", "查询失败（无网络或超时）"); } catch (Exception e) { }
        return o;
    }
}
