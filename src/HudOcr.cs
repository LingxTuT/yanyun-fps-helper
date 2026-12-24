using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace LatencyReducer
{
    // ============================================================
    //  游戏内延迟识别（屏幕 OCR，只截屏幕、不读游戏内存、不注入）
    //  · 用户在游戏里框选左下角「xx ms」区域 → 保存矩形到 settings.hudRect
    //  · 每 2.5 秒：截该小区域 → 亮度二值化（白字黑底）→ 放大 4 倍 → 调用 Windows 自带 OCR（WinRT，经 PowerShell 脚本）
    //  · 解析 "xx ms" 数字 → 通过 hudms 消息发给界面
    // ============================================================
    public static class HudOcr
    {
        static volatile bool running;
        static Thread th;
        public static int LastMs = -1;
        public static string LastMsg = "";
        public static DateTime LastAt = DateTime.MinValue;

        public static void StartPoller()
        {
            if (running) return;
            running = true;
            th = new Thread(PollLoop);
            th.IsBackground = true;
            th.Start();
        }
        public static void StopPoller() { running = false; }

        static void PollLoop()
        {
            while (running)
            {
                try
                {
                    if (Settings.GetBool("hudOn", false))
                    {
                        Dictionary<string, object> r = ReadOnce();
                        Ui.Send("hudms", r);
                    }
                }
                catch { }
                for (int i = 0; i < 25 && running; i++) Thread.Sleep(100); // ≈2.5 秒
            }
        }

        public static bool TryGetRect(out int x, out int y, out int w, out int h)
        {
            x = 0; y = 0; w = 0; h = 0;
            try
            {
                string s = Convert.ToString(Settings.Get("hudRect", ""));
                string[] p = s.Split(',');
                if (p.Length != 4) return false;
                if (!int.TryParse(p[0], out x) || !int.TryParse(p[1], out y) || !int.TryParse(p[2], out w) || !int.TryParse(p[3], out h)) return false;
                return w >= 12 && h >= 8;
            }
            catch { return false; }
        }

        // 截屏并识别
        public static Dictionary<string, object> ReadOnce()
        {
            try
            {
                int x, y, w, h;
                if (!TryGetRect(out x, out y, out w, out h))
                {
                    LastMsg = "未标定区域";
                    return Util.Obj("ok", false, "ms", -1, "msg", "未标定区域（先点「框选区域」）");
                }
                Rectangle vs = SystemInformation.VirtualScreen;
                if (x < vs.Left || y < vs.Top || x + w > vs.Right || y + h > vs.Bottom)
                {
                    LastMsg = "区域超出屏幕（换分辨率后请重新框选）";
                    return Util.Obj("ok", false, "ms", -1, "msg", "区域超出屏幕（换分辨率后请重新框选）");
                }
                using (Bitmap shot = new Bitmap(w, h, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(shot))
                    {
                        g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                    }
                    return ReadFromBitmap(shot);
                }
            }
            catch (Exception ex)
            {
                LastMsg = "截屏失败：" + ex.Message;
                return Util.Obj("ok", false, "ms", -1, "msg", LastMsg);
            }
        }

        // 识别给定截图（供截屏后与测试用）
        public static Dictionary<string, object> ReadFromBitmap(Bitmap shot)
        {
            try
            {
                int w = shot.Width, h = shot.Height;
                // 用 LockBits 取像素
                BitmapData bd = shot.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                byte[] px = new byte[bd.Stride * h];
                Marshal.Copy(bd.Scan0, px, 0, px.Length);
                int stride = bd.Stride;
                shot.UnlockBits(bd);

                int[] thresholds = new int[] { 150, 135, 165, 120, 180 };
                string lastTxt = "";
                for (int ti = 0; ti < thresholds.Length; ti++)
                {
                    using (Bitmap bin = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                    {
                        BitmapData bd2 = bin.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                        byte[] outPx = new byte[bd2.Stride * h];
                        int st2 = bd2.Stride;
                        int thr = thresholds[ti];
                        for (int yy = 0; yy < h; yy++)
                        {
                            for (int xx = 0; xx < w; xx++)
                            {
                                int i = yy * stride + xx * 4;
                                double lum = 0.114 * px[i] + 0.587 * px[i + 1] + 0.299 * px[i + 2]; // BGRA
                                byte v = (lum >= thr) ? (byte)255 : (byte)0;
                                int o = yy * st2 + xx * 3;
                                outPx[o] = v; outPx[o + 1] = v; outPx[o + 2] = v;
                            }
                        }
                        Marshal.Copy(outPx, 0, bd2.Scan0, outPx.Length);
                        bin.UnlockBits(bd2);
                        // 放大 4 倍（双三次）—— Windows OCR 对小字识别率低
                        using (Bitmap big = new Bitmap(w * 4, h * 4, PixelFormat.Format24bppRgb))
                        {
                            using (Graphics g = Graphics.FromImage(big))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                g.DrawImage(bin, 0, 0, w * 4, h * 4);
                            }
                            string png = Path.Combine(AppPaths.DataDir, "ocr_tmp.png");
                            big.Save(png, ImageFormat.Png);
                            string txt = RunOcr(png);
                            lastTxt = txt ?? "";
                            int ms;
                            if (TryParseMs(lastTxt, out ms))
                            {
                                LastMs = ms; LastAt = DateTime.Now; LastMsg = "";
                                return Util.Obj("ok", true, "ms", ms, "raw", lastTxt, "at", DateTime.Now.ToString("HH:mm:ss"));
                            }
                            if (lastTxt == "NO_ENGINE")
                            {
                                LastMsg = "本机缺少 Windows OCR 语言包（设置→时间和语言→语言→中文/英文 的“光学字符识别”组件）";
                                return Util.Obj("ok", false, "ms", -1, "msg", LastMsg);
                            }
                        }
                    }
                }
                LastMsg = "未读到有效数字";
                return Util.Obj("ok", false, "ms", -1, "msg", "没读到有效数字（确认游戏 HUD 正显示 xx ms、框选区域正确）", "raw", lastTxt);
            }
            catch (Exception ex)
            {
                LastMsg = "识别出错：" + ex.Message;
                return Util.Obj("ok", false, "ms", -1, "msg", LastMsg);
            }
        }

        public static bool TryParseMs(string txt, out int ms)
        {
            ms = -1;
            if (string.IsNullOrEmpty(txt)) return false;
            string low = txt.ToLowerInvariant().Replace(" ", "");
            Match m = Regex.Match(low, @"(\d{1,3})\s*m");
            int v;
            if (m.Success && int.TryParse(m.Groups[1].Value, out v) && v >= 1 && v <= 600) { ms = v; return true; }
            // 回退：区域里只要有个 2~3 位数字也接受（框得很紧时可能没识别出 m）
            m = Regex.Match(low, @"(?<!\d)(\d{2,3})(?!\d)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out v) && v >= 5 && v <= 600) { ms = v; return true; }
            return false;
        }

        // ---------------- Windows OCR（WinRT，经 PowerShell 脚本） ----------------
        const string OcrScript = @"
param([string]$path)
$ErrorActionPreference='SilentlyContinue'
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
  $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType=WindowsRuntime]
  $null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType=WindowsRuntime]
  $m = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
  function Await($op, $type) { $t = $m.MakeGenericMethod($type).Invoke($null, @($op)); $t.Wait(6000) | Out-Null; if($t.IsCompleted){ $t.Result } else { $null } }
  $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
  if($null -eq $eng){ Write-Output 'NO_ENGINE'; exit 0 }
  $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($path)) ([Windows.Storage.StorageFile])
  $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
  $dec = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
  $bmp = Await ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
  $res = Await ($eng.RecognizeAsync($bmp)) ([Windows.Media.Ocr.OcrResult])
  Write-Output ('TXT:' + $res.Text)
} catch { Write-Output ('ERR:' + $_.Exception.Message) }
";

        static string RunOcr(string pngPath)
        {
            try
            {
                string script = Path.Combine(AppPaths.DataDir, "ocr.ps1");
                if (!File.Exists(script) || new FileInfo(script).Length < 100)
                {
                    File.WriteAllText(script, OcrScript, new UTF8Encoding(true));
                }
                string o = Util.RunHidden("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" \"" + pngPath + "\"", 9000);
                if (o == null) return "";
                if (o.IndexOf("NO_ENGINE") >= 0) return "NO_ENGINE";
                int i = o.IndexOf("TXT:");
                if (i >= 0) return o.Substring(i + 4).Trim();
                return "";
            }
            catch { return ""; }
        }
    }

    // ============================================================
    //  全屏框选浮层：WS_EX_NOACTIVATE（不抢焦点 → 游戏保持前台，HUD 不消失）
    //  左键拖拽框选；右键或 Esc 取消
    // ============================================================
    public class RectPicker : Form
    {
        public Rectangle Selected = Rectangle.Empty;
        bool dragging;
        Point p0;

        public RectPicker()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = Screen.PrimaryScreen.Bounds;
            TopMost = true;
            Opacity = 0.45;
            BackColor = Color.Black;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            string tip = "用鼠标左键拖拽框选左下角「xx ms」那一块（只框数字+ms 更好认）· 右键或 Esc 取消";
            using (Font f = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold))
            {
                SizeF sz = e.Graphics.MeasureString(tip, f);
                e.Graphics.FillRectangle(Brushes.Black, 0, 0, sz.Width + 36, sz.Height + 18);
                e.Graphics.DrawString(tip, f, Brushes.White, 16, 8);
            }
            if (!Selected.IsEmpty)
            {
                using (Pen pen = new Pen(Color.FromArgb(61, 220, 151), 2))
                {
                    e.Graphics.DrawRectangle(pen, Selected);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                p0 = e.Location;
                Selected = Rectangle.Empty;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Selected = new Rectangle(Math.Min(p0.X, e.X), Math.Min(p0.Y, e.Y), Math.Abs(e.X - p0.X), Math.Abs(e.Y - p0.Y));
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging && e.Button == MouseButtons.Left)
            {
                dragging = false;
                if (Selected.Width >= 16 && Selected.Height >= 10)
                {
                    DialogResult = DialogResult.OK;
                    Close();
                }
                else
                {
                    Selected = Rectangle.Empty;
                    Invalidate();
                }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }
    }
}
