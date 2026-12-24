package com.yanyun.fpshelper;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.PixelFormat;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.VpnService;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.ParcelFileDescriptor;
import android.provider.Settings;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;

import java.io.FileInputStream;
import java.net.ConnectException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.HashMap;
import java.util.Map;

// 断线换线（VpnService） + 悬浮控制小窗
//  · 循环：接管流量丢包 N 秒 → 游戏掉线 → 关闭隧道 → 等待游戏重连
//  · 悬浮窗：显示当前延迟（对 host:port 做 protect 后的 TCP 握手计时），两个按钮：
//      继续刷线 —— 到达设定轮数后继续下一轮（刷线中则仅提示正在刷）
//      完成     —— 停止刷线并关闭悬浮窗
//  · 不转发数据、不改游戏文件、不注入、不读内存；风险由用户在 App 内勾选确认
public class RelayVpnService extends VpnService {
    public static volatile boolean active = false;
    public static volatile int phase = 0;   // 0 空闲 / 1 断线中 / 2 等待重连 / 3 达到轮数等待选择
    public static volatile int round = 0;
    public static volatile int roundsTotal = 0;
    public static volatile String lastMsg = "";
    public static volatile String pkgUsed = "";
    // 通过 VPN 隧道内数据包解析出的游戏服务器端点（固定线路用）
    public static volatile String curIp = "";
    public static volatile String curPort = "";
    public static volatile String pinIp = "";
    public static volatile String pinPort = "";
    private final HashMap<String, Integer> observed = new HashMap<String, Integer>();
    private SharedPreferences sp;
    private Button bPin;

    static final String CH = "yy_relay";
    static final int NOTI = 1002;

    private final Handler mainH = new Handler(Looper.getMainLooper());
    private final Object resumeLock = new Object();
    private volatile boolean resumeFlag = false;
    private volatile boolean stopRequested = false;
    private volatile boolean running = false;

    private ParcelFileDescriptor tun;
    private Thread worker;
    private Thread probeThread;

    private String host = "223.5.5.5";
    private int port = 443;

    // 悬浮窗
    private WindowManager wm;
    private LinearLayout overlay;
    private TextView latTv;
    private TextView subTv;
    private WindowManager.LayoutParams lp;
    private float downX, downY;
    private int startX, startY;

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && "stop".equals(intent.getAction())) {
            stopRequested = true;
            synchronized (resumeLock) { resumeLock.notifyAll(); }
            return START_NOT_STICKY;
        }
        final int blockSec = Math.max(1, Math.min(60, intent == null ? 8 : intent.getIntExtra("blockSec", 8)));
        final int gapSec = Math.max(1, Math.min(120, intent == null ? 12 : intent.getIntExtra("gapSec", 12)));
        final int rounds = intent == null ? 1 : Math.max(0, intent.getIntExtra("rounds", 1));
        final String pkg = intent == null ? "" : (intent.getStringExtra("pkg") == null ? "" : intent.getStringExtra("pkg"));
        pkgUsed = pkg;
        String h = intent == null ? null : intent.getStringExtra("host");
        if (h != null && h.trim().length() > 0) host = h.trim();
        int p = intent == null ? 0 : intent.getIntExtra("port", 0);
        if (p > 0 && p < 65536) port = p;

        startForegroundSafe();
        if (running) return START_STICKY;
        running = true;
        stopRequested = false;
        resumeFlag = false;
        round = 0;
        roundsTotal = rounds;
        active = true;
        lastMsg = "";
        curIp = ""; curPort = "";
        try {
            sp = getSharedPreferences("yy", MODE_PRIVATE);
            if (pinIp.isEmpty()) {
                pinIp = sp.getString("pin_ip", "");
                pinPort = sp.getString("pin_port", "");
            }
        } catch (Exception e) { }
        showOverlay();
        setSub("准备开始刷线…");
        worker = new Thread(new Runnable() {
            public void run() { loop(blockSec, gapSec, rounds, pkg); }
        });
        worker.start();
        probeThread = new Thread(new Runnable() {
            public void run() { probeLoop(); }
        });
        probeThread.setDaemon(true);
        probeThread.start();
        return START_STICKY;
    }

    private void loop(int blockSec, int gapSec, int rounds, String pkg) {
        int served = 0;
        try {
            while (!stopRequested) {
                if (rounds > 0 && served >= rounds) {
                    phase = 3;
                    setSub("已完成 " + served + " 轮 · 点「继续刷线」接着刷，或「完成」");
                    updateNoti("已完成 " + served + " 轮，等你在悬浮窗选择：继续刷线 / 完成");
                    synchronized (resumeLock) {
                        while (!stopRequested && !resumeFlag) {
                            try { resumeLock.wait(300); } catch (InterruptedException ie) { }
                        }
                    }
                    resumeFlag = false;
                    if (stopRequested) break;
                    served = 0; // 继续刷线：重新计轮
                }
                round++;
                served++;
                phase = 1;
                setSub("断线中…（第 " + round + (rounds > 0 ? "/" + rounds : "") + " 轮）");
                updateNoti("断线换线：第 " + round + (rounds > 0 ? "/" + rounds : "") + " 轮，断线 " + blockSec + " 秒…");
                synchronized (observed) { observed.clear(); }
                if (!startBlock(pkg)) {
                    lastMsg = "建立 VPN 失败（未授权、或被其它 VPN / 加速器占用）";
                    setSub("建立 VPN 失败");
                    break;
                }
                // 先拦 0.9 秒：这期间游戏的包会进隧道 → 解析出它连的服务器 IP:端口
                for (int i = 0; i < 9 && !stopRequested; i++) sleepMs(100);
                String obs = topObserved();
                boolean pinMatch = false;
                if (!obs.isEmpty()) {
                    int c = obs.lastIndexOf(':');
                    curIp = obs.substring(0, c);
                    curPort = obs.substring(c + 1);
                    int cpn = 0;
                    try { cpn = Integer.parseInt(curPort); } catch (Exception e) { }
                    double lat = measureLatency(curIp, cpn > 0 ? cpn : 443);
                    setSub("当前线路 " + curIp + ":" + curPort + " · " + (lat >= 0 ? Math.round(lat) + " ms" : "超时"));
                    if (!pinIp.isEmpty() && pinIp.equals(curIp)) pinMatch = true;
                } else {
                    curIp = ""; curPort = "";
                }
                if (pinMatch) {
                    // 已经是固定线路：本轮只拦了 ~0.9 秒，立即放开并自动停
                    stopBlock();
                    lastMsg = "已在固定线路 " + pinIp + ":" + pinPort + "，自动停止";
                    break;
                }
                int remain = blockSec * 10 - 9;
                if (remain < 1) remain = 1;
                for (int i = 0; i < remain && !stopRequested; i++) sleepMs(100);
                stopBlock();
                if (stopRequested) break;
                sleepMs(600);
                phase = 2;
                setSub("等待游戏重连…（" + gapSec + " 秒）");
                updateNoti("等待游戏重连（" + gapSec + " 秒）…");
                for (int i = 0; i < gapSec * 10 && !stopRequested; i++) sleepMs(100);
            }
            lastMsg = stopRequested ? "已停止断线换线" : (lastMsg.isEmpty() ? ("已完成 " + round + " 轮断线换线") : lastMsg);
        } catch (Exception e) {
            lastMsg = "异常：" + e.getMessage();
        }
        shutdown(lastMsg);
    }

    private void sleepMs(int ms) {
        try { Thread.sleep(ms); } catch (InterruptedException e) { }
    }

    // ---------------- 延迟探针（protect 让探针 socket 绕过自己的 VPN，断线期间也能测） ----------------
    private void probeLoop() {
        while (running && !stopRequested) {
            String h = curIp.isEmpty() ? host : curIp;
            int p = port;
            if (!curIp.isEmpty() && !curPort.isEmpty()) { try { p = Integer.parseInt(curPort); } catch (Exception e) { } }
            final double ms = measureLatency(h, p);
            mainH.post(new Runnable() {
                public void run() {
                    try {
                        if (latTv == null) return;
                        if (ms < 0) {
                            latTv.setText("当前延迟 超时");
                            latTv.setTextColor(0xFFFF8A8A);
                        } else {
                            latTv.setText("当前延迟 " + Math.round(ms) + " ms");
                            int col = ms > 80 ? 0xFFFFC778 : 0xFF6EE8B5;
                            latTv.setTextColor(col);
                        }
                    } catch (Exception e) { }
                }
            });
            sleepMs(1200);
        }
    }

    private double measureLatency(String h, int p) {
        Socket s = new Socket();
        try {
            try { protect(s); } catch (Exception e) { }
            long t0 = System.nanoTime();
            try {
                s.connect(new InetSocketAddress(h, p), 700);
                return (System.nanoTime() - t0) / 1e6;
            } catch (ConnectException ce) {
                return (System.nanoTime() - t0) / 1e6; // 对方回 RST 也算到达
            } catch (Exception e) {
                return -1;
            }
        } catch (Exception e) {
            return -1;
        } finally {
            try { s.close(); } catch (Exception ig) { }
        }
    }

    // 从隧道里读到的包解析出「最可能的目标端点」（游戏服务器）
    private String topObserved() {
        String best = ""; int bc = 0;
        synchronized (observed) {
            for (Map.Entry<String, Integer> e : observed.entrySet()) {
                if (e.getValue() > bc) { bc = e.getValue(); best = e.getKey(); }
            }
        }
        return best;
    }

    private void onPacket(byte[] buf, int n) {
        try {
            if (n < 28) return;
            int ver = (buf[0] & 0xF0) >> 4;
            String dst = ""; int dport = 0; int proto = 0;
            if (ver == 4) {
                int ihl = (buf[0] & 0x0F) * 4;
                if (ihl < 20 || n < ihl + 4) return;
                proto = buf[9] & 0xFF;
                dst = (buf[16] & 0xFF) + "." + (buf[17] & 0xFF) + "." + (buf[18] & 0xFF) + "." + (buf[19] & 0xFF);
                dport = ((buf[ihl + 2] & 0xFF) << 8) | (buf[ihl + 3] & 0xFF);
            } else if (ver == 6) {
                if (n < 44) return;
                proto = buf[6] & 0xFF;
                byte[] a = new byte[16];
                System.arraycopy(buf, 24, a, 0, 16);
                dst = InetAddress.getByAddress(a).getHostAddress();
                dport = ((buf[42] & 0xFF) << 8) | (buf[43] & 0xFF);
            } else return;
            if (proto != 6 && proto != 17) return;
            if (dport <= 0 || dport == 443 || dport == 80 || dport == 53 || dport == 123) return;
            if (dst == null || dst.length() == 0) return;
            if (dst.startsWith("10.") || dst.startsWith("192.168.") || dst.startsWith("127.") || dst.startsWith("169.254.") || dst.startsWith("172.16.") || dst.startsWith("172.17.") || dst.startsWith("172.18.") || dst.startsWith("172.19.") || dst.startsWith("172.2") || dst.startsWith("172.3") || dst.startsWith("fd00") || dst.startsWith("fe80") || dst.startsWith("::")) return;
            String k = dst + ":" + dport;
            synchronized (observed) {
                Integer c = observed.get(k);
                observed.put(k, c == null ? 1 : c + 1);
            }
        } catch (Exception e) { }
    }

    // ---------------- 悬浮控制小窗 ----------------
    private void showOverlay() {
        try {
            if (overlay != null) return;
            if (Build.VERSION.SDK_INT >= 23 && !Settings.canDrawOverlays(this)) return; // 没权限就不显示悬浮窗（不影响刷线）
            wm = (WindowManager) getSystemService(WINDOW_SERVICE);
            final float d = getResources().getDisplayMetrics().density;

            overlay = new LinearLayout(this);
            overlay.setOrientation(LinearLayout.VERTICAL);
            overlay.setPadding((int) (14 * d), (int) (10 * d), (int) (14 * d), (int) (10 * d));
            GradientDrawable bg = new GradientDrawable();
            bg.setColor(0xE00A0E13);
            bg.setCornerRadius(16 * d);
            bg.setStroke((int) (1 * d), 0x883DDC97);
            overlay.setBackground(bg);

            latTv = new TextView(this);
            latTv.setText("当前延迟 --");
            latTv.setTextColor(0xFF6EE8B5);
            latTv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 16);
            latTv.setTypeface(Typeface.DEFAULT_BOLD);
            latTv.setSingleLine(true);
            overlay.addView(latTv);

            subTv = new TextView(this);
            subTv.setText("准备中…");
            subTv.setTextColor(0xFF9FB0C4);
            subTv.setTextSize(TypedValue.COMPLEX_UNIT_SP, 11);
            subTv.setSingleLine(true);
            overlay.addView(subTv);

            LinearLayout btns = new LinearLayout(this);
            btns.setOrientation(LinearLayout.HORIZONTAL);
            LinearLayout.LayoutParams blp = new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
            blp.topMargin = (int) (8 * d);

            Button bContinue = new Button(this);
            bContinue.setText("继续刷线");
            bContinue.setAllCaps(false);
            bContinue.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
            bContinue.setTextColor(0xFFE8F7EF);
            bContinue.setPadding((int) (12 * d), (int) (4 * d), (int) (12 * d), (int) (4 * d));
            bContinue.setMinHeight(0);
            bContinue.setMinimumHeight(0);
            bContinue.setMinWidth(0);
            bContinue.setMinimumWidth(0);
            GradientDrawable g1 = new GradientDrawable();
            g1.setColor(0xFF1E7B57);
            g1.setCornerRadius(12 * d);
            bContinue.setBackground(g1);
            bContinue.setOnClickListener(new View.OnClickListener() {
                public void onClick(View v) {
                    if (phase == 3) {
                        resumeFlag = true;
                        synchronized (resumeLock) { resumeLock.notifyAll(); }
                        setSub("继续刷线…");
                    } else {
                        setSub("正在刷线中… 点「完成」可停止");
                    }
                }
            });
            btns.addView(bContinue, blp);

            // 固定线路按钮：把当前识别到的服务器 IP 固定 / 取消
            bPin = new Button(this);
            bPin.setText(pinIp.isEmpty() ? "固定线路" : "取消固定");
            bPin.setAllCaps(false);
            bPin.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
            bPin.setTextColor(0xFFFFF2CC);
            bPin.setPadding((int) (12 * d), (int) (4 * d), (int) (12 * d), (int) (4 * d));
            bPin.setMinHeight(0);
            bPin.setMinimumHeight(0);
            bPin.setMinWidth(0);
            bPin.setMinimumWidth(0);
            GradientDrawable g3 = new GradientDrawable();
            g3.setColor(0xFF5C4A1E);
            g3.setCornerRadius(12 * d);
            bPin.setBackground(g3);
            LinearLayout.LayoutParams blp3 = new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
            blp3.topMargin = (int) (8 * d);
            blp3.leftMargin = (int) (8 * d);
            bPin.setOnClickListener(new View.OnClickListener() {
                public void onClick(View v) {
                    try {
                        if (sp == null) sp = getSharedPreferences("yy", MODE_PRIVATE);
                        if (pinIp.isEmpty()) {
                            if (curIp.isEmpty()) { setSub("还没识别到当前线路，等 1 秒再点「固定线路」"); return; }
                            pinIp = curIp; pinPort = curPort;
                            sp.edit().putString("pin_ip", pinIp).putString("pin_port", pinPort).apply();
                            setSub("已固定线路 " + pinIp + ":" + pinPort + " · 之后刷到这条线会自动停");
                            if (bPin != null) bPin.setText("取消固定");
                        } else {
                            pinIp = ""; pinPort = "";
                            sp.edit().remove("pin_ip").remove("pin_port").apply();
                            setSub("已取消固定线路");
                            if (bPin != null) bPin.setText("固定线路");
                        }
                    } catch (Exception e) { }
                }
            });
            btns.addView(bPin, blp3);

            Button bDone = new Button(this);
            bDone.setText("完成");
            bDone.setAllCaps(false);
            bDone.setTextSize(TypedValue.COMPLEX_UNIT_SP, 13);
            bDone.setTextColor(0xFFFFE5E5);
            bDone.setPadding((int) (12 * d), (int) (4 * d), (int) (12 * d), (int) (4 * d));
            bDone.setMinHeight(0);
            bDone.setMinimumHeight(0);
            bDone.setMinWidth(0);
            bDone.setMinimumWidth(0);
            GradientDrawable g2 = new GradientDrawable();
            g2.setColor(0xFF7A2E2E);
            g2.setCornerRadius(12 * d);
            bDone.setBackground(g2);
            LinearLayout.LayoutParams blp2 = new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT);
            blp2.topMargin = (int) (8 * d);
            blp2.leftMargin = (int) (8 * d);
            bDone.setOnClickListener(new View.OnClickListener() {
                public void onClick(View v) {
                    stopRequested = true;
                    synchronized (resumeLock) { resumeLock.notifyAll(); }
                    setSub("正在停止…");
                }
            });
            btns.addView(bDone, blp2);
            overlay.addView(btns);

            int type = Build.VERSION.SDK_INT >= 26 ? WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY : WindowManager.LayoutParams.TYPE_PHONE;
            lp = new WindowManager.LayoutParams(
                    WindowManager.LayoutParams.WRAP_CONTENT, WindowManager.LayoutParams.WRAP_CONTENT, type,
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE | WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL,
                    PixelFormat.TRANSLUCENT);
            lp.gravity = Gravity.TOP | Gravity.END;
            lp.x = 12;
            lp.y = 140;

            // 按住文字区域可拖动
            View.OnTouchListener drag = new View.OnTouchListener() {
                public boolean onTouch(View v, MotionEvent e) {
                    switch (e.getAction()) {
                        case MotionEvent.ACTION_DOWN:
                            downX = e.getRawX(); downY = e.getRawY(); startX = lp.x; startY = lp.y;
                            return true;
                        case MotionEvent.ACTION_MOVE:
                            lp.x = startX - (int) (e.getRawX() - downX);
                            lp.y = startY + (int) (e.getRawY() - downY);
                            try { wm.updateViewLayout(overlay, lp); } catch (Exception ig) { }
                            return true;
                    }
                    return false;
                }
            };
            latTv.setOnTouchListener(drag);
            subTv.setOnTouchListener(drag);

            wm.addView(overlay, lp);
        } catch (Exception e) {
            overlay = null; latTv = null; subTv = null;
        }
    }

    private void removeOverlay() {
        mainH.post(new Runnable() {
            public void run() {
                try { if (wm != null && overlay != null) wm.removeView(overlay); } catch (Exception e) { }
                overlay = null; latTv = null; subTv = null; wm = null;
            }
        });
    }

    private void setSub(final String text) {
        mainH.post(new Runnable() {
            public void run() {
                try { if (subTv != null) subTv.setText(text); } catch (Exception e) { }
            }
        });
    }

    // ---------------- 隧道黑洞 ----------------
    private boolean startBlock(String pkg) {
        try {
            Builder b = new Builder();
            b.setSession("燕云断线换线");
            b.addAddress("10.111.0.2", 30);
            b.addRoute("0.0.0.0", 0);
            // IPv6 也要接管：手机 5G/Wi-Fi 常走 IPv6，只拦 IPv4 的话游戏 IPv6 流量会绕过隧道 → 不会掉线
            try { b.addAddress("fd00:1:1:1::2", 64); } catch (Exception e) { }
            try { b.addRoute("::", 0); } catch (Exception e) { }
            try { b.addDnsServer("223.5.5.5"); } catch (Exception e) { }
            b.setMtu(1500);
            if (pkg != null && pkg.length() > 0) {
                try { b.addAllowedApplication(pkg); } catch (Exception e) { /* 包名无效则退化为全部应用 */ }
            }
            ParcelFileDescriptor fd = b.establish();
            if (fd == null) return false;
            synchronized (this) { tun = fd; }
            Thread drain = new Thread(new Runnable() {
                public void run() {
                    try {
                        final FileInputStream in = new FileInputStream(fd.getFileDescriptor());
                        byte[] buf = new byte[32767];
                        while (running && !stopRequested) {
                            int n = in.read(buf);
                            if (n < 0) break;
                            onPacket(buf, n);
                        }
                    } catch (Exception e) { }
                }
            });
            drain.setDaemon(true);
            drain.start();
            return true;
        } catch (Exception e) {
            lastMsg = "startBlock：" + e.getMessage();
            return false;
        }
    }

    private void stopBlock() {
        ParcelFileDescriptor f;
        synchronized (this) { f = tun; tun = null; }
        if (f != null) { try { f.close(); } catch (Exception e) { } }
    }

    private void shutdown(String msg) {
        lastMsg = msg;
        running = false;
        phase = 0;
        active = false;
        stopBlock();
        removeOverlay();
        try {
            if (Build.VERSION.SDK_INT >= 24) stopForeground(STOP_FOREGROUND_REMOVE);
            else stopForeground(true);
        } catch (Exception e) { }
        try { stopSelf(); } catch (Exception e) { }
    }

    @Override
    public void onDestroy() {
        stopRequested = true;
        running = false;
        phase = 0;
        active = false;
        stopBlock();
        removeOverlay();
        super.onDestroy();
    }

    private void startForegroundSafe() {
        try {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            Notification.Builder b;
            if (Build.VERSION.SDK_INT >= 26) {
                NotificationChannel ch = new NotificationChannel(CH, "断线换线", NotificationManager.IMPORTANCE_LOW);
                nm.createNotificationChannel(ch);
                b = new Notification.Builder(this, CH);
            } else {
                b = new Notification.Builder(this);
            }
            Intent open = new Intent(this, MainActivity.class);
            PendingIntent pi = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE);
            b.setContentTitle("燕云帧率延迟小助手").setContentText("断线换线运行中…").setSmallIcon(R.mipmap.ic_launcher).setContentIntent(pi);
            startForeground(NOTI, b.build());
        } catch (Exception e) { }
    }

    private void updateNoti(String text) {
        try {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            Notification.Builder b;
            if (Build.VERSION.SDK_INT >= 26) b = new Notification.Builder(this, CH);
            else b = new Notification.Builder(this);
            Intent open = new Intent(this, MainActivity.class);
            PendingIntent pi = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE);
            b.setContentTitle("燕云帧率延迟小助手").setContentText(text).setSmallIcon(R.mipmap.ic_launcher).setContentIntent(pi);
            nm.notify(NOTI, b.build());
        } catch (Exception e) { }
    }
}
