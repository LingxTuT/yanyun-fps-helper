package com.yanyun.fpshelper;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Intent;
import android.net.VpnService;
import android.os.Build;
import android.os.ParcelFileDescriptor;

import java.io.FileInputStream;

// 断线换线：用 VpnService 把游戏 App 的流量接管成「黑洞」N 秒 → 游戏掉线；关闭隧道 → 游戏自动重连
// 不转发任何数据、不改游戏文件、不注入/不读内存。只在本地短暂丢包，效果等同 Windows 版防火墙刷线。
// 风险：断线可能掉线/损失；频繁重连是否被判异常由游戏官方解释；需用户授权系统 VPN 弹窗；只允许同时一个 VPN。
public class RelayVpnService extends VpnService {
    public static volatile boolean active = false;
    public static volatile int phase = 0;   // 0 空闲 / 1 断线中 / 2 等待重连
    public static volatile int round = 0;
    public static volatile int roundsTotal = 0;
    public static volatile String lastMsg = "";

    static final String CH = "yy_relay";
    static final int NOTI = 1002;

    private ParcelFileDescriptor tun;
    private Thread worker;
    private volatile boolean running;
    private volatile boolean stopRequested;

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && "stop".equals(intent.getAction())) {
            stopRequested = true;
            return START_NOT_STICKY;
        }
        final int blockSec = Math.max(1, Math.min(30, intent == null ? 4 : intent.getIntExtra("blockSec", 4)));
        final int gapSec = Math.max(1, Math.min(120, intent == null ? 12 : intent.getIntExtra("gapSec", 12)));
        final int rounds = intent == null ? 1 : Math.max(0, intent.getIntExtra("rounds", 1));
        final String pkg = intent == null ? "" : (intent.getStringExtra("pkg") == null ? "" : intent.getStringExtra("pkg"));
        startForegroundSafe();
        if (running) return START_STICKY;
        running = true;
        stopRequested = false;
        round = 0;
        roundsTotal = rounds;
        active = true;
        lastMsg = "";
        worker = new Thread(new Runnable() {
            public void run() { loop(blockSec, gapSec, rounds, pkg); }
        });
        worker.start();
        return START_STICKY;
    }

    private void loop(int blockSec, int gapSec, int rounds, String pkg) {
        try {
            while (!stopRequested && (rounds <= 0 || round < rounds)) {
                round++;
                phase = 1;
                updateNoti("断线换线：第 " + round + (rounds > 0 ? "/" + rounds : "") + " 轮，断线 " + blockSec + " 秒…");
                if (!startBlock(pkg)) {
                    lastMsg = "建立 VPN 失败（未授权、或被其它 VPN / 加速器占用）";
                    break;
                }
                for (int i = 0; i < blockSec * 10 && !stopRequested; i++) sleepMs(100);
                stopBlock();
                if (stopRequested) break;
                sleepMs(600);
                phase = 2;
                updateNoti("等待游戏重连（" + gapSec + " 秒）…");
                for (int i = 0; i < gapSec * 10 && !stopRequested; i++) sleepMs(100);
            }
            lastMsg = stopRequested ? "已停止断线换线" : ("已完成 " + round + " 轮断线换线");
        } catch (Exception e) {
            lastMsg = "异常：" + e.getMessage();
        }
        shutdown(lastMsg);
    }

    private void sleepMs(int ms) {
        try { Thread.sleep(ms); } catch (InterruptedException e) { }
    }

    private boolean startBlock(String pkg) {
        try {
            Builder b = new Builder();
            b.setSession("燕云断线换线");
            b.addAddress("10.111.0.2", 30);
            b.addRoute("0.0.0.0", 0);
            try { b.addDnsServer("223.5.5.5"); } catch (Exception e) { }
            b.setMtu(1500);
            if (pkg != null && pkg.length() > 0) {
                try { b.addAllowedApplication(pkg); } catch (Exception e) { /* 包名无效则退化为全部应用 */ }
            }
            ParcelFileDescriptor fd = b.establish();
            if (fd == null) return false;
            synchronized (this) { tun = fd; }
            // 后台把 tun 里的包读出来丢掉（黑洞，不转发）
            Thread drain = new Thread(new Runnable() {
                public void run() {
                    try {
                        final FileInputStream in = new FileInputStream(fd.getFileDescriptor());
                        byte[] buf = new byte[32767];
                        while (running && !stopRequested) {
                            int n = in.read(buf);
                            if (n < 0) break;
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
