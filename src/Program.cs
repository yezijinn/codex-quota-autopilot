using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexQuotaAutopilot
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static void Dump(string path)
        {
            CodexAccountStore store = new CodexAccountStore();
            ReadResult res = CodexQuotaClient.FetchAll(store, false);
            UsageStats stats = CodexSessionStats.ReadToday();
            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrEmpty(res.Warning)) sb.AppendLine("WARNING|" + res.Warning);
            if (!string.IsNullOrEmpty(res.Error)) sb.AppendLine("ERROR|" + res.Error);
            foreach (AccountData a in res.Accounts)
            {
                sb.Append(a.Email).Append('|').Append(a.Plan ?? "").Append('|');
                sb.Append("current=").Append(a.IsCurrent ? "1" : "0").Append('|');
                sb.Append("needsReauth=").Append(a.NeedsReauth ? "1" : "0").Append('|');
                sb.Append("5h used=").Append(a.FiveHour.Used.ToString("0.#", CultureInfo.InvariantCulture))
                  .Append(" rem=").Append(a.FiveHour.Remaining.ToString("0.#", CultureInfo.InvariantCulture))
                  .Append(" exhausted=").Append(a.FiveHour.Exhausted ? "1" : "0")
                  .Append(" reset=").Append(a.FiveHour.ResetAt.HasValue ? a.FiveHour.ResetAt.Value.ToString("yyyy-MM-dd HH:mm") : "-")
                  .Append('|');
                sb.Append("7d used=").Append(a.Weekly.Used.ToString("0.#", CultureInfo.InvariantCulture))
                  .Append(" rem=").Append(a.Weekly.Remaining.ToString("0.#", CultureInfo.InvariantCulture))
                  .Append(" reset=").Append(a.Weekly.ResetAt.HasValue ? a.Weekly.ResetAt.Value.ToString("yyyy-MM-dd HH:mm") : "-");
                if (!string.IsNullOrEmpty(a.Error)) sb.Append("|err=").Append(a.Error);
                sb.AppendLine();
            }
            sb.Append("TODAY|ok=").Append(stats.Ok ? "1" : "0")
              .Append("|requests=").Append(stats.Requests)
              .Append("|tokens=").Append(stats.RealTokens)
              .Append("|cacheHit=").Append((stats.CacheHitRate * 100).ToString("0.0", CultureInfo.InvariantCulture)).Append("%")
              .Append("|costUsd=").Append(stats.CostUsd.ToString("0.00", CultureInfo.InvariantCulture))
              .Append("|costCny=").Append(Math.Round(stats.CostCny, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(stats.Error)) sb.Append("|err=").Append(stats.Error);
            sb.AppendLine();
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        private static void ProbeOcr(string path)
        {
            string report = AutoContinueEngine.RunProbeReport();
            File.WriteAllText(path, report, new UTF8Encoding(false));
        }

        private static void SwitchRestart(string idOrEmail, string logPath)
        {
            try
            {
                // 严格安全顺序：先停 Codex -> 再同步刚退出账号令牌 -> 再写入目标 auth.json -> 再重启
                bool wasRunning;
                string err = DesktopCodex.Stop(out wasRunning);
                if (err == null)
                {
                    CodexAccountStore store = new CodexAccountStore();
                    store.SyncFromLiveAuth();
                    err = store.ActivateAccount(idOrEmail, !CodexAccountStore.IsCcSwitchRunning());
                    if (err == null)
                    {
                        Thread.Sleep(2000);
                        err = DesktopCodex.StartWithRetry();
                    }
                }
                File.WriteAllText(logPath, err == null ? "OK" : "ERR:" + err, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                File.WriteAllText(logPath, "ERR:" + ex.Message, new UTF8Encoding(false));
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }

            if (args.Length >= 2 && args[0] == "--dump")
            {
                Dump(args[1]);
                return;
            }
            if (args.Length >= 2 && args[0] == "--probe-ocr")
            {
                ProbeOcr(args[1]);
                return;
            }
            if (args.Length >= 3 && args[0] == "--switch-restart")
            {
                SwitchRestart(args[1], args[2]);
                return;
            }
            if (args.Length >= 1 && args[0] == "--test-sound")
            {
                SoundHelper.PlayDefault();
                Thread.Sleep(2500);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new QuotaForm());
        }
    }
}
