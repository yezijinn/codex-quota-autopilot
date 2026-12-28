using System;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodexQuotaAutopilot
{
    internal static class SoundHelper
    {
        private static byte[] chimeBytes;
        private static readonly object Lock = new object();
        private static SoundPlayer activePlayer;

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern int mciSendString(string command, StringBuilder returnValue, int returnLength, IntPtr hwnd);

        public static void Play(string file)
        {
            try
            {
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    PlayDefault();
                    return;
                }
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".wav")
                {
                    SoundPlayer sp = new SoundPlayer(file);
                    activePlayer = sp;
                    sp.Play();
                }
                else
                {
                    PlayMci(file);
                }
            }
            catch
            {
                try { PlayDefault(); } catch { }
            }
        }

        public static void PlayDefault()
        {
            try
            {
                byte[] bytes;
                lock (Lock)
                {
                    if (chimeBytes == null) chimeBytes = BuildChime();
                    bytes = chimeBytes;
                }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        using (MemoryStream ms = new MemoryStream(bytes))
                        using (SoundPlayer sp = new SoundPlayer(ms))
                        {
                            sp.PlaySync();
                        }
                    }
                    catch
                    {
                    }
                });
            }
            catch
            {
            }
        }

        private static void PlayMci(string file)
        {
            string alias = "ccq" + Guid.NewGuid().ToString("N").Substring(0, 8);
            int err = mciSendString("open \"" + file + "\" type mpegvideo alias " + alias, null, 0, IntPtr.Zero);
            if (err != 0) err = mciSendString("open \"" + file + "\" alias " + alias, null, 0, IntPtr.Zero);
            if (err != 0)
            {
                PlayDefault();
                return;
            }
            mciSendString("play " + alias, null, 0, IntPtr.Zero);
            Thread t = new Thread(delegate()
            {
                try
                {
                    DateTime deadline = DateTime.Now.AddSeconds(60);
                    while (DateTime.Now < deadline)
                    {
                        Thread.Sleep(300);
                        StringBuilder sb = new StringBuilder(64);
                        if (mciSendString("status " + alias + " mode", sb, sb.Capacity, IntPtr.Zero) != 0) break;
                        if (sb.ToString().Trim() != "playing") break;
                    }
                    mciSendString("close " + alias, null, 0, IntPtr.Zero);
                }
                catch
                {
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static byte[] BuildChime()
        {
            int rate = 44100;
            double[] freqs = new double[] { 880.0, 1108.73, 1318.51 };
            double noteStep = 0.16;
            double noteLen = 0.55;
            double total = (freqs.Length - 1) * noteStep + noteLen;
            int samples = (int)(rate * total);
            short[] data = new short[samples];
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / rate;
                double v = 0;
                for (int n = 0; n < freqs.Length; n++)
                {
                    double local = t - n * noteStep;
                    if (local < 0 || local > noteLen) continue;
                    double env = local < 0.015 ? (local / 0.015) : Math.Exp(-(local - 0.015) * 6.5);
                    double fadeOut = local > noteLen - 0.05 ? Math.Max(0, (noteLen - local) / 0.05) : 1.0;
                    v += Math.Sin(2 * Math.PI * freqs[n] * local) * env * fadeOut * 0.30;
                    v += Math.Sin(2 * Math.PI * freqs[n] * 2 * local) * env * fadeOut * 0.05;
                }
                if (v > 1.0) v = 1.0;
                if (v < -1.0) v = -1.0;
                data[i] = (short)(v * 32767);
            }
            MemoryStream ms = new MemoryStream();
            BinaryWriter bw = new BinaryWriter(ms);
            int dataBytes = samples * 2;
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1);
            bw.Write((short)1);
            bw.Write(rate);
            bw.Write(rate * 2);
            bw.Write((short)2);
            bw.Write((short)16);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            for (int i = 0; i < samples; i++) bw.Write(data[i]);
            bw.Flush();
            return ms.ToArray();
        }
    }
}
