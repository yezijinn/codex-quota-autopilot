using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_RESTORE = 9;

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
                // 严格安全顺序：先停 Codex -> 再在事务锁内同步刚退出账号令牌、校验写入目标 auth.json -> 再重启
                bool wasRunning;
                string err = DesktopCodex.Stop(out wasRunning);
                if (err == null)
                {
                    CodexAccountStore store = new CodexAccountStore();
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

        private static string MakeFakeJwt(string email, string ws, string plan, long expUnix)
        {
            string header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string payloadJson = "{\"email\":\"" + email + "\",\"exp\":" + expUnix + ",\"https://api.openai.com/auth\":{\"chatgpt_account_id\":\"" + ws + "\",\"chatgpt_plan_type\":\"" + plan + "\"}}";
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return header + "." + payload + ".sig";
        }

        private static string MakeFakeJwt(string email, string ws, string plan)
        {
            return MakeFakeJwt(email, ws, plan, 4102444800);
        }

        private static string MakeFakeAuthJson(string email, string ws, string plan, string refreshToken, string accessToken, string lastRefreshIso)
        {
            string idTok = MakeFakeJwt(email, ws, plan);
            string acTok = !string.IsNullOrEmpty(accessToken) ? accessToken : idTok;
            string lr = lastRefreshIso != null ? ("\"last_refresh\":\"" + lastRefreshIso + "\",") : "";
            return "{\"auth_mode\":\"chatgpt\"," + lr + "\"tokens\":{\"account_id\":\"" + ws + "\",\"id_token\":\"" + idTok + "\",\"access_token\":\"" + acTok + "\",\"refresh_token\":\"" + refreshToken + "\"}}";
        }

        private static string HttpGetRaw(int port, string path)
        {
            using (TcpClient tc = new TcpClient("127.0.0.1", port))
            {
                tc.ReceiveTimeout = 5000;
                tc.SendTimeout = 5000;
                NetworkStream ns = tc.GetStream();
                byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nConnection: close\r\n\r\n");
                ns.Write(req, 0, req.Length);
                using (StreamReader sr = new StreamReader(ns, Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
        }

        private sealed class MockTokenMeta
        {
            public string Email;
            public string Workspace;
            public string Plan;
        }

        private sealed class MockOAuthServer : IDisposable
        {
            private readonly TcpListener listener;
            private readonly Thread thread;
            private volatile bool stopped;
            private readonly object stateLock = new object();
            private readonly Dictionary<string, MockTokenMeta> validTokens = new Dictionary<string, MockTokenMeta>(StringComparer.Ordinal);
            private readonly HashSet<string> consumedTokens = new HashSet<string>(StringComparer.Ordinal);
            private int seq = 100;
            private int currentInFlight;

            public int Port { get; private set; }
            public int TotalRefreshCalls { get; private set; }
            public int ReusedViolations { get; private set; }
            public int MaxConcurrentInFlight { get; private set; }
            public int ArtificialDelayMs { get; set; }
            public string ForceReturnWorkspace { get; set; }
            public string UsagePlanType { get; set; }

            public MockOAuthServer()
            {
                UsagePlanType = "plus";
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                thread = new Thread(AcceptLoop);
                thread.IsBackground = true;
                thread.Start();
            }

            public string TokenUrl { get { return "http://127.0.0.1:" + Port + "/oauth/token"; } }
            public string UsageUrl { get { return "http://127.0.0.1:" + Port + "/wham/usage"; } }

            public void RegisterToken(string rt, string email, string ws, string plan)
            {
                lock (stateLock)
                {
                    validTokens[rt] = new MockTokenMeta { Email = email, Workspace = ws, Plan = plan };
                    consumedTokens.Remove(rt);
                }
            }

            public void ResetCounters()
            {
                lock (stateLock)
                {
                    TotalRefreshCalls = 0;
                    ReusedViolations = 0;
                    MaxConcurrentInFlight = 0;
                    currentInFlight = 0;
                    ForceReturnWorkspace = null;
                }
            }

            private void AcceptLoop()
            {
                while (!stopped)
                {
                    TcpClient client = null;
                    try
                    {
                        if (!listener.Pending())
                        {
                            Thread.Sleep(15);
                            continue;
                        }
                        client = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(HandleClient, client);
                    }
                    catch
                    {
                        if (client != null) { try { client.Close(); } catch { } }
                        if (stopped) break;
                    }
                }
            }

            private void HandleClient(object state)
            {
                using (TcpClient client = (TcpClient)state)
                {
                    try
                    {
                        client.ReceiveTimeout = 5000;
                        client.SendTimeout = 5000;
                        NetworkStream ns = client.GetStream();
                        string method, path, body;
                        if (!ReadHttpRequest(ns, out method, out path, out body))
                        {
                            WriteJson(ns, 400, "Bad Request", "{\"error\":\"bad_request\"}");
                            return;
                        }

                        if (path.StartsWith("/oauth/token", StringComparison.OrdinalIgnoreCase))
                        {
                            int inFlightNow;
                            lock (stateLock)
                            {
                                TotalRefreshCalls++;
                                currentInFlight++;
                                inFlightNow = currentInFlight;
                                if (inFlightNow > MaxConcurrentInFlight) MaxConcurrentInFlight = inFlightNow;
                            }
                            try
                            {
                                if (ArtificialDelayMs > 0) Thread.Sleep(ArtificialDelayMs);
                                string rt = ExtractFormField(body, "refresh_token");
                                int code;
                                string respJson;
                                lock (stateLock)
                                {
                                    if (!string.IsNullOrEmpty(rt) && consumedTokens.Contains(rt))
                                    {
                                        ReusedViolations++;
                                        code = 400;
                                        respJson = "{\"error\":{\"code\":\"refresh_token_reused\"}}";
                                    }
                                    else
                                    {
                                        MockTokenMeta meta;
                                        if (!string.IsNullOrEmpty(rt) && validTokens.TryGetValue(rt, out meta))
                                        {
                                            validTokens.Remove(rt);
                                            consumedTokens.Add(rt);
                                            seq++;
                                            string newRt = "rt_rot_" + seq;
                                            string retWs = !string.IsNullOrEmpty(ForceReturnWorkspace) ? ForceReturnWorkspace : meta.Workspace;
                                            validTokens[newRt] = new MockTokenMeta { Email = meta.Email, Workspace = retWs, Plan = meta.Plan };
                                            long exp = (long)(DateTime.UtcNow.AddHours(2) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                                            string idTok = MakeFakeJwt(meta.Email, retWs, meta.Plan, exp);
                                            string acTok = MakeFakeJwt(meta.Email, retWs, meta.Plan, exp);
                                            code = 200;
                                            respJson = "{\"access_token\":\"" + acTok + "\",\"refresh_token\":\"" + newRt + "\",\"id_token\":\"" + idTok + "\",\"expires_in\":7200}";
                                        }
                                        else
                                        {
                                            code = 400;
                                            respJson = "{\"error\":{\"code\":\"invalid_grant\"}}";
                                        }
                                    }
                                }
                                WriteJson(ns, code, code == 200 ? "OK" : "Bad Request", respJson);
                            }
                            finally
                            {
                                lock (stateLock) { currentInFlight--; }
                            }
                            return;
                        }

                        if (path.StartsWith("/wham/usage", StringComparison.OrdinalIgnoreCase))
                        {
                            long nowUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                            string json = "{\"plan_type\":\"" + UsagePlanType + "\",\"rate_limit\":{\"allowed\":true,\"limit_reached\":false,\"primary_window\":{\"limit_window_seconds\":18000,\"used_percent\":12,\"reset_at\":" + (nowUnix + 3600) + "},\"secondary_window\":{\"limit_window_seconds\":604800,\"used_percent\":20,\"reset_at\":" + (nowUnix + 86400) + "}}}";
                            WriteJson(ns, 200, "OK", json);
                            return;
                        }

                        WriteJson(ns, 404, "Not Found", "{\"error\":\"not_found\"}");
                    }
                    catch { }
                }
            }

            private static bool ReadHttpRequest(NetworkStream ns, out string method, out string path, out string body)
            {
                method = "";
                path = "";
                body = "";
                byte[] buf = new byte[16384];
                int total = 0;
                int headerEnd = -1;
                while (total < buf.Length)
                {
                    int n = ns.Read(buf, total, buf.Length - total);
                    if (n <= 0) break;
                    total += n;
                    string s = Encoding.ASCII.GetString(buf, 0, total);
                    headerEnd = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) return false;
                string headerStr = Encoding.ASCII.GetString(buf, 0, headerEnd);
                string[] lines = headerStr.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return false;
                string[] first = lines[0].Split(' ');
                if (first.Length < 2) return false;
                method = first[0];
                path = first[1];
                int contentLength = 0;
                foreach (string ln in lines)
                {
                    if (ln.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(ln.Substring(15).Trim(), out contentLength);
                    }
                }
                int bodyStart = headerEnd + 4;
                int bodyHave = total - bodyStart;
                MemoryStream ms = new MemoryStream();
                if (bodyHave > 0) ms.Write(buf, bodyStart, bodyHave);
                while (ms.Length < contentLength)
                {
                    int n = ns.Read(buf, 0, Math.Min(buf.Length, contentLength - (int)ms.Length));
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                }
                body = Encoding.UTF8.GetString(ms.ToArray());
                return true;
            }

            private static string ExtractFormField(string form, string name)
            {
                if (string.IsNullOrEmpty(form)) return null;
                foreach (string pair in form.Split('&'))
                {
                    int eq = pair.IndexOf('=');
                    string k = eq >= 0 ? pair.Substring(0, eq) : pair;
                    if (!string.Equals(k, name, StringComparison.Ordinal)) continue;
                    string v = eq >= 0 ? pair.Substring(eq + 1) : "";
                    return Uri.UnescapeDataString(v.Replace('+', ' '));
                }
                return null;
            }

            private static void WriteJson(NetworkStream ns, int code, string reason, string json)
            {
                byte[] body = Encoding.UTF8.GetBytes(json);
                string hdr = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(hdr);
                ns.Write(hb, 0, hb.Length);
                ns.Write(body, 0, body.Length);
                ns.Flush();
            }

            public void Dispose()
            {
                stopped = true;
                try { listener.Stop(); } catch { }
                try { thread.Join(500); } catch { }
            }
        }

        private static void Record(StringBuilder sb, ref int passed, ref int failed, string name, bool ok, string detail)
        {
            sb.AppendLine((ok ? "PASS" : "FAIL") + "|" + name + "|" + detail);
            if (ok) passed++; else failed++;
        }

        private static void RunAccountOpsSelfTest(string outPath)
        {
            StringBuilder sb = new StringBuilder();
            int passed = 0;
            int failed = 0;
            string tempDir = Path.Combine(Path.GetTempPath(), "cqa_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string origTokenOverride = CodexOAuthClient.TokenEndpointOverride;
            string origUsageOverride = CodexQuotaClient.UsageEndpointOverride;
            int origGap = CodexOAuthClient.RefreshNetworkGapMs;
            Action<string> origHook = CodexAccountStore.PostWriteTestHook;

            try
            {
                // 1. TcpListener 1455 回调实测
                string state = "st_" + Guid.NewGuid().ToString("N");
                string gotCode = null, gotErr = null;
                bool cbOk = false;
                ManualResetEvent listening = new ManualResetEvent(false);
                ManualResetEvent cancel = new ManualResetEvent(false);
                Thread server = new Thread(delegate()
                {
                    cbOk = CodexOAuthClient.ReceiveLoopbackCallback(1455, state, delegate { listening.Set(); }, cancel, 10, out gotCode, out gotErr);
                });
                server.IsBackground = true;
                server.Start();
                if (!listening.WaitOne(3000)) throw new Exception("TcpListener did not start listening on 1455");
                string respBad = HttpGetRaw(1455, "/auth/callback?code=wrong&state=bad_state");
                string respGood = HttpGetRaw(1455, "/auth/callback?code=ok_123&state=" + state);
                server.Join(3000);
                TcpListener rebind = new TcpListener(IPAddress.Loopback, 1455);
                rebind.Start();
                rebind.Stop();
                Record(sb, ref passed, ref failed, "1_LoopbackCallback1455",
                    cbOk && gotCode == "ok_123" && respBad.Contains("400") && respGood.Contains("200"),
                    "cbOk=" + cbOk + "|code=" + gotCode);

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
                Record(sb, ref passed, ref failed, "2_AddOrUpdatePreservesAccountId",
                    idFirst == "id_biz_01" && idSecond == "id_biz_01" && store.Snapshot().Count == 1 && store.FindById("id_biz_01").RefreshToken == "rt_2",
                    "id1=" + idFirst + "|id2=" + idSecond);

                // 3. 重新登录选中 ReplaceAccountTokens
                store.MarkNeedsReauth("id_biz_01", "expired");
                string errWrongEmail = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "other@example.com", ChatGptAccountId = "ws_biz", RefreshToken = "rt_x", AccessToken = "ac_x" });
                string errWrongWs = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "user@example.com", ChatGptAccountId = "ws_other", RefreshToken = "rt_x", AccessToken = "ac_x" });
                string errOk = store.ReplaceAccountTokens("id_biz_01", new StoredAccount { Email = "user@example.com", ChatGptAccountId = "ws_biz", RefreshToken = "rt_relogin", AccessToken = MakeFakeJwt("user@example.com", "ws_biz", "business"), IdToken = MakeFakeJwt("user@example.com", "ws_biz", "business"), Plan = "Business" });
                StoredAccount afterRelogin = store.FindById("id_biz_01");
                Record(sb, ref passed, ref failed, "3_ReplaceAccountTokens",
                    errWrongEmail != null && errWrongWs != null && errOk == null && !afterRelogin.NeedsReauth && afterRelogin.RefreshToken == "rt_relogin",
                    "wrongEmail=" + (errWrongEmail != null) + "|wrongWs=" + (errWrongWs != null) + "|ok=" + (errOk == null));

                // 4. 导入当前登录 ImportCurrentAuthJson
                string freeJwt = MakeFakeJwt("user@example.com", "ws_free", "free");
                File.WriteAllText(authFile, MakeFakeAuthJson("user@example.com", "ws_free", "free", "rt_free", freeJwt, "2026-12-28T10:00:00Z"), new UTF8Encoding(false));
                string impEmail;
                string impErr = store.ImportCurrentAuthJson(out impEmail);
                Record(sb, ref passed, ref failed, "4_ImportCurrentAuthJson",
                    impErr == null && impEmail == "user@example.com" && store.Snapshot().Count == 2,
                    "err=" + impErr + "|count=" + store.Snapshot().Count);

                // 5. 删除选中 RemoveAccountById（同邮箱双 WS 精确删除）
                StoredAccount freeAcc = store.Snapshot().Find(a => a.ChatGptAccountId == "ws_free");
                bool delOk = freeAcc != null && store.RemoveAccountById(freeAcc.AccountId);
                Record(sb, ref passed, ref failed, "5_RemoveAccountByIdExactWorkspace",
                    delOk && store.Snapshot().Count == 1 && store.FindById("id_biz_01") != null,
                    "delOk=" + delOk + "|remaining=" + store.Snapshot().Count);

                // 6. 自动排除规则 + AccountId 级冷却隔离（同邮箱不同 WS 不串冷却）
                DateTime nowDt = DateTime.Now;
                long nowUx = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                AccountData cur = new AccountData { AccountId = "cur", Email = "cur@ex.com", Plan = "Plus", IsCurrent = true, FiveHour = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true } };
                List<AccountData> pool = new List<AccountData>
                {
                    cur,
                    new AccountData { AccountId = "dead", Email = "dead@ex.com", Plan = "Plus", NeedsReauth = true, FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(5) } },
                    new AccountData { AccountId = "err", Email = "err@ex.com", Plan = "Plus", Error = "HTTP 429", FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(6) } },
                    new AccountData { AccountId = "free", Email = "free@ex.com", Plan = "Free", FiveHour = new TierData { HasData = true, Used = 0, Remaining = 100, ResetAt = nowDt.AddMinutes(7) } },
                    new AccountData { AccountId = "fh_out", Email = "fh@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true, ResetAt = nowDt.AddMinutes(8) } },
                    new AccountData { AccountId = "wk_out", Email = "wk@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddMinutes(9) }, Weekly = new TierData { HasData = true, Used = 100, Remaining = 0, Exhausted = true } },
                    new AccountData { AccountId = "same_ws1", Email = "shared@ex.com", ChatGptAccountId = "ws1", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddMinutes(10) } },
                    new AccountData { AccountId = "same_ws2", Email = "shared@ex.com", ChatGptAccountId = "ws2", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddMinutes(20) } },
                    new AccountData { AccountId = "good_late", Email = "gl@ex.com", Plan = "Plus", FiveHour = new TierData { HasData = true, Used = 10, Remaining = 90, ResetAt = nowDt.AddHours(3) } },
                };
                Dictionary<string, long> cd = new Dictionary<string, long> { { "same_ws1", nowUx + 600 } };
                AccountData picked = AutoContinueEngine.ChooseNextAccount(pool, cur, cd, nowUx);
                Record(sb, ref passed, ref failed, "6_AutoExcludeAndAccountIdCooldown",
                    picked != null && picked.AccountId == "same_ws2",
                    "picked=" + (picked != null ? picked.AccountId : "null"));

                using (MockOAuthServer mock = new MockOAuthServer())
                {
                    CodexOAuthClient.TokenEndpointOverride = mock.TokenUrl;
                    CodexQuotaClient.UsageEndpointOverride = mock.UsageUrl;
                    CodexOAuthClient.RefreshNetworkGapMs = 30;
                    mock.ArtificialDelayMs = 120;

                    // 7. 并发刷新风暴（10 线程同时刷新同一账号 -> 仅 1 次 /oauth/token，0 次 reused，auth.json 与兄弟 WS 同步轮换）
                    string s7Dir = Path.Combine(tempDir, "s7");
                    Directory.CreateDirectory(s7Dir);
                    CodexAccountStore s7 = new CodexAccountStore(Path.Combine(s7Dir, "accounts.dat"), Path.Combine(s7Dir, "auth.json"));
                    mock.ResetCounters();
                    mock.RegisterToken("rt_s7_0", "storm@ex.com", "ws_a", "plus");
                    long expiredExp = 1000;
                    StoredAccount s7a = new StoredAccount
                    {
                        AccountId = "s7_a",
                        Email = "storm@ex.com",
                        ChatGptAccountId = "ws_a",
                        AccessToken = MakeFakeJwt("storm@ex.com", "ws_a", "plus", expiredExp),
                        RefreshToken = "rt_s7_0",
                        IdToken = MakeFakeJwt("storm@ex.com", "ws_a", "plus", expiredExp),
                        TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                        LastRefreshIso = "2026-12-28T01:00:00Z",
                        Plan = "Plus"
                    };
                    StoredAccount s7b = new StoredAccount
                    {
                        AccountId = "s7_b",
                        Email = "storm@ex.com",
                        ChatGptAccountId = "ws_b",
                        AccessToken = MakeFakeJwt("storm@ex.com", "ws_b", "plus", expiredExp),
                        RefreshToken = "rt_s7_0",
                        IdToken = MakeFakeJwt("storm@ex.com", "ws_b", "plus", expiredExp),
                        TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                        LastRefreshIso = "2026-12-28T01:00:00Z",
                        Plan = "Plus"
                    };
                    s7.AddOrUpdateAccount(s7a);
                    s7.AddOrUpdateAccount(s7b);
                    File.WriteAllText(Path.Combine(s7Dir, "auth.json"), MakeFakeAuthJson("storm@ex.com", "ws_a", "plus", "rt_s7_0", s7a.AccessToken, "2026-12-28T01:00:00Z"), new UTF8Encoding(false));

                    ManualResetEvent startGate = new ManualResetEvent(false);
                    int s7Errors = 0;
                    Thread[] stormThreads = new Thread[10];
                    for (int i = 0; i < 10; i++)
                    {
                        stormThreads[i] = new Thread(delegate()
                        {
                            StoredAccount clone = s7.FindById("s7_a");
                            startGate.WaitOne();
                            string e = CodexOAuthClient.EnsureFreshAccessToken(s7, clone, false, true);
                            if (e != null) Interlocked.Increment(ref s7Errors);
                        });
                        stormThreads[i].IsBackground = true;
                        stormThreads[i].Start();
                    }
                    Thread.Sleep(50);
                    startGate.Set();
                    foreach (Thread t in stormThreads) t.Join(10000);
                    StoredAccount s7aAfter = s7.FindById("s7_a");
                    StoredAccount s7bAfter = s7.FindById("s7_b");
                    string live7 = File.ReadAllText(Path.Combine(s7Dir, "auth.json"), Encoding.UTF8);
                    bool t7 = s7Errors == 0 && mock.TotalRefreshCalls == 1 && mock.ReusedViolations == 0
                        && s7aAfter.RefreshToken != "rt_s7_0"
                        && s7bAfter.RefreshToken == s7aAfter.RefreshToken
                        && live7.Contains(s7aAfter.RefreshToken);
                    Record(sb, ref passed, ref failed, "7_ConcurrentRefreshStormSingleFlight", t7,
                        "calls=" + mock.TotalRefreshCalls + "|reused=" + mock.ReusedViolations + "|errs=" + s7Errors + "|siblingSynced=" + (s7bAfter.RefreshToken == s7aAfter.RefreshToken));

                    // 8. 跨账号全局串行刷新（3 个不同账号并发 -> MaxConcurrentInFlight == 1）
                    string s8Dir = Path.Combine(tempDir, "s8");
                    Directory.CreateDirectory(s8Dir);
                    CodexAccountStore s8 = new CodexAccountStore(Path.Combine(s8Dir, "accounts.dat"), Path.Combine(s8Dir, "auth.json"));
                    mock.ResetCounters();
                    for (int i = 1; i <= 3; i++)
                    {
                        string rt = "rt_s8_" + i;
                        string em = "u" + i + "@ex.com";
                        string ws = "ws_" + i;
                        mock.RegisterToken(rt, em, ws, "plus");
                        s8.AddOrUpdateAccount(new StoredAccount
                        {
                            AccountId = "s8_" + i,
                            Email = em,
                            ChatGptAccountId = ws,
                            AccessToken = MakeFakeJwt(em, ws, "plus", expiredExp),
                            RefreshToken = rt,
                            IdToken = MakeFakeJwt(em, ws, "plus", expiredExp),
                            TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                            LastRefreshIso = "2026-12-28T01:00:00Z",
                            Plan = "Plus"
                        });
                    }
                    ManualResetEvent g8 = new ManualResetEvent(false);
                    Thread[] t8s = new Thread[3];
                    int s8Err = 0;
                    for (int i = 1; i <= 3; i++)
                    {
                        string aid = "s8_" + i;
                        t8s[i - 1] = new Thread(delegate()
                        {
                            StoredAccount c = s8.FindById(aid);
                            g8.WaitOne();
                            if (CodexOAuthClient.EnsureFreshAccessToken(s8, c, false, true) != null) Interlocked.Increment(ref s8Err);
                        });
                        t8s[i - 1].Start();
                    }
                    Thread.Sleep(50);
                    g8.Set();
                    foreach (Thread t in t8s) t.Join(10000);
                    Record(sb, ref passed, ref failed, "8_GlobalSerializedCrossAccountRefresh",
                        s8Err == 0 && mock.TotalRefreshCalls == 3 && mock.MaxConcurrentInFlight == 1,
                        "calls=" + mock.TotalRefreshCalls + "|maxInFlight=" + mock.MaxConcurrentInFlight + "|errs=" + s8Err);

                    // 9. Codex CLI 磁盘轮换恢复（R0 -> R1）
                    string s9Dir = Path.Combine(tempDir, "s9");
                    Directory.CreateDirectory(s9Dir);
                    string s9Auth = Path.Combine(s9Dir, "auth.json");
                    CodexAccountStore s9 = new CodexAccountStore(Path.Combine(s9Dir, "accounts.dat"), s9Auth);
                    mock.ResetCounters();
                    // Subcase A: 磁盘已有新 R1 + 有效 A1 -> 0 次刷新
                    s9.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "s9_a",
                        Email = "cli@ex.com",
                        ChatGptAccountId = "ws_cli",
                        AccessToken = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", expiredExp),
                        RefreshToken = "rt_cli_old",
                        IdToken = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", expiredExp),
                        TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                        LastRefreshIso = "2026-12-28T01:00:00Z"
                    });
                    string validA1 = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", 4102444800);
                    File.WriteAllText(s9Auth, MakeFakeAuthJson("cli@ex.com", "ws_cli", "plus", "rt_cli_new1", validA1, "2026-12-28T02:00:00Z"), new UTF8Encoding(false));
                    string err9a = CodexOAuthClient.EnsureFreshAccessToken(s9, s9.FindById("s9_a"), false, true);
                    bool ok9a = err9a == null && mock.TotalRefreshCalls == 0 && s9.FindById("s9_a").RefreshToken == "rt_cli_new1";
                    // Subcase B: 旧 token 被服务器拒（R_dead），磁盘有不同且有效 R1（access 过期） -> 恢复刷新一次成功
                    mock.ResetCounters();
                    mock.RegisterToken("rt_cli_new2", "cli@ex.com", "ws_cli", "plus");
                    s9.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "s9_a",
                        Email = "cli@ex.com",
                        ChatGptAccountId = "ws_cli",
                        AccessToken = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", expiredExp),
                        RefreshToken = "rt_cli_dead",
                        IdToken = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", expiredExp),
                        TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                        LastRefreshIso = "2026-12-28T03:00:00Z"
                    });
                    // 故意给磁盘更早时间，迫使走 server reject 后的恢复分支
                    string expA2 = MakeFakeJwt("cli@ex.com", "ws_cli", "plus", expiredExp);
                    File.WriteAllText(s9Auth, MakeFakeAuthJson("cli@ex.com", "ws_cli", "plus", "rt_cli_new2", expA2, "2026-12-28T02:59:00Z"), new UTF8Encoding(false));
                    string err9b = CodexOAuthClient.EnsureFreshAccessToken(s9, s9.FindById("s9_a"), false, true);
                    bool ok9b = err9b == null && !s9.FindById("s9_a").NeedsReauth && s9.FindById("s9_a").RefreshToken != "rt_cli_dead";
                    Record(sb, ref passed, ref failed, "9_DiskRotationRecoverySingleRetry", ok9a && ok9b,
                        "subA=" + ok9a + "|subB=" + ok9b + "|err9b=" + err9b);

                    // 10. 缺失 / 相等 last_refresh 时间戳且 RT 不同 -> 歧义，绝不互相覆盖
                    string s10Dir = Path.Combine(tempDir, "s10");
                    Directory.CreateDirectory(s10Dir);
                    string s10Auth = Path.Combine(s10Dir, "auth.json");
                    CodexAccountStore s10 = new CodexAccountStore(Path.Combine(s10Dir, "accounts.dat"), s10Auth);
                    s10.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "s10_a",
                        Email = "amb@ex.com",
                        ChatGptAccountId = "ws_amb",
                        AccessToken = MakeFakeJwt("amb@ex.com", "ws_amb", "plus"),
                        RefreshToken = "rt_stored",
                        IdToken = MakeFakeJwt("amb@ex.com", "ws_amb", "plus"),
                        LastRefreshIso = "2026-12-28T05:00:00Z"
                    });
                    // 缺失 last_refresh
                    File.WriteAllText(s10Auth, MakeFakeAuthJson("amb@ex.com", "ws_amb", "plus", "rt_live_undated", null, null), new UTF8Encoding(false));
                    s10.SyncFromLiveAuth();
                    bool missOk = s10.FindById("s10_a").RefreshToken == "rt_stored" && File.ReadAllText(s10Auth, Encoding.UTF8).Contains("rt_live_undated");
                    // 相等 last_refresh
                    File.WriteAllText(s10Auth, MakeFakeAuthJson("amb@ex.com", "ws_amb", "plus", "rt_live_equal", null, "2026-12-28T05:00:00Z"), new UTF8Encoding(false));
                    s10.SyncFromLiveAuth();
                    bool eqOk = s10.FindById("s10_a").RefreshToken == "rt_stored" && File.ReadAllText(s10Auth, Encoding.UTF8).Contains("rt_live_equal");
                    Record(sb, ref passed, ref failed, "10_AmbiguousTimestampNoClobber", missOk && eqOk,
                        "missing=" + missOk + "|equal=" + eqOk);

                    // 11. 跨工作区刷新劫持拦截（ws_biz 刷新返回 ws_free -> 拒写、保留 ws_biz、标记 NeedsReauth）
                    string s11Dir = Path.Combine(tempDir, "s11");
                    Directory.CreateDirectory(s11Dir);
                    CodexAccountStore s11 = new CodexAccountStore(Path.Combine(s11Dir, "accounts.dat"), Path.Combine(s11Dir, "auth.json"));
                    mock.ResetCounters();
                    mock.RegisterToken("rt_s11", "hijack@ex.com", "ws_biz", "business");
                    mock.ForceReturnWorkspace = "ws_free";
                    s11.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "s11_biz",
                        Email = "hijack@ex.com",
                        ChatGptAccountId = "ws_biz",
                        AccessToken = MakeFakeJwt("hijack@ex.com", "ws_biz", "business", expiredExp),
                        RefreshToken = "rt_s11",
                        IdToken = MakeFakeJwt("hijack@ex.com", "ws_biz", "business", expiredExp),
                        TokenExpiresUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(expiredExp).Ticks,
                        LastRefreshIso = "2026-12-28T01:00:00Z",
                        Plan = "Business"
                    });
                    string err11 = CodexOAuthClient.EnsureFreshAccessToken(s11, s11.FindById("s11_biz"), false, true);
                    mock.ForceReturnWorkspace = null;
                    StoredAccount after11 = s11.FindById("s11_biz");
                    Record(sb, ref passed, ref failed, "11_CrossWorkspaceRefreshHijackBlocked",
                        err11 != null && after11.NeedsReauth && after11.ChatGptAccountId == "ws_biz" && s11.Snapshot().Count == 1,
                        "needsReauth=" + after11.NeedsReauth + "|ws=" + after11.ChatGptAccountId);

                    // 12. UpdatePlanOnly & CommitRefreshedTokens CAS 防陈旧快照覆盖
                    string s12Dir = Path.Combine(tempDir, "s12");
                    Directory.CreateDirectory(s12Dir);
                    CodexAccountStore s12 = new CodexAccountStore(Path.Combine(s12Dir, "accounts.dat"), Path.Combine(s12Dir, "auth.json"));
                    s12.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "s12_a",
                        Email = "cas@ex.com",
                        ChatGptAccountId = "ws_cas",
                        AccessToken = MakeFakeJwt("cas@ex.com", "ws_cas", "plus"),
                        RefreshToken = "rt_newer",
                        IdToken = MakeFakeJwt("cas@ex.com", "ws_cas", "plus"),
                        Plan = "Plus"
                    });
                    s12.UpdatePlanOnly("s12_a", "Pro 200");
                    StoredAccount snap12;
                    bool casAccepted = s12.CommitRefreshedTokens("s12_a", "rt_stale_old", "ac_stale", "rt_stale_new", null, "ws_cas", DateTime.UtcNow.AddHours(1).Ticks, "2026-12-28T06:00:00Z", out snap12);
                    StoredAccount after12 = s12.FindById("s12_a");
                    Record(sb, ref passed, ref failed, "12_StaleSnapshotUpdatePlanAndCasNoClobber",
                        !casAccepted && after12.Plan == "Pro 200" && after12.RefreshToken == "rt_newer",
                        "casAccepted=" + casAccepted + "|plan=" + after12.Plan + "|rt=" + after12.RefreshToken);

                    // 13. accounts.dat 主文件损坏时自动从 .bak 恢复
                    string s13Dir = Path.Combine(tempDir, "s13");
                    Directory.CreateDirectory(s13Dir);
                    string s13Store = Path.Combine(s13Dir, "accounts.dat");
                    CodexAccountStore s13 = new CodexAccountStore(s13Store, Path.Combine(s13Dir, "auth.json"));
                    s13.AddOrUpdateAccount(new StoredAccount { AccountId = "s13_1", Email = "bak1@ex.com", ChatGptAccountId = "ws_1", RefreshToken = "rt_1", AccessToken = MakeFakeJwt("bak1@ex.com", "ws_1", "plus") });
                    s13.AddOrUpdateAccount(new StoredAccount { AccountId = "s13_2", Email = "bak2@ex.com", ChatGptAccountId = "ws_2", RefreshToken = "rt_2", AccessToken = MakeFakeJwt("bak2@ex.com", "ws_2", "plus") });
                    // 破坏主文件
                    File.WriteAllText(s13Store, "CORRUPTED_GARBAGE_BYTES", new UTF8Encoding(false));
                    CodexAccountStore s13Recover = new CodexAccountStore(s13Store, Path.Combine(s13Dir, "auth.json"));
                    List<StoredAccount> recList = s13Recover.Snapshot();
                    Record(sb, ref passed, ref failed, "13_VaultBackupRecoveryOnCorruption",
                        recList.Count == 2 && s13Recover.FindById("s13_1") != null && s13Recover.FindById("s13_2") != null,
                        "recoveredCount=" + recList.Count);

                    // 14. 切号事务（A->B->A 校验 + 写后损坏自动回滚 + reverted-workspace 拒绝）
                    string s14Dir = Path.Combine(tempDir, "s14");
                    Directory.CreateDirectory(s14Dir);
                    string s14Auth = Path.Combine(s14Dir, "auth.json");
                    CodexAccountStore s14 = new CodexAccountStore(Path.Combine(s14Dir, "accounts.dat"), s14Auth);
                    s14.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "sw_a", Email = "a@ex.com", ChatGptAccountId = "ws_a",
                        AccessToken = MakeFakeJwt("a@ex.com", "ws_a", "plus"), RefreshToken = "rt_sw_a",
                        IdToken = MakeFakeJwt("a@ex.com", "ws_a", "plus"), LastRefreshIso = "2026-12-28T05:00:00Z", Plan = "Plus"
                    });
                    s14.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "sw_b", Email = "b@ex.com", ChatGptAccountId = "ws_b",
                        AccessToken = MakeFakeJwt("b@ex.com", "ws_b", "plus"), RefreshToken = "rt_sw_b",
                        IdToken = MakeFakeJwt("b@ex.com", "ws_b", "plus"), LastRefreshIso = "2026-12-28T05:00:00Z", Plan = "Plus"
                    });
                    s14.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "sw_rev", Email = "rev@ex.com", ChatGptAccountId = "ws_expected",
                        AccessToken = MakeFakeJwt("rev@ex.com", "ws_reverted", "plus"), RefreshToken = "rt_sw_rev",
                        IdToken = MakeFakeJwt("rev@ex.com", "ws_expected", "plus"), LastRefreshIso = "2026-12-28T05:00:00Z", Plan = "Plus"
                    });
                    string sw1 = s14.ActivateAccount("sw_a", false);
                    string sw2 = s14.ActivateAccount("sw_b", false);
                    string sw3 = s14.ActivateAccount("sw_a", false);
                    string bytesBeforeRollback = File.ReadAllText(s14Auth, Encoding.UTF8);
                    CodexAccountStore.PostWriteTestHook = delegate(string p) { File.WriteAllText(p, "{\"broken\":true}", new UTF8Encoding(false)); };
                    string swRollbackErr = s14.ActivateAccount("sw_b", false);
                    CodexAccountStore.PostWriteTestHook = null;
                    string bytesAfterRollback = File.ReadAllText(s14Auth, Encoding.UTF8);
                    string swRevErr = s14.ActivateAccount("sw_rev", false);
                    bool t14 = sw1 == null && sw2 == null && sw3 == null
                        && swRollbackErr != null && bytesBeforeRollback == bytesAfterRollback
                        && swRevErr != null;
                    Record(sb, ref passed, ref failed, "14_SwitchTransactionVerifyAndRollback", t14,
                        "aba=" + (sw1 == null && sw2 == null && sw3 == null) + "|rollbackExact=" + (bytesBeforeRollback == bytesAfterRollback) + "|revertedBlocked=" + (swRevErr != null));

                    // 15. 跨进程/双实例账号库重载一致性
                    string s15Dir = Path.Combine(tempDir, "s15");
                    Directory.CreateDirectory(s15Dir);
                    string s15Store = Path.Combine(s15Dir, "accounts.dat");
                    string s15Auth = Path.Combine(s15Dir, "auth.json");
                    CodexAccountStore inst1 = new CodexAccountStore(s15Store, s15Auth);
                    CodexAccountStore inst2 = new CodexAccountStore(s15Store, s15Auth);
                    inst1.AddOrUpdateAccount(new StoredAccount
                    {
                        AccountId = "cp_1", Email = "cp@ex.com", ChatGptAccountId = "ws_cp",
                        AccessToken = MakeFakeJwt("cp@ex.com", "ws_cp", "plus"), RefreshToken = "rt_gen1",
                        IdToken = MakeFakeJwt("cp@ex.com", "ws_cp", "plus"), LastRefreshIso = "2026-12-28T05:00:00Z"
                    });
                    // 确保 NTFS LastWriteTimeUtc 产生变化
                    Thread.Sleep(40);
                    StoredAccount snap15;
                    bool inst2Commit = inst2.CommitRefreshedTokens("cp_1", "rt_gen1", MakeFakeJwt("cp@ex.com", "ws_cp", "plus"), "rt_gen2", null, "ws_cp", DateTime.UtcNow.AddHours(1).Ticks, "2026-12-28T06:00:00Z", out snap15);
                    StoredAccount inst1Read = inst1.FindById("cp_1");
                    Record(sb, ref passed, ref failed, "15_CrossProcessStoreReloadCoherence",
                        inst2Commit && inst1Read != null && inst1Read.RefreshToken == "rt_gen2",
                        "inst2Commit=" + inst2Commit + "|inst1Rt=" + (inst1Read != null ? inst1Read.RefreshToken : "null"));
                }
            }
            catch (Exception ex)
            {
                failed++;
                sb.AppendLine("FAIL|EXCEPTION|" + ex.Message);
            }
            finally
            {
                CodexOAuthClient.TokenEndpointOverride = origTokenOverride;
                CodexQuotaClient.UsageEndpointOverride = origUsageOverride;
                CodexOAuthClient.RefreshNetworkGapMs = origGap;
                CodexAccountStore.PostWriteTestHook = origHook;
                try { Directory.Delete(tempDir, true); } catch { }
            }
            sb.AppendLine("SUMMARY|passed=" + passed + "|failed=" + failed);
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

            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, "Local\\CodexQuotaAutopilot_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    try
                    {
                        IntPtr existing = FindWindow(null, "CodexQuotaAutopilot");
                        if (existing != IntPtr.Zero)
                        {
                            ShowWindow(existing, SW_RESTORE);
                            SetForegroundWindow(existing);
                        }
                    }
                    catch { }
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new QuotaForm());
                GC.KeepAlive(singleInstance);
            }
        }
    }
}
