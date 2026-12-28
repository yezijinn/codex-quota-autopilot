using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CodexQuotaAutopilot
{
    internal sealed class CodexAccountStore
    {
        private readonly object syncLock = new object();
        private readonly List<StoredAccount> accounts = new List<StoredAccount>();
        private bool loaded;

        private static string StorePath
        {
            get { return Path.Combine(AppPaths.DataDir, "accounts.dat"); }
        }

        private static long NowUnix()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        public void EnsureLoaded()
        {
            lock (syncLock)
            {
                if (loaded) return;
                loaded = true;
                LoadLocked();
                if (accounts.Count == 0)
                {
                    MigrateInitialLocked();
                }
                SyncFromLiveAuthLocked();
            }
        }

        public List<StoredAccount> Snapshot()
        {
            EnsureLoaded();
            lock (syncLock)
            {
                List<StoredAccount> copy = new List<StoredAccount>(accounts.Count);
                foreach (StoredAccount a in accounts) copy.Add(Clone(a));
                return copy;
            }
        }

        public StoredAccount FindByEmail(string email)
        {
            if (string.IsNullOrEmpty(email)) return null;
            EnsureLoaded();
            lock (syncLock)
            {
                foreach (StoredAccount a in accounts)
                {
                    if (string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))
                        return Clone(a);
                }
                return null;
            }
        }

        public void SyncFromLiveAuth()
        {
            EnsureLoaded();
            lock (syncLock)
            {
                SyncFromLiveAuthLocked();
            }
        }

        public string GetCurrentLiveEmail(out string liveChatGptAccountId)
        {
            liveChatGptAccountId = null;
            Dictionary<string, object> root = ReadAuthJsonFile(AppPaths.CodexAuthPath);
            if (root == null) return null;
            Dictionary<string, object> tokens = JsonHelper.GetDict(root, "tokens");
            if (tokens == null) return null;
            liveChatGptAccountId = JsonHelper.GetString(tokens, "account_id");
            string idToken = JsonHelper.GetString(tokens, "id_token");
            if (!string.IsNullOrEmpty(idToken))
            {
                Dictionary<string, object> claims = JsonHelper.DecodeJwtPayload(idToken);
                string email = JsonHelper.GetString(claims, "email");
                if (!string.IsNullOrEmpty(email)) return email;
            }
            return null;
        }

        public void AddOrUpdateAccount(StoredAccount incoming)
        {
            if (incoming == null) return;
            EnsureLoaded();
            lock (syncLock)
            {
                UpsertLocked(incoming);
                SaveLocked();
            }
        }

        public bool RemoveAccount(string email)
        {
            if (string.IsNullOrEmpty(email)) return false;
            EnsureLoaded();
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return false;
                accounts.RemoveAt(idx);
                SaveLocked();
                return true;
            }
        }

        public string ImportCurrentAuthJson(out string importedEmail)
        {
            importedEmail = null;
            EnsureLoaded();
            Dictionary<string, object> root = ReadAuthJsonFile(AppPaths.CodexAuthPath);
            if (root == null) return "未找到或无法读取 ~/.codex/auth.json。";
            StoredAccount acc = ParseAuthJson(root);
            if (acc == null || (string.IsNullOrEmpty(acc.RefreshToken) && string.IsNullOrEmpty(acc.AccessToken)))
                return "~/.codex/auth.json 中没有有效的 Codex 登录令牌。";
            if (string.IsNullOrEmpty(acc.Email))
                return "无法从 id_token 中解析账号邮箱。";
            lock (syncLock)
            {
                UpsertLocked(acc);
                SaveLocked();
            }
            importedEmail = acc.Email;
            return null;
        }

        public string ActivateAccount(string email)
        {
            if (string.IsNullOrEmpty(email)) return "目标账号邮箱为空。";
            EnsureLoaded();
            // 1. 切换前先同步当前活跃账号磁盘上的最新令牌，防止丢失轮换
            SyncFromLiveAuth();

            StoredAccount target = FindByEmail(email);
            if (target == null) return "本地账号库中未找到：" + email;

            // 2. 确保目标账号 access_token 有效（过期或缺失时自动刷新）
            string refreshErr = CodexOAuthClient.EnsureFreshAccessToken(this, target, false);
            if (string.IsNullOrEmpty(target.AccessToken))
            {
                return "无法获取该账号的访问令牌：" + (refreshErr ?? "请重新登录该账号。");
            }
            if (string.IsNullOrEmpty(target.ChatGptAccountId))
            {
                string ws = ExtractChatGptAccountId(target.IdToken) ?? ExtractChatGptAccountId(target.AccessToken);
                if (!string.IsNullOrEmpty(ws)) target.ChatGptAccountId = ws;
            }
            if (string.IsNullOrEmpty(target.ChatGptAccountId))
            {
                return "该账号缺少 ChatGPT Workspace ID，请在设置中重新登录。";
            }

            // 3. 原子写入 ~/.codex/auth.json
            try
            {
                string lastRefresh = !string.IsNullOrEmpty(target.LastRefreshIso)
                    ? target.LastRefreshIso
                    : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

                Dictionary<string, object> tokens = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(target.IdToken)) tokens["id_token"] = target.IdToken;
                tokens["access_token"] = target.AccessToken;
                if (!string.IsNullOrEmpty(target.RefreshToken)) tokens["refresh_token"] = target.RefreshToken;
                tokens["account_id"] = target.ChatGptAccountId;

                Dictionary<string, object> payload = new Dictionary<string, object>();
                payload["OPENAI_API_KEY"] = null;
                payload["auth_mode"] = "chatgpt";
                payload["last_refresh"] = lastRefresh;
                payload["tokens"] = tokens;

                string json = JsonHelper.Serialize(payload);
                Directory.CreateDirectory(AppPaths.CodexDir);
                string authPath = AppPaths.CodexAuthPath;
                string tmp = authPath + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(authPath))
                {
                    try
                    {
                        File.Replace(tmp, authPath, null);
                    }
                    catch
                    {
                        File.Delete(authPath);
                        File.Move(tmp, authPath);
                    }
                }
                else
                {
                    File.Move(tmp, authPath);
                }
                return null;
            }
            catch (Exception ex)
            {
                return "写入 ~/.codex/auth.json 失败：" + ex.Message;
            }
        }

        private void SyncFromLiveAuthLocked()
        {
            Dictionary<string, object> root = ReadAuthJsonFile(AppPaths.CodexAuthPath);
            if (root == null) return;
            StoredAccount live = ParseAuthJson(root);
            if (live == null || string.IsNullOrEmpty(live.Email)) return;

            int idx = accounts.FindIndex(a =>
                (!string.IsNullOrEmpty(live.Email) && string.Equals(a.Email, live.Email, StringComparison.OrdinalIgnoreCase)));
            if (idx < 0)
            {
                if (!string.IsNullOrEmpty(live.RefreshToken) || !string.IsNullOrEmpty(live.AccessToken))
                {
                    accounts.Add(live);
                    SaveLocked();
                }
                return;
            }

            StoredAccount existing = accounts[idx];
            bool changed = false;
            DateTime liveRefresh = ParseIsoUtc(live.LastRefreshIso);
            DateTime existingRefresh = ParseIsoUtc(existing.LastRefreshIso);
            bool liveIsNewer = liveRefresh > existingRefresh || existingRefresh == DateTime.MinValue;

            if (liveIsNewer && !string.IsNullOrEmpty(live.RefreshToken) && live.RefreshToken != existing.RefreshToken)
            {
                existing.RefreshToken = live.RefreshToken;
                changed = true;
            }
            if ((liveIsNewer || string.IsNullOrEmpty(existing.AccessToken)) && !string.IsNullOrEmpty(live.AccessToken) && live.AccessToken != existing.AccessToken)
            {
                existing.AccessToken = live.AccessToken;
                existing.TokenExpiresUtcTicks = live.TokenExpiresUtcTicks;
                changed = true;
            }
            if (!string.IsNullOrEmpty(live.IdToken) && (liveIsNewer || string.IsNullOrEmpty(existing.IdToken)) && live.IdToken != existing.IdToken)
            {
                existing.IdToken = live.IdToken;
                changed = true;
            }
            if (!string.IsNullOrEmpty(live.ChatGptAccountId) && string.IsNullOrEmpty(existing.ChatGptAccountId))
            {
                existing.ChatGptAccountId = live.ChatGptAccountId;
                changed = true;
            }
            if (liveRefresh > existingRefresh && !string.IsNullOrEmpty(live.LastRefreshIso))
            {
                existing.LastRefreshIso = live.LastRefreshIso;
                changed = true;
            }
            if (changed) SaveLocked();
        }

        private void MigrateInitialLocked()
        {
            bool migrated = false;
            // 一次性从旧 ~/.cc-switch/codex_oauth_auth.json 导入已有账号（仅当自身 accounts.dat 为空时触发）
            try
            {
                string legacyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cc-switch", "codex_oauth_auth.json");
                if (File.Exists(legacyPath))
                {
                    string raw = File.ReadAllText(legacyPath, Encoding.UTF8);
                    Dictionary<string, object> root = JsonHelper.ParseObject(raw);
                    Dictionary<string, object> accMap = JsonHelper.GetDict(root, "accounts");
                    if (accMap != null)
                    {
                        foreach (object val in accMap.Values)
                        {
                            Dictionary<string, object> item = val as Dictionary<string, object>;
                            if (item == null) continue;
                            string email = JsonHelper.GetString(item, "email");
                            string rt = JsonHelper.GetString(item, "refresh_token");
                            string idTok = JsonHelper.GetString(item, "id_token");
                            string ws = JsonHelper.GetString(item, "chatgpt_account_id");
                            string accId = JsonHelper.GetString(item, "account_id");
                            if (string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(idTok))
                            {
                                email = JsonHelper.GetString(JsonHelper.DecodeJwtPayload(idTok), "email");
                            }
                            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(rt)) continue;
                            StoredAccount sa = new StoredAccount();
                            sa.AccountId = string.IsNullOrEmpty(accId) ? Guid.NewGuid().ToString("N") : accId;
                            sa.ChatGptAccountId = ws ?? ExtractChatGptAccountId(idTok);
                            sa.Email = email.Trim();
                            sa.RefreshToken = rt.Trim();
                            sa.IdToken = idTok;
                            sa.AuthenticatedAtUnix = JsonHelper.GetLong(item, "authenticated_at");
                            if (sa.AuthenticatedAtUnix <= 0) sa.AuthenticatedAtUnix = NowUnix();
                            long updatedMs = JsonHelper.GetLong(item, "token_updated_at_ms");
                            if (updatedMs > 0)
                            {
                                DateTime dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(updatedMs);
                                sa.LastRefreshIso = dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
                            }
                            UpsertLocked(sa);
                            migrated = true;
                        }
                    }
                }
            }
            catch
            {
            }

            // 按 1号~6号默认别名顺序排序（如果匹配）
            try
            {
                WidgetConfig wc = WidgetConfig.Load();
                accounts.Sort(delegate(StoredAccount a, StoredAccount b)
                {
                    string aa = wc.AliasFor(a.Email) ?? a.Email ?? "";
                    string bb = wc.AliasFor(b.Email) ?? b.Email ?? "";
                    return string.Compare(aa, bb, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch
            {
            }

            if (migrated) SaveLocked();
        }

        private void UpsertLocked(StoredAccount incoming)
        {
            int idx = accounts.FindIndex(a => string.Equals(a.Email, incoming.Email, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                StoredAccount cur = accounts[idx];
                if (!string.IsNullOrEmpty(incoming.AccountId)) cur.AccountId = incoming.AccountId;
                if (!string.IsNullOrEmpty(incoming.ChatGptAccountId)) cur.ChatGptAccountId = incoming.ChatGptAccountId;
                if (!string.IsNullOrEmpty(incoming.AccessToken))
                {
                    cur.AccessToken = incoming.AccessToken;
                    cur.TokenExpiresUtcTicks = incoming.TokenExpiresUtcTicks;
                }
                if (!string.IsNullOrEmpty(incoming.RefreshToken)) cur.RefreshToken = incoming.RefreshToken;
                if (!string.IsNullOrEmpty(incoming.IdToken)) cur.IdToken = incoming.IdToken;
                if (!string.IsNullOrEmpty(incoming.LastRefreshIso)) cur.LastRefreshIso = incoming.LastRefreshIso;
                if (!string.IsNullOrEmpty(incoming.Plan)) cur.Plan = incoming.Plan;
                if (incoming.AuthenticatedAtUnix > 0) cur.AuthenticatedAtUnix = incoming.AuthenticatedAtUnix;
            }
            else
            {
                if (string.IsNullOrEmpty(incoming.AccountId)) incoming.AccountId = Guid.NewGuid().ToString("N");
                if (incoming.AuthenticatedAtUnix <= 0) incoming.AuthenticatedAtUnix = NowUnix();
                accounts.Add(Clone(incoming));
            }
        }

        private void LoadLocked()
        {
            accounts.Clear();
            try
            {
                string path = StorePath;
                if (!File.Exists(path)) return;
                byte[] encrypted = File.ReadAllBytes(path);
                byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                string json = Encoding.UTF8.GetString(plain);
                StoredAccount[] arr = JsonHelper.CreateSerializer().Deserialize<StoredAccount[]>(json);
                if (arr != null)
                {
                    foreach (StoredAccount a in arr)
                    {
                        if (a != null && !string.IsNullOrEmpty(a.Email)) accounts.Add(a);
                    }
                }
            }
            catch
            {
            }
        }

        private void SaveLocked()
        {
            try
            {
                string json = JsonHelper.Serialize(accounts.ToArray());
                byte[] encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);
                string path = StorePath;
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, encrypted);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch
            {
            }
        }

        private static StoredAccount Clone(StoredAccount a)
        {
            return new StoredAccount
            {
                AccountId = a.AccountId,
                ChatGptAccountId = a.ChatGptAccountId,
                Email = a.Email,
                AccessToken = a.AccessToken,
                RefreshToken = a.RefreshToken,
                IdToken = a.IdToken,
                TokenExpiresUtcTicks = a.TokenExpiresUtcTicks,
                LastRefreshIso = a.LastRefreshIso,
                AuthenticatedAtUnix = a.AuthenticatedAtUnix,
                Plan = a.Plan
            };
        }

        private static Dictionary<string, object> ReadAuthJsonFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    text = sr.ReadToEnd();
                }
                return JsonHelper.ParseObject(text);
            }
            catch
            {
                return null;
            }
        }

        private static StoredAccount ParseAuthJson(Dictionary<string, object> root)
        {
            Dictionary<string, object> tokens = JsonHelper.GetDict(root, "tokens");
            if (tokens == null) return null;
            string access = JsonHelper.GetString(tokens, "access_token");
            string refresh = JsonHelper.GetString(tokens, "refresh_token");
            string idToken = JsonHelper.GetString(tokens, "id_token");
            string ws = JsonHelper.GetString(tokens, "account_id");
            string email = null;
            if (!string.IsNullOrEmpty(idToken))
            {
                Dictionary<string, object> claims = JsonHelper.DecodeJwtPayload(idToken);
                email = JsonHelper.GetString(claims, "email");
                if (string.IsNullOrEmpty(ws)) ws = ExtractChatGptAccountId(idToken);
            }
            if (string.IsNullOrEmpty(ws)) ws = ExtractChatGptAccountId(access);
            StoredAccount acc = new StoredAccount();
            acc.AccountId = Guid.NewGuid().ToString("N");
            acc.Email = email != null ? email.Trim() : null;
            acc.ChatGptAccountId = ws;
            acc.AccessToken = access;
            acc.RefreshToken = refresh;
            acc.IdToken = idToken;
            acc.LastRefreshIso = JsonHelper.GetString(root, "last_refresh");
            acc.TokenExpiresUtcTicks = ParseJwtExpUtc(access).Ticks;
            acc.AuthenticatedAtUnix = NowUnix();
            return acc;
        }

        public static string ExtractChatGptAccountId(string jwt)
        {
            Dictionary<string, object> claims = JsonHelper.DecodeJwtPayload(jwt);
            if (claims == null) return null;
            string direct = JsonHelper.GetString(claims, "chatgpt_account_id");
            if (!string.IsNullOrEmpty(direct)) return direct;
            Dictionary<string, object> authClaim = JsonHelper.GetDict(claims, "https://api.openai.com/auth");
            if (authClaim != null)
            {
                return JsonHelper.GetString(authClaim, "chatgpt_account_id");
            }
            return null;
        }

        public static DateTime ParseJwtExpUtc(string jwt)
        {
            Dictionary<string, object> claims = JsonHelper.DecodeJwtPayload(jwt);
            if (claims != null)
            {
                long exp = JsonHelper.GetLong(claims, "exp");
                if (exp > 0)
                {
                    return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(exp);
                }
            }
            return DateTime.UtcNow.AddHours(1);
        }

        private static DateTime ParseIsoUtc(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return DateTime.MinValue;
            DateTime dt;
            if (DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                return dt;
            return DateTime.MinValue;
        }
    }

    internal static class CodexOAuthClient
    {
        private const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
        private const string AuthorizeEndpoint = "https://auth.openai.com/oauth/authorize";
        private const string TokenEndpoint = "https://auth.openai.com/oauth/token";
        private const string RedirectUri = "http://localhost:1455/auth/callback";
        private const string Originator = "codex_cli_rs";

        static CodexOAuthClient()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            try { ServicePointManager.DefaultConnectionLimit = 16; } catch { }
        }

        public static string EnsureFreshAccessToken(CodexAccountStore store, StoredAccount acc, bool forceRefresh)
        {
            if (acc == null) return "账号为空";
            DateTime exp = acc.TokenExpiresUtcTicks > 0 ? new DateTime(acc.TokenExpiresUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
            bool valid = !forceRefresh && !string.IsNullOrEmpty(acc.AccessToken) && exp > DateTime.UtcNow.AddMinutes(2);
            if (valid) return null;
            if (string.IsNullOrEmpty(acc.RefreshToken)) return "缺少 refresh_token，请在设置中重新登录";

            string form =
                "grant_type=refresh_token" +
                "&refresh_token=" + Uri.EscapeDataString(acc.RefreshToken) +
                "&client_id=" + Uri.EscapeDataString(ClientId) +
                "&scope=" + Uri.EscapeDataString("openid profile email");

            string body;
            int status;
            string err = PostForm(TokenEndpoint, form, out body, out status);
            if (err != null) return err;
            if (status < 200 || status >= 300)
            {
                return "刷新令牌失败 (HTTP " + status + ")";
            }

            Dictionary<string, object> root = JsonHelper.ParseObject(body);
            string newAccess = JsonHelper.GetString(root, "access_token");
            if (string.IsNullOrEmpty(newAccess)) return "刷新响应缺少 access_token";

            acc.AccessToken = newAccess;
            long expiresIn = JsonHelper.GetLong(root, "expires_in");
            DateTime newExp = CodexAccountStore.ParseJwtExpUtc(newAccess);
            if (expiresIn > 0 && newExp <= DateTime.UtcNow.AddMinutes(5))
            {
                newExp = DateTime.UtcNow.AddSeconds(expiresIn);
            }
            acc.TokenExpiresUtcTicks = newExp.Ticks;
            acc.LastRefreshIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

            string newRefresh = JsonHelper.GetString(root, "refresh_token");
            if (!string.IsNullOrEmpty(newRefresh)) acc.RefreshToken = newRefresh;
            string newId = JsonHelper.GetString(root, "id_token");
            if (!string.IsNullOrEmpty(newId))
            {
                acc.IdToken = newId;
                if (string.IsNullOrEmpty(acc.ChatGptAccountId))
                    acc.ChatGptAccountId = CodexAccountStore.ExtractChatGptAccountId(newId);
            }
            if (string.IsNullOrEmpty(acc.ChatGptAccountId))
                acc.ChatGptAccountId = CodexAccountStore.ExtractChatGptAccountId(newAccess);

            store.AddOrUpdateAccount(acc);
            return null;
        }

        public static StoredAccount LoginWithBrowser(Action<string> onStatus, ManualResetEvent cancelEvent, out string error)
        {
            error = null;
            HttpListener listener = new HttpListener();
            try
            {
                listener.Prefixes.Add("http://localhost:1455/auth/callback/");
                listener.Start();
            }
            catch (Exception ex)
            {
                error = "无法监听 localhost:1455（可能正有其他 Codex 登录在进行）：" + ex.Message;
                return null;
            }

            try
            {
                string verifier = RandomBase64Url(32);
                string challenge = Base64UrlSha256(verifier);
                string state = RandomBase64Url(24);
                string url = AuthorizeEndpoint +
                    "?response_type=code" +
                    "&client_id=" + Uri.EscapeDataString(ClientId) +
                    "&redirect_uri=" + Uri.EscapeDataString(RedirectUri) +
                    "&scope=" + Uri.EscapeDataString("openid profile email offline_access api.connectors.read api.connectors.invoke") +
                    "&code_challenge=" + Uri.EscapeDataString(challenge) +
                    "&code_challenge_method=S256" +
                    "&state=" + Uri.EscapeDataString(state) +
                    "&id_token_add_organizations=true" +
                    "&codex_cli_simplified_flow=true" +
                    "&originator=" + Uri.EscapeDataString(Originator);

                if (onStatus != null) onStatus("正在打开浏览器进行 OpenAI 授权…");
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                string authCode = null;
                DateTime deadline = DateTime.Now.AddMinutes(5);
                IAsyncResult ar = listener.BeginGetContext(null, null);
                while (DateTime.Now < deadline)
                {
                    if (cancelEvent != null && cancelEvent.WaitOne(0))
                    {
                        error = "已取消登录";
                        return null;
                    }
                    if (!ar.AsyncWaitHandle.WaitOne(200)) continue;
                    HttpListenerContext ctx = listener.EndGetContext(ar);
                    string qState = ctx.Request.QueryString["state"];
                    string qCode = ctx.Request.QueryString["code"];
                    string qErr = ctx.Request.QueryString["error"];

                    string html;
                    int statusCode = 200;
                    if (qState != state)
                    {
                        statusCode = 400;
                        html = "<html><meta charset='utf-8'><body><h3>授权参数无效，请关闭此页并重试。</h3></body></html>";
                        WriteHtml(ctx.Response, statusCode, html);
                        ar = listener.BeginGetContext(null, null);
                        continue;
                    }
                    if (!string.IsNullOrEmpty(qErr))
                    {
                        html = "<html><meta charset='utf-8'><body><h3>授权被拒绝，请返回看板重试。</h3></body></html>";
                        WriteHtml(ctx.Response, 200, html);
                        error = "浏览器授权被拒绝：" + qErr;
                        return null;
                    }
                    if (!string.IsNullOrEmpty(qCode))
                    {
                        authCode = qCode;
                        html = "<html><meta charset='utf-8'><body><h3>授权成功！请关闭此窗口并返回 CodexQuotaAutopilot。</h3></body></html>";
                        WriteHtml(ctx.Response, 200, html);
                        break;
                    }
                    WriteHtml(ctx.Response, 400, "<html><meta charset='utf-8'><body><h3>缺少授权码。</h3></body></html>");
                    ar = listener.BeginGetContext(null, null);
                }

                if (string.IsNullOrEmpty(authCode))
                {
                    error = "等待浏览器授权超时（5 分钟）。";
                    return null;
                }

                if (onStatus != null) onStatus("正在交换登录令牌…");
                string form =
                    "grant_type=authorization_code" +
                    "&code=" + Uri.EscapeDataString(authCode) +
                    "&redirect_uri=" + Uri.EscapeDataString(RedirectUri) +
                    "&client_id=" + Uri.EscapeDataString(ClientId) +
                    "&code_verifier=" + Uri.EscapeDataString(verifier);

                string body;
                int status;
                string err = PostForm(TokenEndpoint, form, out body, out status);
                if (err != null) { error = err; return null; }
                if (status < 200 || status >= 300)
                {
                    error = "交换令牌失败 (HTTP " + status + ")";
                    return null;
                }

                Dictionary<string, object> root = JsonHelper.ParseObject(body);
                string access = JsonHelper.GetString(root, "access_token");
                string refresh = JsonHelper.GetString(root, "refresh_token");
                string idToken = JsonHelper.GetString(root, "id_token");
                if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh))
                {
                    error = "登录响应缺少必要令牌。";
                    return null;
                }
                string email = JsonHelper.GetString(JsonHelper.DecodeJwtPayload(idToken), "email");
                string ws = CodexAccountStore.ExtractChatGptAccountId(idToken) ?? CodexAccountStore.ExtractChatGptAccountId(access);
                if (string.IsNullOrEmpty(email))
                {
                    error = "无法从 id_token 读取邮箱地址。";
                    return null;
                }

                StoredAccount acc = new StoredAccount();
                acc.AccountId = Guid.NewGuid().ToString("N");
                acc.Email = email.Trim();
                acc.ChatGptAccountId = ws;
                acc.AccessToken = access;
                acc.RefreshToken = refresh;
                acc.IdToken = idToken;
                acc.TokenExpiresUtcTicks = CodexAccountStore.ParseJwtExpUtc(access).Ticks;
                acc.LastRefreshIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
                acc.AuthenticatedAtUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                return acc;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
            finally
            {
                try { listener.Stop(); } catch { }
                try { listener.Close(); } catch { }
            }
        }

        private static void WriteHtml(HttpListenerResponse resp, int statusCode, string html)
        {
            try
            {
                resp.StatusCode = statusCode;
                resp.ContentType = "text/html; charset=utf-8";
                resp.Headers["Cache-Control"] = "no-store";
                byte[] buf = Encoding.UTF8.GetBytes(html);
                resp.ContentLength64 = buf.Length;
                resp.OutputStream.Write(buf, 0, buf.Length);
                resp.OutputStream.Close();
            }
            catch
            {
            }
        }

        private static string PostForm(string url, string formBody, out string body, out int status)
        {
            body = "";
            status = 0;
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(formBody);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/x-www-form-urlencoded";
                req.UserAgent = "codex-cli";
                req.Accept = "application/json";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.ContentLength = data.Length;
                using (Stream st = req.GetRequestStream())
                {
                    st.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    status = (int)resp.StatusCode;
                    body = sr.ReadToEnd();
                }
                return null;
            }
            catch (WebException ex)
            {
                HttpWebResponse resp = ex.Response as HttpWebResponse;
                if (resp != null)
                {
                    status = (int)resp.StatusCode;
                    try
                    {
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            body = sr.ReadToEnd();
                    }
                    catch { }
                    try { resp.Close(); } catch { }
                    return null;
                }
                return "网络错误：" + ex.Message;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static string RandomBase64Url(int bytes)
        {
            byte[] buf = new byte[bytes];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(buf);
            }
            return ToBase64Url(buf);
        }

        private static string Base64UrlSha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToBase64Url(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
            }
        }

        private static string ToBase64Url(byte[] buf)
        {
            return Convert.ToBase64String(buf).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    internal static class CodexQuotaClient
    {
        private const string UsageEndpoint = "https://chatgpt.com/backend-api/wham/usage";

        static CodexQuotaClient()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        }

        public static ReadResult FetchAll(CodexAccountStore store)
        {
            ReadResult result = new ReadResult();
            store.SyncFromLiveAuth();
            List<StoredAccount> stored = store.Snapshot();
            if (stored.Count == 0)
            {
                result.Error = "尚未添加 Codex 账号。请点击右下角「设置」导入当前登录或浏览器登录。";
                return result;
            }

            string liveWs;
            string liveEmail = store.GetCurrentLiveEmail(out liveWs);

            AccountData[] items = new AccountData[stored.Count];
            List<Thread> threads = new List<Thread>(stored.Count);

            for (int i = 0; i < stored.Count; i++)
            {
                int idx = i;
                StoredAccount acc = stored[i];
                Thread t = new Thread(delegate()
                {
                    AccountData data = FetchOne(store, acc);
                    data.IsCurrent = !string.IsNullOrEmpty(liveEmail) &&
                        string.Equals(data.Email, liveEmail, StringComparison.OrdinalIgnoreCase);
                    items[idx] = data;
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }

            foreach (Thread t in threads)
            {
                try { t.Join(25000); } catch { }
            }

            for (int i = 0; i < stored.Count; i++)
            {
                if (items[i] != null)
                {
                    result.Accounts.Add(items[i]);
                    if ((items[i].FiveHour != null && items[i].FiveHour.HasData) ||
                        (items[i].Weekly != null && items[i].Weekly.HasData))
                    {
                        result.HasQuota = true;
                    }
                }
                else
                {
                    AccountData fallback = new AccountData();
                    fallback.Email = stored[i].Email;
                    fallback.Plan = stored[i].Plan;
                    fallback.Error = "查询超时";
                    fallback.IsCurrent = !string.IsNullOrEmpty(liveEmail) &&
                        string.Equals(fallback.Email, liveEmail, StringComparison.OrdinalIgnoreCase);
                    result.Accounts.Add(fallback);
                }
            }

            return result;
        }

        private static AccountData FetchOne(CodexAccountStore store, StoredAccount acc)
        {
            AccountData data = new AccountData();
            data.AccountId = acc.AccountId;
            data.ChatGptAccountId = acc.ChatGptAccountId;
            data.Email = acc.Email;
            data.Plan = acc.Plan;

            string tokenErr = CodexOAuthClient.EnsureFreshAccessToken(store, acc, false);
            if (string.IsNullOrEmpty(acc.AccessToken))
            {
                data.Error = tokenErr ?? "缺少令牌";
                return data;
            }

            string body;
            int status;
            string reqErr = GetUsage(acc.AccessToken, acc.ChatGptAccountId, out body, out status);
            if ((status == 401 || status == 403) && !string.IsNullOrEmpty(acc.RefreshToken))
            {
                tokenErr = CodexOAuthClient.EnsureFreshAccessToken(store, acc, true);
                if (tokenErr == null && !string.IsNullOrEmpty(acc.AccessToken))
                {
                    reqErr = GetUsage(acc.AccessToken, acc.ChatGptAccountId, out body, out status);
                }
            }

            if (reqErr != null)
            {
                data.Error = reqErr;
                return data;
            }
            if (status < 200 || status >= 300)
            {
                data.Error = "接口返回 HTTP " + status;
                return data;
            }

            ParseUsageResponse(body, data);
            if (!string.IsNullOrEmpty(data.Plan) && data.Plan != acc.Plan)
            {
                acc.Plan = data.Plan;
                store.AddOrUpdateAccount(acc);
            }
            return data;
        }

        private static string GetUsage(string accessToken, string accountId, out string body, out int status)
        {
            body = "";
            status = 0;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(UsageEndpoint);
                req.Method = "GET";
                req.Timeout = 12000;
                req.ReadWriteTimeout = 12000;
                req.UserAgent = "codex-cli";
                req.Accept = "application/json";
                req.Headers["Authorization"] = "Bearer " + accessToken;
                if (!string.IsNullOrEmpty(accountId))
                {
                    req.Headers["ChatGPT-Account-Id"] = accountId;
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    status = (int)resp.StatusCode;
                    body = sr.ReadToEnd();
                }
                return null;
            }
            catch (WebException ex)
            {
                HttpWebResponse resp = ex.Response as HttpWebResponse;
                if (resp != null)
                {
                    status = (int)resp.StatusCode;
                    try { resp.Close(); } catch { }
                    return null;
                }
                return "网络错误";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static void ParseUsageResponse(string body, AccountData data)
        {
            Dictionary<string, object> root = JsonHelper.ParseObject(body);
            if (root == null)
            {
                data.Error = "响应解析失败";
                return;
            }

            string planType = JsonHelper.GetString(root, "plan_type");
            string planLabel = MapPlanLabel(planType);
            if (!string.IsNullOrEmpty(planLabel)) data.Plan = planLabel;

            Dictionary<string, object> rl = JsonHelper.GetDict(root, "rate_limit");
            if (rl == null)
            {
                data.Error = "无额度数据";
                return;
            }

            bool hasAllowed = JsonHelper.HasKey(rl, "allowed");
            bool allowed = !hasAllowed || JsonHelper.GetBool(rl, "allowed");
            bool limitReached = JsonHelper.GetBool(rl, "limit_reached");
            long nowUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

            Dictionary<string, object> primary = JsonHelper.GetDict(rl, "primary_window");
            Dictionary<string, object> secondary = JsonHelper.GetDict(rl, "secondary_window");
            Dictionary<string, object>[] windows = new Dictionary<string, object>[] { primary, secondary };

            foreach (Dictionary<string, object> w in windows)
            {
                if (w == null) continue;
                long secs = JsonHelper.GetLong(w, "limit_window_seconds");
                TierData tier = ParseWindow(w, nowUnix);
                if (secs == 18000 || (secs > 0 && secs <= 21600))
                {
                    data.FiveHour = tier;
                }
                else if (secs >= 518400 && secs <= 691200)
                {
                    data.Weekly = tier;
                }
            }

            // 兼容未知 limit_window_seconds 的极少数情况
            if (!data.FiveHour.HasData && primary != null && JsonHelper.GetLong(primary, "limit_window_seconds") == 0)
            {
                data.FiveHour = ParseWindow(primary, nowUnix);
            }
            if (!data.Weekly.HasData && secondary != null && JsonHelper.GetLong(secondary, "limit_window_seconds") == 0)
            {
                data.Weekly = ParseWindow(secondary, nowUnix);
            }

            if (data.Weekly.HasData && (data.Weekly.Used >= 99.9 || data.Weekly.Remaining <= 0.1))
            {
                data.Weekly.Exhausted = true;
            }
            if (data.FiveHour.HasData)
            {
                bool weeklyDone = data.Weekly.HasData && data.Weekly.Used >= 99.9;
                if (data.FiveHour.Used >= 99.9 || data.FiveHour.Remaining <= 0.1 || (limitReached && !allowed && !weeklyDone))
                {
                    data.FiveHour.Exhausted = true;
                    if (limitReached && !allowed && !weeklyDone && data.FiveHour.Used < 99.9)
                    {
                        data.FiveHour.Used = 100;
                        data.FiveHour.Remaining = 0;
                    }
                }
            }
        }

        private static TierData ParseWindow(Dictionary<string, object> w, long nowUnix)
        {
            TierData t = new TierData();
            long resetUnix = JsonHelper.GetLong(w, "reset_at");
            if (resetUnix <= 0)
            {
                long after = JsonHelper.GetLong(w, "reset_after_seconds");
                if (after > 0) resetUnix = nowUnix + after;
            }

            // 窗口已过重置时间，避免展示上一周期的过期已用百分比
            if (resetUnix > 0 && resetUnix <= nowUnix)
            {
                t.HasData = true;
                t.Used = 0;
                t.Remaining = 100;
                t.Exhausted = false;
                t.ResetAt = null;
                return t;
            }

            if (JsonHelper.HasKey(w, "used_percent"))
            {
                double used = JsonHelper.GetDouble(w, "used_percent");
                if (used < 0) used = 0;
                if (used > 100) used = 100;
                t.Used = used;
                t.Remaining = Math.Max(0, 100.0 - used);
                t.HasData = true;
                t.Exhausted = (used >= 99.9 || t.Remaining <= 0.1);
            }

            if (resetUnix > 0)
            {
                t.ResetAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(resetUnix).ToLocalTime();
            }
            return t;
        }

        private static string MapPlanLabel(string planType)
        {
            if (string.IsNullOrEmpty(planType)) return null;
            string p = planType.Trim().ToLowerInvariant();
            switch (p)
            {
                case "unknown": return null;
                case "free": return "Free";
                case "go": return "Go";
                case "plus": return "Plus";
                case "prolite": return "Pro 100";
                case "pro": return "Pro 200";
                case "promax": return "Pro 500";
                case "team":
                case "self_serve_business_usage_based": return "Business";
                case "self_serve_business_prolite": return "Business Premium";
                case "edu": return "Edu";
                case "edu_plus": return "Edu Plus";
                case "edu_pro": return "Edu Pro";
                default:
                    if (p == "business" || p == "ent26" || p.StartsWith("enterprise")) return "Enterprise";
                    return char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p.Substring(1) : "");
            }
        }
    }
}
