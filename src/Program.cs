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

        private static string MakeFakeJwt(string email, string ws, string plan)
        {
            string header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string payloadJson = "{\"email\":\"" + email + "\",\"exp\":4102444800,\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"" + ws + "\",\"chatgpt_plan_type\":\"" + plan + "\"}}";
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return header + "." + payload + ".sig";
        }

        private static string HttpGetRaw(int port, string path)
        {
            using (System.Net.Sockets.TcpClient tc = new System.Net.Sockets.TcpClient("127.0.0.1", port))
            {
                tc.ReceiveTimeout = 5000;
                tc.SendTimeout = 5000;
                System.Net.Sockets.NetworkStream ns = tc.GetStream();
                byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nConnection: close\r\n\r\n");
                ns.Write(req, 0, req.Length);
                using (StreamReader sr = new StreamReader(ns, Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
        }

        private static void RunAccountOpsSelfTest(string outPath)
        {
            StringBuilder sb = new StringBuilder();
            int failed = 0;
            string tempDir = Path.Combine(Path.GetTempPath(), "cqa_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                // 1. TcpListener 1455 回调实测（错 state 返回 400 + 正确 /auth/callback 无尾斜杠返回 200 + 端口释放）
                string state = "st_" + Guid.NewGuid().ToString("N");
                string gotCode = null, gotErr = null;
                bool cbOk = false;
                string respBad = "", respGood = "";
                ManualResetEvent listening = new ManualResetEvent(false);
                ManualResetEvent cancel = new ManualResetEvent(false);
                Thread server = new Thread(delegate()
                {
                    cbOk = CodexOAuthClient.ReceiveLoopbackCallback(1455, state, delegate { listening.Set(); }, cancel, 10, out gotCode, out gotErr);
                });
                server.IsBackground = true;
                server.Start();
                if (!listening.WaitOne(3000)) throw new Exception("TcpListener did not start listening on 1455");
                respBad = HttpGetRaw(1455, "/auth/callback?code=wrong&state=bad_state");
                respGood = HttpGetRaw(1455, "/auth/callback?code=ok_123&state=" + state);
                server.Join(3000);
                // 验证端口释放可立刻重绑
                System.Net.Sockets.TcpListener rebind = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 1455);
                rebind.Start();
                rebind.Stop();
                bool t1 = cbOk && gotCode == "ok_123" && respBad.Contains("400") && respGood.Contains("200");
                sb.AppendLine((t1 ? "PASS" : "FAIL") + "|1_LoopbackCallback1455|cbOk=" + cbOk + "|code=" + gotCode + "|err=" + gotErr);
                if (!t1) failed++;

                // 沙箱 store
                string storeFile = Path.Combine(tempDir, "accounts.dat");
                string authFile = Path.Combine(tempDir, "auth.json");
                CodexAccountStore store = new CodexAccountStore(storeFile, authFile);

                // 2. 浏览器添加账号 & 重复 Upsert 保持 AccountId 不变
                StoredAccount a1 = new StoredAccount
                {
                    AccountId = "id_biz_01",
                    Email = "user@example.com",
                    ChatGptAccountId = "ws_biz",
                    AccessToken = MakeFakeJwt("user@example.com", "ws_biz", "business"),
                    RefreshToken = "rt_1",
                    IdToken = MakeFakeJwt("user@example.com", "ws_biz", "business"),
                    Plan = "Business"
                };
                string idFirst = store.AddOrUpdateAccount(a1);
                StoredAccount a1Dup = new StoredAccount
                {
                    AccountId = "new_guid_should_not_override",
                    Email = "user@example.com",
                    ChatGptAccountId = "ws_biz",
                    AccessToken = MakeFakeJwt("user@example.com", "ws_biz", "business"),
                    RefreshToken = "rt_2",
                    IdToken = MakeFakeJwt("user@example.com", "ws_biz", "business"),
                    Plan = "Business"
                };
                string idSecond = store.AddOrUpdateAccount(a1Dup);
                bool t2 = idFirst == "id_biz_01" && idSecond == "id_biz_01" && store.Snapshot().Count == 1 && store.FindById("id_biz_01").RefreshToken == "rt_2";
                sb.AppendLine((t2 ? "PASS" : "FAIL") + "|2_AddOrUpdatePreservesAccountId|id1=" + idFirst + "|id2=" + idSecond);
                if (!t2) failed++;

                // 3. 重新登录选中 ReplaceAccountTokens（拒绝错邮箱/错 WS + 正确原位清除 NeedsReauth）
                store.MarkNeedsReauth("id_biz_01", "expired");
                string errWrongEmail = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "other@example.com", ChatGptAccountId = "ws_biz", RefreshToken = "rt_x", AccessToken = "ac_x" });
                string errWrongWs = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "user@example.com", ChatGptAccountId = "ws_other", RefreshToken = "rt_x", AccessToken = "ac_x" });
                string errOk = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "user@example.com", ChatGptAccountId = "ws_biz", RefreshToken = "rt_relogin", AccessToken = MakeFakeJwt("user@example.com", "ws_biz", "business"), IdToken = MakeFakeJwt("user@example.com", "ws_biz", "business"), Plan = "Business" });
                StoredAccount afterRelogin = store.FindById("id_biz_01");
                bool t3 = errWrongEmail != null && errWrongWs != null && errOk == null && !afterRelogin.NeedsReauth && afterRelogin.RefreshToken == "rt_relogin";
                sb.AppendLine((t3 ? "PASS" : "FAIL") + "|3_ReplaceAccountTokens|wrongEmail=" + (errWrongEmail != null) + "|wrongWs=" + (errWrongWs != null) + "|ok=" + (errOk == null));
                if (!t3) failed++;

                // 4. 导入当前登录 ImportCurrentAuthJson（读取模拟 auth.json，解析 Email/WS/Plan）
                string freeJwt = MakeFakeJwt("user@example.com", "ws_free", "free");
                string authJson = "{\"auth_mode\":\"chatgpt\",\"last_refresh\":\"2026-12-28T10:00:00Z\",\"tokens\":{\"account_id\":\"ws_free\",\"id_token\":\"" + freeJwt + "\",\"access_token\":\"" + freeJwt + "\",\"refresh_token\":\"rt_free\"}}";
                File.WriteAllText(authFile, authJson, new UTF8Encoding(false));
                string impEmail;
                string impErr = store.ImportCurrentAuthJson(out impEmail);
                bool t4 = impErr == null && impEmail == "user@example.com" && store.Snapshot().Count == 2;
                sb.AppendLine((t4 ? "PASS" : "FAIL") + "|4_ImportCurrentAuthJson|err=" + impErr + "|count=" + store.Snapshot().Count);
                if (!t4) failed++;

                // 5. 删除选中 RemoveAccountById（同邮箱双 WS，精确删除 Free 不影响 Business）
                StoredAccount freeAcc = store.Snapshot().Find(a => a.ChatGptAccountId == "ws_free");
                bool delOk = freeAcc != null && store.RemoveAccountById(freeAcc.AccountId);
                bool t5 = delOk && store.Snapshot().Count == 1 && store.FindById("id_biz_01") != null;
                sb.AppendLine((t5 ? "PASS" : "FAIL") + "|5_RemoveAccountByIdExactWorkspace|delOk=" + delOk + "|remaining=" + store.Snapshot().Count);
                if (!t5) failed++;

                // 6. 自动排除规则（失效/报错/Free/5h耗尽/7d耗尽/冷却中 -> 全排除，仅选 ResetAt 更近的健康 Plus）
                DateTime nowDt = DateTime.Now;
                long nowUx = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                AccountData cur = new AccountData { AccountId = "cur", Email = "cur@ex.com", Plan = "Plus", IsCurrent = true, FiveHour = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true } };
                System.Collections.Generic.List<AccountData> pool = new System.Collections.Generic.List<AccountData>
                {
                    cur,
                    new AccountData { AccountId = "dead", Email = "dead@ex.com", Plan = "Plus", NeedsReauth = true, FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(5) } },
                    new AccountData { AccountId = "err", Email = "err@ex.com", Plan = "Plus", Error = "HTTP 429", FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(6) } },
                    new AccountData { AccountId = "free", Email = "free@ex.com", Plan = "Free", FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(7) } },
                    new AccountData { AccountId = "fh_out", Email = "fh@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true, ResetAt = nowDt.AddMinutes(8) } },
                    new AccountData { AccountId = "wk_out", Email = "wk@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddMinutes(9) }, Weekly = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true } },
                    new AccountData { AccountId = "cool", Email = "cool@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddMinutes(10) } },
                    new AccountData { AccountId = "good_late", Email = "gl@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddHours(3) } },
                    new AccountData { AccountId = "good_soon", Email = "gs@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 20, Remaining = 80, ResetAt = nowDt.AddHours(1) } },
                };
                System.Collections.Generic.Dictionary<string, long> cd = new System.Collections.Generic.Dictionary<string, long> { { "cool@ex.com", nowUx + 600 } };
                AccountData picked = AutoContinueEngine.ChooseNextAccount(pool, cur, cd, nowUx);
                bool t6 = picked != null && picked.AccountId == "good_soon";
                sb.AppendLine((t6 ? "PASS" : "FAIL") + "|6_AutoExcludeAndPickNearest|picked=" + (picked != null ? picked.AccountId : "null"));
                if (!t6) failed++;
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine("FAIL|EXCEPTION|" + ex.Message);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
            sb.AppendLine("SUMMARY|failed=" + failed);
            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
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
            if (args.Length >= 2 && args[0] == "--test-account-ops")
            {
                RunAccountOpsSelfTest(args[1]);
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
