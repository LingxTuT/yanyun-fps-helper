package com.yanyun.fpshelper;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.view.Window;
import android.webkit.JavascriptInterface;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Toast;

public class MainActivity extends Activity {
    WebView web;
    static final int REQ_LOC = 11;

    @SuppressLint("SetJavaScriptEnabled")
    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        try {
            Window w = getWindow();
            w.setStatusBarColor(0xFF0A0E13);
            w.setNavigationBarColor(0xFF0A0E13);
        } catch (Exception e) { }
        web = new WebView(this);
        web.setBackgroundColor(0xFF0A0E13);
        WebSettings s = web.getSettings();
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setAllowFileAccess(true);
        s.setCacheMode(WebSettings.LOAD_NO_CACHE);
        web.setWebViewClient(new WebViewClient());
        web.addJavascriptInterface(new Bridge(), "Android");
        setContentView(web);
        web.loadUrl("file:///android_asset/index.html");
    }

    void post(final String cb, final String json) {
        final String js = "window.__native && window.__native('" + cb + "'," + json + ")";
        runOnUiThread(new Runnable() {
            public void run() {
                try { web.evaluateJavascript(js, null); } catch (Exception e) { }
            }
        });
    }

    void toast(String m) {
        try { Toast.makeText(this, m, Toast.LENGTH_SHORT).show(); } catch (Exception e) { }
    }

    @Override
    public void onRequestPermissionsResult(int req, String[] perms, int[] results) {
        super.onRequestPermissionsResult(req, perms, results);
        post("perm", new Bridge().permState());
    }

    class Bridge {
        @JavascriptInterface
        public String deviceInfo() {
            return NetTools.deviceInfo(MainActivity.this).toString();
        }

        @JavascriptInterface
        public String netInfo() {
            return NetTools.netInfo(MainActivity.this).toString();
        }

        @JavascriptInterface
        public String permState() {
            boolean loc = false;
            try { loc = checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED; } catch (Exception e) { }
            boolean overlay = true;
            try { overlay = Build.VERSION.SDK_INT < 23 || Settings.canDrawOverlays(MainActivity.this); } catch (Exception e) { }
            return "{\"location\":" + (loc ? "true" : "false") + ",\"overlay\":" + (overlay ? "true" : "false") + "}";
        }

        @JavascriptInterface
        public void requestLocation() {
            runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        requestPermissions(new String[] { Manifest.permission.ACCESS_FINE_LOCATION }, REQ_LOC);
                    } catch (Exception e) { }
                }
            });
        }

        @JavascriptInterface
        public void tcping(final String host, final int port, final int count, final int timeoutMs, final String cb) {
            new Thread(new Runnable() {
                public void run() {
                    String r = NetTools.tcping(host, port, count, timeoutMs).toString();
                    post(cb, r);
                }
            }).start();
        }

        @JavascriptInterface
        public void dnsBench(final String domain, final int tries, final String cb) {
            new Thread(new Runnable() {
                public void run() {
                    String r = NetTools.dnsBench(domain, tries).toString();
                    post(cb, r);
                }
            }).start();
        }

        @JavascriptInterface
        public void publicIp(final String cb) {
            new Thread(new Runnable() {
                public void run() {
                    String r = NetTools.publicIp().toString();
                    post(cb, r);
                }
            }).start();
        }

        @JavascriptInterface
        public void exportReport(final String text, final String cb) {
            runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        Intent send = new Intent(Intent.ACTION_SEND);
                        send.setType("text/plain");
                        send.putExtra(Intent.EXTRA_SUBJECT, "燕云帧率延迟小助手 · 诊断报告");
                        send.putExtra(Intent.EXTRA_TEXT, text);
                        startActivity(Intent.createChooser(send, "分享 / 保存诊断报告"));
                        post(cb, "{\"ok\":true}");
                    } catch (Exception e) {
                        post(cb, "{\"ok\":false}");
                    }
                }
            });
        }

        @JavascriptInterface
        public void openSettings(final String which) {
            runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        String act = Settings.ACTION_SETTINGS;
                        if ("wifi".equals(which)) act = Settings.ACTION_WIFI_SETTINGS;
                        else if ("display".equals(which)) act = Settings.ACTION_DISPLAY_SETTINGS;
                        else if ("dev".equals(which)) act = Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS;
                        else if ("battery".equals(which)) act = Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS;
                        else if ("network".equals(which)) act = Settings.ACTION_WIRELESS_SETTINGS;
                        Intent i;
                        if ("app".equals(which)) {
                            i = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:" + getPackageName()));
                        } else {
                            i = new Intent(act);
                        }
                        startActivity(i);
                    } catch (Exception e) {
                        try { startActivity(new Intent(Settings.ACTION_SETTINGS)); } catch (Exception ig) { }
                    }
                }
            });
        }

        @JavascriptInterface
        public void startOverlay(final String host, final int port) {
            runOnUiThread(new Runnable() {
                public void run() {
                    try {
                        if (Build.VERSION.SDK_INT >= 23 && !Settings.canDrawOverlays(MainActivity.this)) {
                            toast("请先打开「显示在其他应用上层」开关，再回来开启悬浮窗");
                            startActivity(new Intent(Settings.ACTION_MANAGE_OVERLAY_PERMISSION, Uri.parse("package:" + getPackageName())));
                            return;
                        }
                        Intent i = new Intent(MainActivity.this, OverlayService.class);
                        i.putExtra("host", host);
                        i.putExtra("port", port);
                        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i); else startService(i);
                        toast("悬浮窗已开启：显示实时延迟，点一下悬浮文字可关闭");
                    } catch (Exception e) {
                        toast("开启悬浮窗失败：" + e.getMessage());
                    }
                }
            });
        }

        @JavascriptInterface
        public void stopOverlay() {
            try { stopService(new Intent(MainActivity.this, OverlayService.class)); } catch (Exception e) { }
        }
    }
}
