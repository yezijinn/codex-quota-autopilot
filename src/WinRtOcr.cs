using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Foundation;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace CodexQuotaAutopilot
{
    internal sealed class OcrLineItem
    {
        public string Text;
        public string Compact;
        public double X1, Y1, X2, Y2;
        public int WinW, WinH;

        public double CX { get { return (X1 + X2) / 2.0; } }
        public double CY { get { return (Y1 + Y2) / 2.0; } }

        public OcrLineItem(string text, double x1, double y1, double x2, double y2, int winW, int winH)
        {
            Text = text ?? "";
            Compact = Regex.Replace(Text, @"\s+", "");
            X1 = x1;
            Y1 = y1;
            X2 = x2;
            Y2 = y2;
            WinW = winW;
            WinH = winH;
        }
    }

    internal static class WinRtOcr
    {
        private static readonly object EngineLock = new object();
        private static OcrEngine cachedEngine;
        private static bool engineInitTried;
        private static string engineLang = "";

        private const uint PW_RENDERFULLCONTENT = 2;

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        public static string EngineLanguage
        {
            get
            {
                EnsureEngine();
                return engineLang;
            }
        }

        private static T WaitAsync<T>(IAsyncOperation<T> op, int timeoutMs)
        {
            using (ManualResetEvent mre = new ManualResetEvent(false))
            {
                op.Completed = delegate(IAsyncOperation<T> info, AsyncStatus status)
                {
                    try { mre.Set(); } catch { }
                };
                if (op.Status == AsyncStatus.Started)
                {
                    mre.WaitOne(timeoutMs);
                }
                if (op.Status == AsyncStatus.Completed)
                {
                    return op.GetResults();
                }
                if (op.Status == AsyncStatus.Error)
                {
                    throw new InvalidOperationException("WinRT OCR async operation failed: " + op.ErrorCode);
                }
                op.Cancel();
                throw new TimeoutException("WinRT OCR async operation timed out.");
            }
        }

        private static OcrEngine EnsureEngine()
        {
            lock (EngineLock)
            {
                if (engineInitTried) return cachedEngine;
                engineInitTried = true;
                try
                {
                    Language zh = new Language("zh-Hans-CN");
                    if (OcrEngine.IsLanguageSupported(zh))
                    {
                        cachedEngine = OcrEngine.TryCreateFromLanguage(zh);
                        if (cachedEngine != null)
                        {
                            engineLang = cachedEngine.RecognizerLanguage.LanguageTag;
                            return cachedEngine;
                        }
                    }
                }
                catch
                {
                }
                try
                {
                    cachedEngine = OcrEngine.TryCreateFromUserProfileLanguages();
                    if (cachedEngine != null) engineLang = cachedEngine.RecognizerLanguage.LanguageTag;
                }
                catch
                {
                }
                return cachedEngine;
            }
        }

        public static Bitmap CaptureWindowBitmap(IntPtr hwnd, Rectangle rect)
        {
            int w = rect.Width;
            int h = rect.Height;
            if (w <= 0 || h <= 0) return null;

            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            try
            {
                bool ok = false;
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }
                if (ok) return bmp;
            }
            catch
            {
            }

            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new System.Drawing.Size(w, h), CopyPixelOperation.SourceCopy);
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                return null;
            }
        }

        public static List<OcrLineItem> RecognizeBitmap(Bitmap bmp, int winW, int winH)
        {
            List<OcrLineItem> result = new List<OcrLineItem>();
            if (bmp == null) return result;
            OcrEngine engine = EnsureEngine();
            if (engine == null) return result;

            try
            {
                // 将窗口画面放大 2 倍后送入 WinRT OCR，可显著提升两字短词与小字号汉字识别率，返回坐标按 scale 还原
                double scale = (bmp.Width <= 2000 && bmp.Height <= 1400) ? 2.0 : 1.0;
                Bitmap ocrBmp = bmp;
                bool disposeScaled = false;
                if (scale > 1.01)
                {
                    int sw = (int)Math.Round(bmp.Width * scale);
                    int sh = (int)Math.Round(bmp.Height * scale);
                    Bitmap scaled = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(scaled))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.DrawImage(bmp, 0, 0, sw, sh);
                    }
                    ocrBmp = scaled;
                    disposeScaled = true;
                }

                try
                {
                    byte[] bytes;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        ocrBmp.Save(ms, ImageFormat.Bmp);
                        bytes = ms.ToArray();
                    }

                    using (InMemoryRandomAccessStream ras = new InMemoryRandomAccessStream())
                    {
                        using (DataWriter writer = new DataWriter(ras.GetOutputStreamAt(0)))
                        {
                            writer.WriteBytes(bytes);
                            WaitAsync<uint>(writer.StoreAsync(), 10000);
                            WaitAsync<bool>(writer.FlushAsync(), 10000);
                        }
                        ras.Seek(0);

                        BitmapDecoder decoder = WaitAsync<BitmapDecoder>(BitmapDecoder.CreateAsync(ras), 10000);
                        using (SoftwareBitmap soft = WaitAsync<SoftwareBitmap>(decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied), 10000))
                        {
                            OcrResult ocr = WaitAsync<OcrResult>(engine.RecognizeAsync(soft), 15000);
                            if (ocr == null || ocr.Lines == null) return result;
                            foreach (OcrLine line in ocr.Lines)
                            {
                                string text = (line.Text ?? "").Trim();
                                if (text.Length == 0) continue;
                                double x1 = double.MaxValue, y1 = double.MaxValue, x2 = double.MinValue, y2 = double.MinValue;
                                bool hasBox = false;
                                if (line.Words != null && line.Words.Count > 0)
                                {
                                    foreach (OcrWord word in line.Words)
                                    {
                                        Windows.Foundation.Rect r = word.BoundingRect;
                                        if (r.Width <= 0 && r.Height <= 0) continue;
                                        hasBox = true;
                                        if (r.X < x1) x1 = r.X;
                                        if (r.Y < y1) y1 = r.Y;
                                        if (r.X + r.Width > x2) x2 = r.X + r.Width;
                                        if (r.Y + r.Height > y2) y2 = r.Y + r.Height;
                                    }
                                }
                                if (!hasBox) continue;
                                result.Add(new OcrLineItem(text, x1 / scale, y1 / scale, x2 / scale, y2 / scale, winW > 0 ? winW : bmp.Width, winH > 0 ? winH : bmp.Height));
                            }
                        }
                    }
                }
                finally
                {
                    if (disposeScaled) ocrBmp.Dispose();
                }
            }
            catch
            {
            }
            return result;
        }

        public static Bitmap BuildSelfTestBitmap()
        {
            Bitmap bmp = new Bitmap(900, 620, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (Font f = new Font("Microsoft YaHei UI", 18f, FontStyle.Regular))
            using (SolidBrush fg = new SolidBrush(Color.FromArgb(240, 240, 240)))
            using (SolidBrush accent = new SolidBrush(Color.FromArgb(255, 160, 120)))
            {
                g.Clear(Color.FromArgb(28, 30, 36));
                g.DrawString("最近", f, fg, 30, 60);
                g.DrawString("示例对话项目", f, fg, 30, 110);
                g.DrawString("正在思考", f, fg, 300, 180);
                g.DrawString("你的使用额度已用完，将于 14:59 重置", f, accent, 200, 440);
                g.DrawString("帮我批准", f, fg, 40, 540);
                g.DrawString("完全访问", f, fg, 190, 540);
                g.DrawString("确认", f, fg, 340, 540);
            }
            return bmp;
        }
    }
}
