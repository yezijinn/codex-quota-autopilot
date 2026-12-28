using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace CodexQuotaAutopilot
{
    internal sealed class CodexAccountStore
    {
        private readonly object syncLock = new object();
        private readonly object refreshLocksGuard = new object();
        private readonly Dictionary<string, object> refreshLocks = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly List<StoredAccount> accounts = new List<StoredAccount>();
        private bool loaded;

        private readonly string customStorePath;
        private readonly string customAuthPath;

        public CodexAccountStore()
        {
        }

        public CodexAccountStore(string storePath, string authPath)
        {
            customStorePath = storePath;
            customAuthPath = authPath;
        }

        private string StorePath
        {
            get { return !string.IsNullOrEmpty(customStorePath) ? customStorePath : Path.Combine(AppPaths.DataDir, "accounts.dat"); }
        }

        private string AuthPath
        {
            get { return !string.IsNullOrEmpty(customAuthPath) ? customAuthPath : AppPaths.CodexAuthPath; }
        }

        private static long NowUnix()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        public static bool IsCcSwitchRunning()
        {
            Process[] ps = null;
            try
            {
                ps = Process.GetProcessesByName("cc-switch");
                return ps.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (ps != null)
                {
                    foreach (Process p in ps)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        public object GetRefreshLock(string accountId)
        {
            string key = string.IsNullOrEmpty(accountId) ? "__global__" : accountId;
            lock (refreshLocksGuard)
            {
                object lk;
                if (!refreshLocks.TryGetValue(key, out lk))
                {
                    lk = new object();
                    refreshLocks[key] = lk;
                }
                return lk;
            }
        }

        public void EnsureLoaded()
        {
            lock (syncLock)
            {
                if (loaded) return;
                loaded = true;
                LoadLocked();
                if (accounts.Count == 0 && string.IsNullOrEmpty(customStorePath))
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

        public StoredAccount FindById(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return null;
            EnsureLoaded();
            lock (syncLock)
            {
                foreach (StoredAccount a in accounts)
                {
                    if (string.Equals(a.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                        return Clone(a);
                }
                return null;
            }
        }

        public StoredAccount FindByIdOrEmail(string idOrEmail)
        {
            if (string.IsNullOrEmpty(idOrEmail)) return null;
            EnsureLoaded();
            lock (syncLock)
            {
                foreach (StoredAccount a in accounts)
                {
                    if (string.Equals(a.AccountId, idOrEmail, StringComparison.OrdinalIgnoreCase))
                        return Clone(a);
                }
                foreach (StoredAccount a in accounts)
                {
                    if (string.Equals(a.Email, idOrEmail, StringComparison.OrdinalIgnoreCase))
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

        public bool TryAdoptNewerLiveAuthForAccount(StoredAccount target, out StoredAccount updated)
        {
            updated = null;
            if (target == null) return false;
            EnsureLoaded();
            lock (syncLock)
            {
                Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
                if (root == null) return false;
                StoredAccount live = ParseAuthJson(root);
                if (live == null || string.IsNullOrEmpty(live.Email)) return false;

                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, target.AccountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return false;
                StoredAccount existing = accounts[idx];
                if (!MatchesAccount(existing, live.Email, live.ChatGptAccountId)) return false;

                DateTime liveRefresh = ParseIsoUtc(live.LastRefreshIso);
                DateTime existingRefresh = ParseIsoUtc(existing.LastRefreshIso);
                bool changed = false;

                if (liveRefresh > existingRefresh && !string.IsNullOrEmpty(live.RefreshToken))
                {
                    if (live.RefreshToken != existing.RefreshToken)
                    {
                        existing.RefreshToken = live.RefreshToken;
                        existing.NeedsReauth = false;
                        existing.ReauthReason = null;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(live.AccessToken) && live.AccessToken != existing.AccessToken)
                    {
                        existing.AccessToken = live.AccessToken;
                        existing.TokenExpiresUtcTicks = live.TokenExpiresUtcTicks;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(live.IdToken) && live.IdToken != existing.IdToken)
                    {
                        existing.IdToken = live.IdToken;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(live.LastRefreshIso))
                    {
                        existing.LastRefreshIso = live.LastRefreshIso;
                        changed = true;
                    }
                }
                if (changed) SaveLocked();
                updated = Clone(existing);
                return changed;
            }
        }

        public StoredAccount TryAdoptDifferentLiveRefreshTokenOnReject(StoredAccount target, string rejectedRefreshToken)
        {
            if (target == null) return null;
            EnsureLoaded();
            lock (syncLock)
            {
                Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
                if (root == null) return null;
                StoredAccount live = ParseAuthJson(root);
                if (live == null || string.IsNullOrEmpty(live.RefreshToken)) return null;

                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, target.AccountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return null;
                StoredAccount existing = accounts[idx];
                if (!MatchesAccount(existing, live.Email, live.ChatGptAccountId)) return null;

                if (string.Equals(live.RefreshToken.Trim(), (rejectedRefreshToken ?? "").Trim(), StringComparison.Ordinal))
                    return null;

                existing.RefreshToken = live.RefreshToken.Trim();
                if (!string.IsNullOrEmpty(live.AccessToken))
                {
                    existing.AccessToken = live.AccessToken;
                    existing.TokenExpiresUtcTicks = live.TokenExpiresUtcTicks;
                }
                if (!string.IsNullOrEmpty(live.IdToken)) existing.IdToken = live.IdToken;
                DateTime nowUtc = DateTime.UtcNow;
                DateTime liveRefresh = ParseIsoUtc(live.LastRefreshIso);
                existing.LastRefreshIso = (liveRefresh > DateTime.MinValue ? liveRefresh : nowUtc)
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
                existing.NeedsReauth = false;
                existing.ReauthReason = null;
                SaveLocked();
                return Clone(existing);
            }
        }

        public string GetCurrentLiveEmail(out string liveChatGptAccountId)
        {
            liveChatGptAccountId = null;
            Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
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

        public string AddOrUpdateAccount(StoredAccount incoming)
        {
            if (incoming == null) return null;
            EnsureLoaded();
            string finalId;
            lock (syncLock)
            {
                finalId = UpsertLocked(incoming);
                SaveLocked();
            }
            if (!string.IsNullOrEmpty(finalId)) CodexQuotaClient.ClearAccountState(finalId);
            return finalId;
        }

        public string ReplaceAccountTokens(string targetAccountId, StoredAccount fresh)
        {
            if (string.IsNullOrEmpty(targetAccountId) || fresh == null) return "参数无效。";
            EnsureLoaded();
            StoredAccount snapshotAfter = null;
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, targetAccountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return "未找到目标账号。";
                StoredAccount existing = accounts[idx];
                if (!string.IsNullOrEmpty(existing.Email) && !string.IsNullOrEmpty(fresh.Email)
                    && !string.Equals(existing.Email, fresh.Email, StringComparison.OrdinalIgnoreCase))
                {
                    return "重新登录的邮箱（" + fresh.Email + "）与目标账号（" + existing.Email + "）不一致，原账号保持不变。";
                }
                if (!string.IsNullOrEmpty(existing.ChatGptAccountId) && !string.IsNullOrEmpty(fresh.ChatGptAccountId)
                    && !string.Equals(existing.ChatGptAccountId, fresh.ChatGptAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    return "重新登录的 Workspace 与目标账号不一致，原账号保持不变。";
                }
                existing.AccessToken = fresh.AccessToken;
                existing.RefreshToken = fresh.RefreshToken;
                if (!string.IsNullOrEmpty(fresh.IdToken)) existing.IdToken = fresh.IdToken;
                if (!string.IsNullOrEmpty(fresh.ChatGptAccountId)) existing.ChatGptAccountId = fresh.ChatGptAccountId;
                if (!string.IsNullOrEmpty(fresh.Plan)) existing.Plan = fresh.Plan;
                existing.TokenExpiresUtcTicks = fresh.TokenExpiresUtcTicks;
                existing.LastRefreshIso = fresh.LastRefreshIso;
                existing.NeedsReauth = false;
                existing.ReauthReason = null;
                existing.LastAuthFailureUtcTicks = 0;
                SaveLocked();
                snapshotAfter = Clone(existing);
            }
            CodexQuotaClient.ClearAccountState(targetAccountId);
            // 若 ~/.codex/auth.json 当前正好是该账号，同步把新令牌写回磁盘，避免留着旧的失效令牌
            try
            {
                Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
                StoredAccount live = root != null ? ParseAuthJson(root) : null;
                if (live != null && snapshotAfter != null && MatchesAccount(snapshotAfter, live.Email, live.ChatGptAccountId))
                {
                    WriteAuthJsonAtomic(snapshotAfter, AuthPath);
                }
            }
            catch { }
            return null;
        }

        public void MarkNeedsReauth(string accountId, string reason)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            EnsureLoaded();
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return;
                accounts[idx].NeedsReauth = true;
                accounts[idx].ReauthReason = string.IsNullOrEmpty(reason) ? "登录已失效，请在设置中重新登录" : reason;
                accounts[idx].AccessToken = null;
                accounts[idx].TokenExpiresUtcTicks = 0;
                accounts[idx].LastAuthFailureUtcTicks = DateTime.UtcNow.Ticks;
                SaveLocked();
            }
        }

        public void ClearNeedsReauth(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            EnsureLoaded();
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return;
                if (accounts[idx].NeedsReauth || !string.IsNullOrEmpty(accounts[idx].ReauthReason))
                {
                    accounts[idx].NeedsReauth = false;
                    accounts[idx].ReauthReason = null;
                    accounts[idx].LastAuthFailureUtcTicks = 0;
                    SaveLocked();
                }
            }
        }

        public void ShareRotatedRefreshToken(StoredAccount refreshed, string previousRefreshToken)
        {
            if (refreshed == null || string.IsNullOrEmpty(refreshed.RefreshToken) || string.IsNullOrEmpty(previousRefreshToken))
                return;
            if (string.Equals(refreshed.RefreshToken, previousRefreshToken, StringComparison.Ordinal))
                return;
            EnsureLoaded();
            lock (syncLock)
            {
                bool changed = false;
                foreach (StoredAccount a in accounts)
                {
                    if (string.Equals(a.AccountId, refreshed.AccountId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(a.Email, refreshed.Email, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals((a.RefreshToken ?? "").Trim(), previousRefreshToken.Trim(), StringComparison.Ordinal))
                    {
                        a.RefreshToken = refreshed.RefreshToken;
                        a.NeedsReauth = false;
                        a.ReauthReason = null;
                        changed = true;
                    }
                }
                if (changed) SaveLocked();
            }
        }

        public void SyncLiveAuthAfterRefresh(StoredAccount refreshed, string previousRefreshToken)
        {
            if (refreshed == null || string.IsNullOrEmpty(refreshed.AccessToken) || string.IsNullOrEmpty(refreshed.RefreshToken))
                return;
            try
            {
                Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
                if (root == null) return;
                StoredAccount live = ParseAuthJson(root);
                if (live == null || !MatchesAccount(refreshed, live.Email, live.ChatGptAccountId)) return;

                string liveRt = (live.RefreshToken ?? "").Trim();
                string prevRt = (previousRefreshToken ?? "").Trim();
                if (!string.IsNullOrEmpty(prevRt) && liveRt == prevRt)
                {
                    WriteAuthJsonAtomic(refreshed, AuthPath);
                }
            }
            catch
            {
            }
        }

        public bool RemoveAccountById(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return false;
            EnsureLoaded();
            bool removed;
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.AccountId, accountId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return false;
                accounts.RemoveAt(idx);
                SaveLocked();
                removed = true;
            }
            if (removed) CodexQuotaClient.ClearAccountState(accountId);
            return removed;
        }

        public bool RemoveAccount(string email)
        {
            if (string.IsNullOrEmpty(email)) return false;
            EnsureLoaded();
            string removedId = null;
            lock (syncLock)
            {
                int idx = accounts.FindIndex(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) return false;
                removedId = accounts[idx].AccountId;
                accounts.RemoveAt(idx);
                SaveLocked();
            }
            if (!string.IsNullOrEmpty(removedId)) CodexQuotaClient.ClearAccountState(removedId);
            return true;
        }

        public string ImportCurrentAuthJson(out string importedEmail)
        {
            importedEmail = null;
            EnsureLoaded();
            Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
            if (root == null) return "未找到或无法读取 ~/.codex/auth.json。";
            StoredAccount acc = ParseAuthJson(root);
            if (acc == null || (string.IsNullOrEmpty(acc.RefreshToken) && string.IsNullOrEmpty(acc.AccessToken)))
                return "~/.codex/auth.json 中没有有效的 Codex 登录令牌。";
            if (string.IsNullOrEmpty(acc.Email))
                return "无法从 id_token 中解析账号邮箱。";
            acc.NeedsReauth = false;
            acc.ReauthReason = null;
            acc.LastAuthFailureUtcTicks = 0;
            string finalId;
            lock (syncLock)
            {
                finalId = UpsertLocked(acc);
                SaveLocked();
            }
            if (!string.IsNullOrEmpty(finalId)) CodexQuotaClient.ClearAccountState(finalId);
            importedEmail = acc.Email;
            return null;
        }

        public string ActivateAccount(string idOrEmail, bool allowRefresh)
        {
            if (string.IsNullOrEmpty(idOrEmail)) return "目标账号为空。";
            EnsureLoaded();
            // 切换前先同步刚退出账号磁盘上的最新令牌，防止丢失轮换
            SyncFromLiveAuth();

            StoredAccount target = FindByIdOrEmail(idOrEmail);
            if (target == null) return "本地账号库中未找到：" + idOrEmail;
            if (target.NeedsReauth) return "该账号登录已失效，请在设置中点击「重新登录选中账号」。";

            // 仅当 access_token 缺失或即将在 10 分钟内过期时才允许刷新，防止不必要的 token 轮换
            DateTime exp = target.TokenExpiresUtcTicks > 0 ? new DateTime(target.TokenExpiresUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
            bool needRefresh = string.IsNullOrEmpty(target.AccessToken) || exp <= DateTime.UtcNow.AddMinutes(10);
            if (needRefresh && allowRefresh)
            {
                string refreshErr = CodexOAuthClient.EnsureFreshAccessToken(this, target, false, true);
                if (refreshErr != null && string.IsNullOrEmpty(target.AccessToken))
                {
                    return "无法获取该账号的访问令牌：" + refreshErr;
                }
                if (target.NeedsReauth)
                {
                    return "该账号登录已失效，请在设置中重新登录。";
                }
            }
            if (string.IsNullOrEmpty(target.AccessToken))
            {
                return "该账号缺少有效的访问令牌，请关闭冲突工具或重新登录。";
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

            try
            {
                WriteAuthJsonAtomic(target, AuthPath);
                return null;
            }
            catch (Exception ex)
            {
                return "写入 ~/.codex/auth.json 失败：" + ex.Message;
            }
        }

        private static void WriteAuthJsonAtomic(StoredAccount target, string authPath = null)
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
            string targetPath = !string.IsNullOrEmpty(authPath) ? authPath : AppPaths.CodexAuthPath;
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tmp, targetPath, null);
                }
                catch
                {
                    File.Delete(targetPath);
                    File.Move(tmp, targetPath);
                }
            }
            else
            {
                File.Move(tmp, targetPath);
            }
        }

        public static bool MatchesAccount(StoredAccount a, string email, string chatGptAccountId)
        {
            if (a == null || string.IsNullOrEmpty(email)) return false;
            if (!string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(a.ChatGptAccountId) && !string.IsNullOrEmpty(chatGptAccountId))
            {
                return string.Equals(a.ChatGptAccountId, chatGptAccountId, StringComparison.OrdinalIgnoreCase);
            }
            return true;
        }

        private void SyncFromLiveAuthLocked()
        {
            Dictionary<string, object> root = ReadAuthJsonFile(AuthPath);
            if (root == null) return;
            StoredAccount live = ParseAuthJson(root);
            if (live == null || string.IsNullOrEmpty(live.Email)) return;

            // 只同步已托管的同 (Email + Workspace) 账号，绝不静默把临时登录的新账号塞进列表
            int idx = accounts.FindIndex(a => MatchesAccount(a, live.Email, live.ChatGptAccountId));
            if (idx < 0) return;

            StoredAccount existing = accounts[idx];
            bool changed = false;
            DateTime liveRefresh = ParseIsoUtc(live.LastRefreshIso);
            DateTime existingRefresh = ParseIsoUtc(existing.LastRefreshIso);

            if (liveRefresh > existingRefresh)
            {
                if (!string.IsNullOrEmpty(live.RefreshToken) && live.RefreshToken != existing.RefreshToken)
                {
                    existing.RefreshToken = live.RefreshToken;
                    existing.NeedsReauth = false;
                    existing.ReauthReason = null;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(live.AccessToken) && live.AccessToken != existing.AccessToken)
                {
                    existing.AccessToken = live.AccessToken;
                    existing.TokenExpiresUtcTicks = live.TokenExpiresUtcTicks;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(live.IdToken) && live.IdToken != existing.IdToken)
                {
                    existing.IdToken = live.IdToken;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(live.LastRefreshIso))
                {
                    existing.LastRefreshIso = live.LastRefreshIso;
                    changed = true;
                }
            }
            else if (existingRefresh > liveRefresh
                && !existing.NeedsReauth
                && !string.IsNullOrEmpty(existing.RefreshToken)
                && !string.IsNullOrEmpty(existing.AccessToken)
                && !string.IsNullOrEmpty(live.RefreshToken)
                && !string.Equals(existing.RefreshToken, live.RefreshToken, StringComparison.Ordinal))
            {
                // 看板刚完成刷新而磁盘 auth.json 还是旧代：把最新令牌写回磁盘，避免 Codex 拿旧 token 触发 refresh_token_reused
                try { WriteAuthJsonAtomic(existing, AuthPath); } catch { }
            }

            if (string.IsNullOrEmpty(existing.ChatGptAccountId) && !string.IsNullOrEmpty(live.ChatGptAccountId))
            {
                existing.ChatGptAccountId = live.ChatGptAccountId;
                changed = true;
            }
            if (changed) SaveLocked();
        }

        private void MigrateInitialLocked()
        {
            bool migrated = false;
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
            if (migrated) SaveLocked();
        }

        private string UpsertLocked(StoredAccount incoming)
        {
            int idx = -1;
            if (!string.IsNullOrEmpty(incoming.AccountId))
            {
                idx = accounts.FindIndex(a => string.Equals(a.AccountId, incoming.AccountId, StringComparison.OrdinalIgnoreCase));
            }
            if (idx < 0)
            {
                idx = accounts.FindIndex(a => MatchesAccount(a, incoming.Email, incoming.ChatGptAccountId));
            }
            if (idx >= 0)
            {
                StoredAccount cur = accounts[idx];
                // 保留原有 AccountId，确保刷新锁、退避状态与 UI 选中项始终稳定一致
                if (string.IsNullOrEmpty(cur.AccountId))
                    cur.AccountId = !string.IsNullOrEmpty(incoming.AccountId) ? incoming.AccountId : Guid.NewGuid().ToString("N");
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
                cur.NeedsReauth = incoming.NeedsReauth;
                cur.ReauthReason = incoming.ReauthReason;
                cur.LastAuthFailureUtcTicks = incoming.LastAuthFailureUtcTicks;
                return cur.AccountId;
            }
            else
            {
                if (string.IsNullOrEmpty(incoming.AccountId)) incoming.AccountId = Guid.NewGuid().ToString("N");
                if (incoming.AuthenticatedAtUnix <= 0) incoming.AuthenticatedAtUnix = NowUnix();
                accounts.Add(Clone(incoming));
                return incoming.AccountId;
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
                        if (a != null && !string.IsNullOrEmpty(a.Email))
                        {
                            if (string.IsNullOrEmpty(a.AccountId)) a.AccountId = Guid.NewGuid().ToString("N");
                            accounts.Add(a);
                        }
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
                Plan = a.Plan,
                NeedsReauth = a.NeedsReauth,
                ReauthReason = a.ReauthReason,
                LastAuthFailureUtcTicks = a.LastAuthFailureUtcTicks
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
            acc.Plan = ExtractPlanLabel(idToken);
            acc.AuthenticatedAtUnix = NowUnix();
            return acc;
        }

        public static string ExtractPlanLabel(string jwt)
        {
            Dictionary<string, object> claims = JsonHelper.DecodeJwtPayload(jwt);
            if (claims == null) return null;
            Dictionary<string, object> authClaim = JsonHelper.GetDict(claims, "https://api.openai.com/auth");
            string rawPlan = authClaim != null ? JsonHelper.GetString(authClaim, "chatgpt_plan_type") : null;
            if (string.IsNullOrEmpty(rawPlan)) rawPlan = JsonHelper.GetString(claims, "chatgpt_plan_type");
            return CodexQuotaClient.MapPlanLabel(rawPlan);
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
        public const string CliUserAgent = "codex_cli_rs/0.177.3";
        // 跨账号全局串行令牌刷新锁（源自 cc-switch 4.0.64 refresh_with_token_serialized），
        // 杜绝同一 IP 并发调用 /oauth/token 触发风控或频控
        private static readonly object GlobalRefreshNetworkLock = new object();

        static CodexOAuthClient()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            try { ServicePointManager.DefaultConnectionLimit = 8; } catch { }
        }

        private static string ExtractErrorCode(string body)
        {
            Dictionary<string, object> root = JsonHelper.ParseObject(body);
            if (root == null) return "";
            object errObj;
            if (root.TryGetValue("error", out errObj) && errObj != null)
            {
                Dictionary<string, object> errDict = errObj as Dictionary<string, object>;
                if (errDict != null)
                {
                    string c = JsonHelper.GetString(errDict, "code");
                    if (!string.IsNullOrEmpty(c)) return c.Trim().ToLowerInvariant();
                }
                string es = errObj as string;
                if (!string.IsNullOrEmpty(es)) return es.Trim().ToLowerInvariant();
            }
            string topCode = JsonHelper.GetString(root, "code");
            return string.IsNullOrEmpty(topCode) ? "" : topCode.Trim().ToLowerInvariant();
        }

        private static bool IsPermanentRefreshRejection(int status, string errorCode)
        {
            if (status == 401) return true;
            if (errorCode == "invalid_grant"
                || errorCode == "refresh_token_expired"
                || errorCode == "refresh_token_reused"
                || errorCode == "refresh_token_invalidated")
            {
                return true;
            }
            return false;
        }

        private static void CopyFields(StoredAccount dst, StoredAccount src)
        {
            if (dst == null || src == null) return;
            dst.AccessToken = src.AccessToken;
            dst.RefreshToken = src.RefreshToken;
            dst.IdToken = src.IdToken;
            dst.ChatGptAccountId = src.ChatGptAccountId;
            dst.TokenExpiresUtcTicks = src.TokenExpiresUtcTicks;
            dst.LastRefreshIso = src.LastRefreshIso;
            dst.NeedsReauth = src.NeedsReauth;
            dst.ReauthReason = src.ReauthReason;
            dst.LastAuthFailureUtcTicks = src.LastAuthFailureUtcTicks;
        }

        public static string EnsureFreshAccessToken(CodexAccountStore store, StoredAccount acc, bool forceRefresh, bool allowNetworkRefresh)
        {
            if (acc == null) return "账号为空";
            object lk = store.GetRefreshLock(acc.AccountId);
            lock (lk)
            {
                // 进锁后重读最新快照 + 同步磁盘上 Codex 客户端可能刚刚轮换的新代
                StoredAccount latest = store.FindById(acc.AccountId) ?? acc;
                StoredAccount adopted;
                if (store.TryAdoptNewerLiveAuthForAccount(latest, out adopted) && adopted != null)
                {
                    latest = adopted;
                }
                CopyFields(acc, latest);

                if (latest.NeedsReauth)
                {
                    return latest.ReauthReason ?? "登录已失效，请在设置中重新登录";
                }

                DateTime exp = latest.TokenExpiresUtcTicks > 0 ? new DateTime(latest.TokenExpiresUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
                bool valid = !forceRefresh && !string.IsNullOrEmpty(latest.AccessToken) && exp > DateTime.UtcNow.AddMinutes(10);
                if (valid) return null;

                if (!allowNetworkRefresh)
                {
                    return "已暂停自动刷新令牌";
                }
                if (string.IsNullOrEmpty(latest.RefreshToken))
                {
                    store.MarkNeedsReauth(latest.AccountId, "缺少 refresh_token，请在设置中重新登录");
                    acc.NeedsReauth = true;
                    return "缺少 refresh_token，请在设置中重新登录";
                }

                string usedRefresh = latest.RefreshToken.Trim();
                string body;
                int status;
                string err = DoRefreshPost(usedRefresh, out body, out status);
                if (err != null) return err;

                if (status < 200 || status >= 300)
                {
                    string code = ExtractErrorCode(body);
                    if (IsPermanentRefreshRejection(status, code))
                    {
                        // 仅在磁盘上存在同账号且不同的新 refresh_token 时做一次恢复重试
                        StoredAccount recovered = store.TryAdoptDifferentLiveRefreshTokenOnReject(latest, usedRefresh);
                        if (recovered != null && !string.IsNullOrEmpty(recovered.RefreshToken))
                        {
                            usedRefresh = recovered.RefreshToken.Trim();
                            latest = recovered;
                            // 若随新 refresh_token 一并采纳了尚未临期的有效 access_token，直接复用避免额外轮换 RT
                            DateTime recExp = latest.TokenExpiresUtcTicks > 0 ? new DateTime(latest.TokenExpiresUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
                            if (!string.IsNullOrEmpty(latest.AccessToken) && recExp > DateTime.UtcNow.AddMinutes(10))
                            {
                                CopyFields(acc, latest);
                                return null;
                            }
                            err = DoRefreshPost(usedRefresh, out body, out status);
                            if (err != null) return err;
                            if (status < 200 || status >= 300)
                            {
                                string retryCode = ExtractErrorCode(body);
                                if (IsPermanentRefreshRejection(status, retryCode))
                                {
                                    string reason = "登录已失效，请在设置中重新登录";
                                    store.MarkNeedsReauth(latest.AccountId, reason);
                                    acc.NeedsReauth = true;
                                    acc.ReauthReason = reason;
                                    acc.AccessToken = null;
                                    acc.TokenExpiresUtcTicks = 0;
                                    return reason;
                                }
                                return "刷新令牌失败 (HTTP " + status + ")";
                            }
                        }
                        else
                        {
                            string reason = "登录已失效，请在设置中重新登录";
                            store.MarkNeedsReauth(latest.AccountId, reason);
                            acc.NeedsReauth = true;
                            acc.ReauthReason = reason;
                            acc.AccessToken = null;
                            acc.TokenExpiresUtcTicks = 0;
                            return reason;
                        }
                    }
                    else
                    {
                        return "刷新令牌失败 (HTTP " + status + ")";
                    }
                }

                Dictionary<string, object> root = JsonHelper.ParseObject(body);
                string newAccess = JsonHelper.GetString(root, "access_token");
                if (string.IsNullOrEmpty(newAccess)) return "刷新响应缺少 access_token";

                string newId = JsonHelper.GetString(root, "id_token");
                // 拒绝跨 Workspace 刷新覆盖（源自 cc-switch 4.0.64 #11023）：防止把原账号篡改或制造重复账号
                string refreshedWs = CodexAccountStore.ExtractChatGptAccountId(newId) ?? CodexAccountStore.ExtractChatGptAccountId(newAccess);
                if (!string.IsNullOrEmpty(latest.ChatGptAccountId) && !string.IsNullOrEmpty(refreshedWs)
                    && !string.Equals(latest.ChatGptAccountId, refreshedWs, StringComparison.OrdinalIgnoreCase))
                {
                    string reason = "工作区已切换，请在设置中重新登录原工作区";
                    store.MarkNeedsReauth(latest.AccountId, reason);
                    acc.NeedsReauth = true;
                    acc.ReauthReason = reason;
                    acc.AccessToken = null;
                    acc.TokenExpiresUtcTicks = 0;
                    return reason;
                }

                latest.AccessToken = newAccess;
                long expiresIn = JsonHelper.GetLong(root, "expires_in");
                DateTime newExp = CodexAccountStore.ParseJwtExpUtc(newAccess);
                if (expiresIn > 0 && newExp <= DateTime.UtcNow.AddMinutes(5))
                {
                    newExp = DateTime.UtcNow.AddSeconds(expiresIn);
                }
                latest.TokenExpiresUtcTicks = newExp.Ticks;
                latest.LastRefreshIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

                string newRefresh = JsonHelper.GetString(root, "refresh_token");
                if (!string.IsNullOrEmpty(newRefresh)) latest.RefreshToken = newRefresh.Trim();
                if (!string.IsNullOrEmpty(newId))
                {
                    latest.IdToken = newId;
                    if (string.IsNullOrEmpty(latest.ChatGptAccountId))
                        latest.ChatGptAccountId = CodexAccountStore.ExtractChatGptAccountId(newId);
                }
                if (string.IsNullOrEmpty(latest.ChatGptAccountId))
                    latest.ChatGptAccountId = refreshedWs;

                latest.NeedsReauth = false;
                latest.ReauthReason = null;
                latest.LastAuthFailureUtcTicks = 0;

                // 持久化 + 同步同用户副本 + 同步活跃磁盘 auth.json
                store.AddOrUpdateAccount(latest);
                store.ShareRotatedRefreshToken(latest, usedRefresh);
                store.SyncLiveAuthAfterRefresh(latest, usedRefresh);
                CopyFields(acc, latest);
                return null;
            }
        }

        private static string DoRefreshPost(string refreshToken, out string body, out int status)
        {
            string form =
                "grant_type=refresh_token" +
                "&refresh_token=" + Uri.EscapeDataString(refreshToken) +
                "&client_id=" + Uri.EscapeDataString(ClientId) +
                "&scope=" + Uri.EscapeDataString("openid profile email");
            lock (GlobalRefreshNetworkLock)
            {
                string err = PostForm(TokenEndpoint, form, out body, out status);
                // 每次联网刷新后额外间隔 400ms，避免连续刷新触发频控
                try { Thread.Sleep(400); } catch { }
                return err;
            }
        }

        public static bool ReceiveLoopbackCallback(int port, string expectedState, Action onListening, ManualResetEvent cancelEvent, int timeoutSeconds, out string authCode, out string error)
        {
            authCode = null;
            error = null;
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
            }
            catch (Exception ex)
            {
                error = "无法监听 127.0.0.1:" + port + "（可能正有其他 Codex 登录在进行）：" + ex.Message;
                return false;
            }

            try
            {
                if (onListening != null) onListening();
                DateTime deadline = DateTime.Now.AddSeconds(timeoutSeconds);
                while (DateTime.Now < deadline)
                {
                    if (cancelEvent != null && cancelEvent.WaitOne(0))
                    {
                        error = "已取消登录";
                        return false;
                    }
                    if (!listener.Pending())
                    {
                        Thread.Sleep(100);
                        continue;
                    }

                    using (TcpClient client = listener.AcceptTcpClient())
                    {
                        client.ReceiveTimeout = 5000;
                        client.SendTimeout = 5000;
                        NetworkStream stream = client.GetStream();
                        string reqLine = ReadHttpRequestLine(stream);
                        if (string.IsNullOrEmpty(reqLine))
                        {
                            WriteTcpHtml(stream, 400, "Bad Request", "<html><meta charset='utf-8'><body><h3>无效请求。</h3></body></html>");
                            continue;
                        }

                        string[] parts = reqLine.Split(' ');
                        string target = parts.Length >= 2 ? parts[1] : "/";
                        int qIdx = target.IndexOf('?');
                        string path = qIdx >= 0 ? target.Substring(0, qIdx) : target;
                        string query = qIdx >= 0 ? target.Substring(qIdx + 1) : "";

                        if (!string.Equals(path, "/auth/callback", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(path, "/auth/callback/", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteTcpHtml(stream, 404, "Not Found", "<html><meta charset='utf-8'><body><h3>未找到回调路径。</h3></body></html>");
                            continue;
                        }

                        Dictionary<string, string> qs = ParseQueryString(query);
                        string qState, qCode, qErr;
                        qs.TryGetValue("state", out qState);
                        qs.TryGetValue("code", out qCode);
                        qs.TryGetValue("error", out qErr);

                        if (qState != expectedState)
                        {
                            WriteTcpHtml(stream, 400, "Bad Request", "<html><meta charset='utf-8'><body><h3>授权参数无效，请关闭此页并重试。</h3></body></html>");
                            continue;
                        }
                        if (!string.IsNullOrEmpty(qErr))
                        {
                            WriteTcpHtml(stream, 200, "OK", "<html><meta charset='utf-8'><body><h3>授权被拒绝，请返回看板重试。</h3></body></html>");
                            error = "浏览器授权被拒绝：" + qErr;
                            return false;
                        }
                        if (!string.IsNullOrEmpty(qCode))
                        {
                            authCode = qCode;
                            WriteTcpHtml(stream, 200, "OK", "<html><meta charset='utf-8'><body><h3>授权成功！请关闭此窗口并返回 CodexQuotaAutopilot。</h3></body></html>");
                            return true;
                        }
                        WriteTcpHtml(stream, 400, "Bad Request", "<html><meta charset='utf-8'><body><h3>缺少授权码。</h3></body></html>");
                    }
                }
                error = "等待浏览器授权超时。";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        private static string ReadHttpRequestLine(NetworkStream stream)
        {
            byte[] buf = new byte[8192];
            int total = 0;
            while (total < buf.Length)
            {
                int n = stream.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
                string s = Encoding.ASCII.GetString(buf, 0, total);
                int nl = s.IndexOf("\r\n", StringComparison.Ordinal);
                if (nl >= 0) return s.Substring(0, nl);
                nl = s.IndexOf('\n');
                if (nl >= 0) return s.Substring(0, nl);
            }
            return null;
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query)) return map;
            foreach (string pair in query.Split('&'))
            {
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                string k = eq >= 0 ? pair.Substring(0, eq) : pair;
                string v = eq >= 0 ? pair.Substring(eq + 1) : "";
                k = Uri.UnescapeDataString(k.Replace('+', ' '));
                v = Uri.UnescapeDataString(v.Replace('+', ' '));
                map[k] = v;
            }
            return map;
        }

        private static void WriteTcpHtml(NetworkStream stream, int code, string reason, string html)
        {
            try
            {
                byte[] body = Encoding.UTF8.GetBytes(html);
                string header =
                    "HTTP/1.1 " + code + " " + reason + "\r\n" +
                    "Content-Type: text/html; charset=utf-8\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Connection: close\r\n" +
                    "Content-Length: " + body.Length + "\r\n\r\n";
                byte[] hb = Encoding.ASCII.GetBytes(header);
                stream.Write(hb, 0, hb.Length);
                stream.Write(body, 0, body.Length);
                stream.Flush();
            }
            catch { }
        }

        public static StoredAccount LoginWithBrowser(Action<string> onStatus, ManualResetEvent cancelEvent, out string error)
        {
            error = null;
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

            string authCode;
            bool ok = ReceiveLoopbackCallback(
                1455,
                state,
                delegate
                {
                    if (onStatus != null) onStatus("正在打开浏览器进行 OpenAI 授权…");
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                },
                cancelEvent,
                300,
                out authCode,
                out error);
            if (!ok) return null;

            try
            {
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
                acc.RefreshToken = refresh.Trim();
                acc.IdToken = idToken;
                acc.Plan = CodexAccountStore.ExtractPlanLabel(idToken);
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
                req.UserAgent = CliUserAgent;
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
        private static readonly object StateLock = new object();
        private static readonly Dictionary<string, DateTime> BackoffUntilUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> BackoffLevel = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, AccountData> LastGoodCache = new Dictionary<string, AccountData>(StringComparer.OrdinalIgnoreCase);

        static CodexQuotaClient()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        }

        public static ReadResult FetchAll(CodexAccountStore store, bool isManualRefresh)
        {
            ReadResult result = new ReadResult();
            bool ccSwitchRunning = CodexAccountStore.IsCcSwitchRunning();
            bool allowNetworkRefresh = !ccSwitchRunning;
            if (ccSwitchRunning)
            {
                result.Warning = "检测到 CC Switch 正在运行，已暂停自动刷新令牌以防冲突失效，请关闭 CC Switch。";
            }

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

            // 限制最大并发为 2，且账号间错峰 350ms，避免瞬间并发请求触发风控/429
            SemaphoreSlim gate = new SemaphoreSlim(2, 2);
            List<Thread> threads = new List<Thread>(stored.Count);
            for (int i = 0; i < stored.Count; i++)
            {
                int idx = i;
                StoredAccount acc = stored[i];
                Thread t = new Thread(delegate()
                {
                    gate.Wait();
                    try
                    {
                        if (idx >= 2) Thread.Sleep(350);
                        bool isCur = CodexAccountStore.MatchesAccount(acc, liveEmail, liveWs);
                        AccountData data = FetchOne(store, acc, isCur, allowNetworkRefresh, isManualRefresh);
                        data.IsCurrent = isCur;
                        items[idx] = data;
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }

            foreach (Thread t in threads)
            {
                try { t.Join(35000); } catch { }
            }
            gate.Dispose();

            // 合并本地会话日志中的最新 rate_limits 给当前活跃账号
            TierData localFh, localWk;
            string localPlan;
            bool hasLocalRl = CodexSessionStats.TryReadLatestActiveRateLimits(out localFh, out localWk, out localPlan);

            for (int i = 0; i < stored.Count; i++)
            {
                AccountData data = items[i];
                if (data == null)
                {
                    data = new AccountData
                    {
                        AccountId = stored[i].AccountId,
                        ChatGptAccountId = stored[i].ChatGptAccountId,
                        Email = stored[i].Email,
                        Plan = stored[i].Plan,
                        Error = "查询超时",
                        IsCurrent = CodexAccountStore.MatchesAccount(stored[i], liveEmail, liveWs)
                    };
                }
                if (data.IsCurrent && hasLocalRl)
                {
                    if ((data.FiveHour == null || !data.FiveHour.HasData) && localFh != null)
                        data.FiveHour = localFh;
                    if ((data.Weekly == null || !data.Weekly.HasData) && localWk != null)
                        data.Weekly = localWk;
                    if (string.IsNullOrEmpty(data.Plan) && !string.IsNullOrEmpty(localPlan))
                        data.Plan = localPlan;
                }
                result.Accounts.Add(data);
                if ((data.FiveHour != null && data.FiveHour.HasData) || (data.Weekly != null && data.Weekly.HasData))
                    result.HasQuota = true;
            }
            return result;
        }

        private static AccountData FetchOne(CodexAccountStore store, StoredAccount acc, bool isCurrent, bool allowNetworkRefresh, bool isManualRefresh)
        {
            string key = acc.AccountId ?? acc.Email ?? "";
            AccountData data = new AccountData
            {
                AccountId = acc.AccountId,
                ChatGptAccountId = acc.ChatGptAccountId,
                Email = acc.Email,
                Plan = acc.Plan,
                NeedsReauth = acc.NeedsReauth
            };

            // 已被标记失效的账号直接跳过网络请求，避免反复撞 401 触发风控
            if (acc.NeedsReauth)
            {
                data.Error = acc.ReauthReason ?? "登录已失效，请在设置中重新登录";
                return data;
            }

            // 退避检查（429 / 5xx / 非活跃账号刷新失败冷却）
            DateTime backoffUntil;
            lock (StateLock)
            {
                if (!isManualRefresh && BackoffUntilUtc.TryGetValue(key, out backoffUntil) && DateTime.UtcNow < backoffUntil)
                {
                    AccountData cached;
                    if (LastGoodCache.TryGetValue(key, out cached))
                    {
                        return CloneData(cached);
                    }
                    int remainMin = Math.Max(1, (int)Math.Ceiling((backoffUntil - DateTime.UtcNow).TotalMinutes));
                    data.Error = "退避等待中（约 " + remainMin + " 分钟后重试）";
                    return data;
                }
            }

            string tokenErr = CodexOAuthClient.EnsureFreshAccessToken(store, acc, false, allowNetworkRefresh);
            if (acc.NeedsReauth)
            {
                data.NeedsReauth = true;
                data.Error = tokenErr ?? "登录已失效，请在设置中重新登录";
                return data;
            }
            if (string.IsNullOrEmpty(acc.AccessToken))
            {
                data.Error = tokenErr ?? "缺少令牌";
                return data;
            }

            string body;
            int status;
            string reqErr = GetUsage(acc.AccessToken, acc.ChatGptAccountId, out body, out status);
            if (status == 401 && allowNetworkRefresh && !string.IsNullOrEmpty(acc.RefreshToken))
            {
                tokenErr = CodexOAuthClient.EnsureFreshAccessToken(store, acc, true, true);
                if (tokenErr == null && !acc.NeedsReauth && !string.IsNullOrEmpty(acc.AccessToken))
                {
                    reqErr = GetUsage(acc.AccessToken, acc.ChatGptAccountId, out body, out status);
                }
                else if (acc.NeedsReauth)
                {
                    data.NeedsReauth = true;
                    data.Error = tokenErr ?? "登录已失效，请在设置中重新登录";
                    return data;
                }
                else if (!isCurrent)
                {
                    SetBackoff(key, TimeSpan.FromHours(6));
                    data.Error = tokenErr ?? "令牌刷新失败，6 小时后重试";
                    return data;
                }
            }

            if (reqErr != null)
            {
                data.Error = reqErr;
                return data;
            }
            if (status == 429)
            {
                TimeSpan wait = BumpBackoff(key);
                data.Error = "请求过于频繁 (429)，已退避 " + (int)wait.TotalMinutes + " 分钟";
                return data;
            }
            if (status >= 500)
            {
                TimeSpan wait = BumpBackoff(key);
                data.Error = "服务暂不可用 (HTTP " + status + ")，退避 " + (int)wait.TotalMinutes + " 分钟";
                return data;
            }
            if (status == 401 || status == 403)
            {
                data.Error = allowNetworkRefresh
                    ? ("接口返回 HTTP " + status + "，请在设置中重新登录")
                    : "检测到 CC Switch 正在运行，已跳过刷新";
                if (allowNetworkRefresh && !isCurrent) SetBackoff(key, TimeSpan.FromHours(6));
                return data;
            }
            if (status < 200 || status >= 300)
            {
                data.Error = "接口返回 HTTP " + status;
                return data;
            }

            ClearBackoff(key);
            ParseUsageResponse(body, data);
            if (!string.IsNullOrEmpty(data.Plan) && data.Plan != acc.Plan)
            {
                acc.Plan = data.Plan;
                store.AddOrUpdateAccount(acc);
            }
            lock (StateLock)
            {
                LastGoodCache[key] = CloneData(data);
            }
            return data;
        }

        private static TimeSpan BumpBackoff(string key)
        {
            lock (StateLock)
            {
                int lvl = 0;
                BackoffLevel.TryGetValue(key, out lvl);
                lvl = Math.Min(lvl + 1, 3);
                BackoffLevel[key] = lvl;
                int minutes = lvl == 1 ? 5 : (lvl == 2 ? 15 : 30);
                TimeSpan span = TimeSpan.FromMinutes(minutes);
                BackoffUntilUtc[key] = DateTime.UtcNow.Add(span);
                return span;
            }
        }

        private static void SetBackoff(string key, TimeSpan span)
        {
            lock (StateLock)
            {
                BackoffUntilUtc[key] = DateTime.UtcNow.Add(span);
            }
        }

        public static void ClearAccountState(string accountId)
        {
            if (string.IsNullOrEmpty(accountId)) return;
            lock (StateLock)
            {
                BackoffUntilUtc.Remove(accountId);
                BackoffLevel.Remove(accountId);
                LastGoodCache.Remove(accountId);
            }
        }

        private static void ClearBackoff(string key)
        {
            lock (StateLock)
            {
                BackoffUntilUtc.Remove(key);
                BackoffLevel.Remove(key);
            }
        }

        private static AccountData CloneData(AccountData src)
        {
            return new AccountData
            {
                AccountId = src.AccountId,
                ChatGptAccountId = src.ChatGptAccountId,
                Email = src.Email,
                Plan = src.Plan,
                IsCurrent = src.IsCurrent,
                NeedsReauth = src.NeedsReauth,
                Error = src.Error,
                FiveHour = src.FiveHour == null ? new TierData() : new TierData
                {
                    HasData = src.FiveHour.HasData,
                    Exhausted = src.FiveHour.Exhausted,
                    Used = src.FiveHour.Used,
                    Remaining = src.FiveHour.Remaining,
                    ResetAt = src.FiveHour.ResetAt
                },
                Weekly = src.Weekly == null ? new TierData() : new TierData
                {
                    HasData = src.Weekly.HasData,
                    Exhausted = src.Weekly.Exhausted,
                    Used = src.Weekly.Used,
                    Remaining = src.Weekly.Remaining,
                    ResetAt = src.Weekly.ResetAt
                }
            };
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
                req.UserAgent = CodexOAuthClient.CliUserAgent;
                req.Accept = "application/json";
                req.Headers["Authorization"] = "Bearer " + accessToken;
                req.Headers["OpenAI-Beta"] = "codex-1";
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

            if (!data.FiveHour.HasData && primary != null && JsonHelper.GetLong(primary, "limit_window_seconds") == 0)
                data.FiveHour = ParseWindow(primary, nowUnix);
            if (!data.Weekly.HasData && secondary != null && JsonHelper.GetLong(secondary, "limit_window_seconds") == 0)
                data.Weekly = ParseWindow(secondary, nowUnix);

            if (data.Weekly.HasData && (data.Weekly.Used >= 99.9 || data.Weekly.Remaining <= 0.1))
                data.Weekly.Exhausted = true;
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
            if (string.Equals(data.Plan, "Free", StringComparison.OrdinalIgnoreCase))
            {
                data.FiveHour.Exhausted = true;
                if (string.IsNullOrEmpty(data.Error))
                    data.Error = "免费账号（无额度）";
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

        public static string MapPlanLabel(string planType)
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
