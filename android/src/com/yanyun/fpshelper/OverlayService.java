package com.yanyun.fpshelper;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.graphics.PixelFormat;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.os.IBinder;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.WindowManager;
import android.widget.TextView;

import org.json.JSONObject;

// 悬浮窗：在游戏/任何界面上显示到目标 IP:端口的实时 TCP 延迟；点一下悬浮文字关闭
public class OverlayService extends Service {
    private WindowManager wm;
    private TextView tv;
    private final Handler mainH = new Handler(Looper.getMainLooper());
    private volatile boolean running;
    private String host = "223.5.5.5";
    private int port = 443;
    private WindowManager.LayoutParams lp;
    private float downX, downY;
    private int startX, startY;
    private boolean moved;
    private long downTime;

    @Override
    public IBinder onBind(Intent i) { return null; }

    @Override
    public void onCreate() {
        super.onCreate();
        try { startForegroundSafe(); } catch (Exception e) { }
    }

    private void startForegroundSafe() {
        try {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            Notification.Builder b;
            if (Build.VERSION.SDK_INT >= 26) {
                NotificationChannel ch = new NotificationChannel("yy_overlay", "延迟悬浮窗", NotificationManager.IMPORTANCE_LOW);
                nm.createNotificationChannel(ch);
                b = new Notification.Builder(this, "yy_overlay");
            } else {
                b = new Notification.Builder(this);
            }
            Intent open = new Intent(this, MainActivity.class);
            PendingIntent pi = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE);
            b.setContentTitle("燕云帧率延迟小助手").setContentText("延迟悬浮窗运行中（点悬浮文字可关闭）").setSmallIcon(R.mipmap.ic_launcher).setContentIntent(pi);
            startForeground(1001, b.build());
        } catch (Exception e) { }
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null) {
            String h = intent.getStringExtra("host");
            if (h != null && h.trim().length() > 0) host = h.trim();
            int p = intent.getIntExtra("port", 443);
            if (p > 0 && p < 65536) port = p;
        }
        if (tv == null) addOverlay();
        if (!running) { running = true; startLoop(); }
        return START_STICKY;
    }

    private void addOverlay() {
        try {
            wm = (WindowManager) getSystemService(WINDOW_SERVICE);
            tv = new TextView(this);
            tv.setText("延迟 --");
            tv.setTextColor(0xFF6EE8B5);
            tv.setTextSize(14);
            tv.setPadding(18, 8, 18, 8);
            tv.setBackgroundColor(0xCC0A0E13);
            tv.setShadowLayer(2, 0, 1, 0xFF000000);
            int type = Build.VERSION.SDK_INT >= 26 ? WindowManager.LayoutParams.TYPE_APPLICATION_OVERLAY : WindowManager.LayoutParams.TYPE_PHONE;
            lp = new WindowManager.LayoutParams(
                    WindowManager.LayoutParams.WRAP_CONTENT, WindowManager.LayoutParams.WRAP_CONTENT, type,
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE | WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL,
                    PixelFormat.TRANSLUCENT);
            lp.gravity = Gravity.TOP | Gravity.END;
            lp.x = 16;
            lp.y = 160;
            tv.setOnTouchListener(new View.OnTouchListener() {
                public boolean onTouch(View v, MotionEvent e) {
                    switch (e.getAction()) {
                        case MotionEvent.ACTION_DOWN:
                            downX = e.getRawX(); downY = e.getRawY(); startX = lp.x; startY = lp.y; moved = false; downTime = System.currentTimeMillis();
                            return true;
                        case MotionEvent.ACTION_MOVE:
                            float dx = e.getRawX() - downX, dy = e.getRawY() - downY;
                            if (Math.abs(dx) > 8 || Math.abs(dy) > 8) moved = true;
                            if (moved) {
                                lp.x = startX - (int) dx;
                                lp.y = startY + (int) dy;
                                try { wm.updateViewLayout(tv, lp); } catch (Exception ig) { }
                            }
                            return true;
                        case MotionEvent.ACTION_UP:
                            if (!moved && System.currentTimeMillis() - downTime < 600) stopSelf();
                            return true;
                    }
                    return false;
                }
            });
            wm.addView(tv, lp);
        } catch (Exception e) {
            try { stopSelf(); } catch (Exception ig) { }
        }
    }

    private void startLoop() {
        Thread th = new Thread(new Runnable() {
            public void run() {
                while (running) {
                    try {
                        JSONObject r = NetTools.tcping(host, port, 3, 900);
                        final String txt;
                        if (r.optBoolean("ok", false)) {
                            txt = "延迟 " + r.optDouble("avg", 0) + " ms";
                        } else {
                            txt = "延迟 超时";
                        }
                        final int color = !r.optBoolean("ok", false) ? 0xFFFF8A8A : (r.optDouble("avg", 0) > 80 ? 0xFFFFC778 : 0xFF6EE8B5);
                        mainH.post(new Runnable() {
                            public void run() {
                                try { if (tv != null) { tv.setText(txt); tv.setTextColor(color); } } catch (Exception ig) { }
                            }
                        });
                    } catch (Exception e) { }
                    try { Thread.sleep(3000); } catch (InterruptedException e) { }
                }
            }
        });
        th.setDaemon(true);
        th.start();
    }

    @Override
    public void onDestroy() {
        running = false;
        try { if (wm != null && tv != null) wm.removeView(tv); } catch (Exception e) { }
        try { if (wm != null && tv != null) wm.removeViewImmediate(tv); } catch (Exception e) { }
        tv = null; wm = null;
        super.onDestroy();
    }
}
