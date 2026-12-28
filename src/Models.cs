using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml;

namespace CodexQuotaAutopilot
{
    internal class TierData
    {
        public bool HasData;
        public bool Exhausted;
        public double Used;
        public double Remaining;
        public DateTime? ResetAt;
    }

    internal class AccountData
    {
        public string AccountId;
        public string ChatGptAccountId;
        public string Email;
        public string Plan;
        public string ProxyUrl;
        public bool IsCurrent;
        public bool NeedsReauth;
        public TierData FiveHour = new TierData();
        public TierData Weekly = new TierData();
        public string Error;
    }

    internal class StoredAccount
    {
        public string AccountId { get; set; }
        public string ChatGptAccountId { get; set; }
        public string Email { get; set; }
        public string AccessToken { get; set; }
        public string RefreshToken { get; set; }
        public string IdToken { get; set; }
        public long TokenExpiresUtcTicks { get; set; }
        public string LastRefreshIso { get; set; }
        public long AuthenticatedAtUnix { get; set; }
        public string Plan { get; set; }
        public string ProxyUrl { get; set; }
        public bool NeedsReauth { get; set; }
        public string ReauthReason { get; set; }
        public long LastAuthFailureUtcTicks { get; set; }
    }

    internal class ReadResult
    {
        public List<AccountData> Accounts = new List<AccountData>();
        public string Error;
        public string Warning;
        public bool HasQuota;
    }

    internal class UsageStats
    {
        public bool Ok;
        public long Requests;
        public double CostUsd;
        public double CostCny;
        public long RealTokens;
        public double CacheHitRate;
        public string Error;
    }

    internal static class JsonHelper
    {
        public static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 8 * 1024 * 1024;
            return ser;
        }

        public static Dictionary<string, object> ParseObject(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return CreateSerializer().Deserialize<Dictionary<string, object>>(json);
            }
            catch
            {
                return null;
            }
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static string GetString(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return null;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static long GetLong(Dictionary<string, object> d, string key)
        {
            if (d == null) return 0;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        public static double GetDouble(Dictionary<string, object> d, string key)
        {
            if (d == null) return 0;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        public static bool GetBool(Dictionary<string, object> d, string key)
        {
            if (d == null) return false;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            bool b;
            if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out b)) return b;
            return false;
        }

        public static bool HasKey(Dictionary<string, object> d, string key)
        {
            return d != null && d.ContainsKey(key) && d[key] != null;
        }

        public static Dictionary<string, object> DecodeJwtPayload(string jwt)
        {
            try
            {
                if (string.IsNullOrEmpty(jwt)) return null;
                string[] parts = jwt.Split('.');
                if (parts.Length < 2) return null;
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                return ParseObject(json);
            }
            catch
            {
                return null;
            }
        }

        public static string StripJsonComments(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            int i = 0;
            int n = text.Length;
            bool inString = false;
            bool escaped = false;
            while (i < n)
            {
                char ch = text[i];
                if (inString)
                {
                    sb.Append(ch);
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    i++;
                    continue;
                }
                if (ch == '"')
                {
                    inString = true;
                    sb.Append(ch);
                    i++;
                    continue;
                }
                if (ch == '/' && i + 1 < n && text[i + 1] == '/')
                {
                    i += 2;
                    while (i < n && text[i] != '\r' && text[i] != '\n') i++;
                    continue;
                }
                if (ch == '/' && i + 1 < n && text[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < n && !(text[i] == '*' && text[i + 1] == '/')) i++;
                    i += 2;
                    continue;
                }
                sb.Append(ch);
                i++;
            }
            return sb.ToString();
        }
    }

    internal static class AppPaths
    {
        public static string BaseDir
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        private static bool legacyMigrated;

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexQuotaAutopilot");
                try { Directory.CreateDirectory(dir); } catch { }
                if (!legacyMigrated)
                {
                    legacyMigrated = true;
                    try
                    {
                        string oldDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CCQuotaWidget");
                        if (Directory.Exists(oldDir))
                        {
                            string[] files = new string[] { "accounts.dat", "config.xml", "cooldown.json" };
                            foreach (string f in files)
                            {
                                string src = Path.Combine(oldDir, f);
                                string dst = Path.Combine(dir, f);
                                if (File.Exists(src) && !File.Exists(dst))
                                {
                                    File.Copy(src, dst, false);
                                }
                            }
                        }
                    }
                    catch { }
                }
                return dir;
            }
        }

        public static string AccountHomesDir
        {
            get
            {
                string dir = Path.Combine(DataDir, "homes");
                try { Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        public static string GetAccountHomeDir(string accountId, string customHomesRoot)
        {
            string root = !string.IsNullOrEmpty(customHomesRoot) ? customHomesRoot : AccountHomesDir;
            string safe = SanitizeDirSegment(accountId);
            string dir = Path.Combine(root, safe);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string SanitizeDirSegment(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "default";
            StringBuilder sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            string s = sb.ToString();
            return s.Length > 0 ? s : "default";
        }

        public static string CodexDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"); }
        }

        public static string CodexAuthPath
        {
            get { return Path.Combine(CodexDir, "auth.json"); }
        }

        public static string AutoConfigPath
        {
            get { return Path.Combine(BaseDir, "config.json"); }
        }
    }

    internal sealed class WidgetConfig
    {
        public Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool SoundEnabled = true;
        public string SoundFile = "";
        public bool HideEmail = false;
        public bool AutoContinue = false;
        public string ActiveAccountId = "";

        private static string FilePath
        {
            get { return Path.Combine(AppPaths.DataDir, "config.xml"); }
        }

        public string AliasFor(string email)
        {
            string a;
            if (!string.IsNullOrEmpty(email) && Aliases.TryGetValue(email, out a)) return a;
            return null;
        }

        public string DisplayName(string email)
        {
            string a = AliasFor(email);
            if (!string.IsNullOrEmpty(a)) return a;
            if (HideEmail) return MaskEmail(email);
            return email ?? "未知账号";
        }

        public static string MaskEmail(string email)
        {
            if (string.IsNullOrEmpty(email)) return "***";
            int at = email.IndexOf('@');
            if (at <= 0) return "***";
            string local = email.Substring(0, at);
            string domain = email.Substring(at);
            if (local.Length <= 1) return local + "***" + domain;
            return local.Substring(0, Math.Min(2, local.Length)) + "***" + domain;
        }

        public static WidgetConfig Load()
        {
            WidgetConfig cfg = new WidgetConfig();
            try
            {
                if (File.Exists(FilePath))
                {
                    XmlDocument doc = new XmlDocument();
                    doc.Load(FilePath);
                    XmlElement root = doc.DocumentElement;
                    if (root != null)
                    {
                        cfg.SoundEnabled = root.GetAttribute("sound") != "0";
                        cfg.SoundFile = root.GetAttribute("soundFile") ?? "";
                        cfg.HideEmail = root.GetAttribute("hideEmail") == "1";
                        cfg.AutoContinue = root.GetAttribute("autoContinue") == "1";
                        cfg.ActiveAccountId = root.GetAttribute("activeAccountId") ?? "";
                        foreach (XmlNode n in root.ChildNodes)
                        {
                            XmlElement el = n as XmlElement;
                            if (el == null || el.Name != "alias") continue;
                            string email = (el.GetAttribute("email") ?? "").Trim();
                            string alias = (el.InnerText ?? "").Trim();
                            if (email.Length > 0 && alias.Length > 0) cfg.Aliases[email] = alias;
                        }
                    }
                }
                else
                {
                    cfg.Save();
                }
            }
            catch
            {
            }
            return cfg;
        }

        public void Save()
        {
            try
            {
                XmlDocument doc = new XmlDocument();
                XmlElement root = doc.CreateElement("config");
                root.SetAttribute("sound", SoundEnabled ? "1" : "0");
                root.SetAttribute("soundFile", SoundFile ?? "");
                root.SetAttribute("hideEmail", HideEmail ? "1" : "0");
                root.SetAttribute("autoContinue", AutoContinue ? "1" : "0");
                root.SetAttribute("activeAccountId", ActiveAccountId ?? "");
                doc.AppendChild(root);
                foreach (KeyValuePair<string, string> kv in Aliases)
                {
                    XmlElement el = doc.CreateElement("alias");
                    el.SetAttribute("email", kv.Key);
                    el.InnerText = kv.Value;
                    root.AppendChild(el);
                }
                XmlWriterSettings settings = new XmlWriterSettings();
                settings.Indent = true;
                settings.Encoding = new UTF8Encoding(false);
                using (XmlWriter w = XmlWriter.Create(FilePath, settings))
                {
                    doc.Save(w);
                }
            }
            catch
            {
            }
        }
    }

    internal sealed class AutoConfig
    {
        public string WorkingDir = "";
        public string ContinueFile = "continue.txt";
        public string CodexCliPath = "";
        public string Model = "";
        public string ReasoningEffort = "";
        public bool FullAccess = true;
        public bool SkipGitRepoCheck = true;
        public bool ResumeSameAccountSession = true;
        public string DefaultProxyUrl = "";
        public int TurnIntervalSec = 15;
        public int WaitBeforeSwitchSec = 30;
        public int ExhaustedCooldownSec = 600;

        public string ContinueFilePath
        {
            get
            {
                string raw = Environment.ExpandEnvironmentVariables(string.IsNullOrEmpty(ContinueFile) ? "continue.txt" : ContinueFile);
                if (Path.IsPathRooted(raw)) return raw;
                return Path.GetFullPath(Path.Combine(AppPaths.BaseDir, raw));
            }
        }

        public static void EnsureDefaultFiles()
        {
            try
            {
                if (!File.Exists(AppPaths.AutoConfigPath))
                {
                    string exampleCfg = Path.Combine(AppPaths.BaseDir, "config.example.json");
                    if (File.Exists(exampleCfg))
                    {
                        File.Copy(exampleCfg, AppPaths.AutoConfigPath, false);
                    }
                    else
                    {
                        new AutoConfig().Save();
                    }
                }
                string contPath = Path.Combine(AppPaths.BaseDir, "continue.txt");
                if (!File.Exists(contPath))
                {
                    string exampleCont = Path.Combine(AppPaths.BaseDir, "continue.example.txt");
                    if (File.Exists(exampleCont))
                    {
                        File.Copy(exampleCont, contPath, false);
                    }
                    else
                    {
                        File.WriteAllText(contPath, "继续\r\n", new UTF8Encoding(false));
                    }
                }
            }
            catch
            {
            }
        }

        public static AutoConfig Load()
        {
            EnsureDefaultFiles();
            AutoConfig cfg = new AutoConfig();
            try
            {
                string path = AppPaths.AutoConfigPath;
                if (!File.Exists(path)) return cfg;
                string raw = File.ReadAllText(path, Encoding.UTF8);
                Dictionary<string, object> d = JsonHelper.ParseObject(JsonHelper.StripJsonComments(raw));
                if (d == null) return cfg;
                string s;
                s = JsonHelper.GetString(d, "working_dir");
                if (s != null) cfg.WorkingDir = s.Trim();
                s = JsonHelper.GetString(d, "continue_file");
                if (!string.IsNullOrEmpty(s)) cfg.ContinueFile = s.Trim();
                s = JsonHelper.GetString(d, "codex_cli_path");
                if (s != null) cfg.CodexCliPath = s.Trim();
                s = JsonHelper.GetString(d, "model");
                if (s != null) cfg.Model = s.Trim();
                s = JsonHelper.GetString(d, "reasoning_effort");
                if (s != null) cfg.ReasoningEffort = s.Trim();
                s = JsonHelper.GetString(d, "proxy_url");
                if (s != null) cfg.DefaultProxyUrl = s.Trim();
                if (JsonHelper.HasKey(d, "full_access"))
                    cfg.FullAccess = JsonHelper.GetBool(d, "full_access");
                if (JsonHelper.HasKey(d, "skip_git_repo_check"))
                    cfg.SkipGitRepoCheck = JsonHelper.GetBool(d, "skip_git_repo_check");
                if (JsonHelper.HasKey(d, "resume_same_account_session"))
                    cfg.ResumeSameAccountSession = JsonHelper.GetBool(d, "resume_same_account_session");
                if (JsonHelper.HasKey(d, "turn_interval_sec"))
                    cfg.TurnIntervalSec = Math.Max(3, (int)JsonHelper.GetLong(d, "turn_interval_sec"));
                if (JsonHelper.HasKey(d, "wait_before_switch_sec"))
                    cfg.WaitBeforeSwitchSec = Math.Max(0, (int)JsonHelper.GetLong(d, "wait_before_switch_sec"));
                if (JsonHelper.HasKey(d, "exhausted_cooldown_sec"))
                    cfg.ExhaustedCooldownSec = Math.Max(0, (int)JsonHelper.GetLong(d, "exhausted_cooldown_sec"));
            }
            catch
            {
            }
            return cfg;
        }

        private static string EscapeJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        public void Save()
        {
            try
            {
                string json =
                    "// CodexQuotaAutopilot CLI 配置文件\r\n" +
                    "// 修改保存后，将看板顶部“自动”开关关闭再打开（或重启）即可生效；支持 // 与 /* */ 注释。\r\n" +
                    "{\r\n" +
                    "  // 目标开发项目根目录（通过 codex exec -C 传入）\r\n" +
                    "  \"working_dir\": \"" + EscapeJson(WorkingDir) + "\",\r\n\r\n" +
                    "  // 每轮发送给 Codex CLI 的续跑指令文件（实时读取，UTF-8 编码）\r\n" +
                    "  \"continue_file\": \"" + EscapeJson(ContinueFile) + "\",\r\n\r\n" +
                    "  // 可选：手动指定 codex.exe 路径；留空自动查找已安装的 codex-cli\r\n" +
                    "  \"codex_cli_path\": \"" + EscapeJson(CodexCliPath) + "\",\r\n\r\n" +
                    "  // 可选：指定模型（留空使用 Codex 默认模型）\r\n" +
                    "  \"model\": \"" + EscapeJson(Model) + "\",\r\n\r\n" +
                    "  // 可选：思考强度（留空/low/medium/high）\r\n" +
                    "  \"reasoning_effort\": \"" + EscapeJson(ReasoningEffort) + "\",\r\n\r\n" +
                    "  // 是否启用无审批完全访问（--dangerously-bypass-approvals-and-sandbox）\r\n" +
                    "  \"full_access\": " + (FullAccess ? "true" : "false") + ",\r\n\r\n" +
                    "  // 允许在非 Git 目录中运行（--skip-git-repo-check）\r\n" +
                    "  \"skip_git_repo_check\": " + (SkipGitRepoCheck ? "true" : "false") + ",\r\n\r\n" +
                    "  // 同一账号连续多轮时复用本账号自己的会话（切换账号时始终强制开新会话隔离）\r\n" +
                    "  \"resume_same_account_session\": " + (ResumeSameAccountSession ? "true" : "false") + ",\r\n\r\n" +
                    "  // 可选：全局默认代理（如 http://127.0.0.1:7890）；单账号可单独覆盖\r\n" +
                    "  \"proxy_url\": \"" + EscapeJson(DefaultProxyUrl) + "\",\r\n\r\n" +
                    "  // 每轮正常结束后等待多少秒再发下一轮\r\n" +
                    "  \"turn_interval_sec\": " + TurnIntervalSec + ",\r\n\r\n" +
                    "  // 判定 5 小时额度用完后等待多少秒再切换到下一个可用账号\r\n" +
                    "  \"wait_before_switch_sec\": " + WaitBeforeSwitchSec + ",\r\n\r\n" +
                    "  // 额度用完后的账号冷却秒数（600 秒 = 10 分钟）\r\n" +
                    "  \"exhausted_cooldown_sec\": " + ExhaustedCooldownSec + "\r\n" +
                    "}\r\n";
                File.WriteAllText(AppPaths.AutoConfigPath, json, new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        public string LoadContinueText(out string info)
        {
            string path = ContinueFilePath;
            try
            {
                if (File.Exists(path))
                {
                    DateTime mtime = File.GetLastWriteTime(path);
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    if (raw.Length > 0 && raw[0] == '\uFEFF') raw = raw.Substring(1);
                    string normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n").Trim('\n', '\r', ' ', '\t', '\u3000');
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        info = Path.GetFileName(path) + "（修改时间 " + mtime.ToString("yyyy-MM-dd HH:mm:ss") + "，" + normalized.Length + " 字，首行：" + Preview(normalized, 28) + "）";
                        return normalized;
                    }
                    info = Path.GetFileName(path) + " 为空，回退发送“继续”";
                }
                else
                {
                    info = "找不到 " + path + "，回退发送“继续”";
                }
            }
            catch (Exception ex)
            {
                info = "读取 " + path + " 失败（" + ex.Message + "），回退发送“继续”";
            }
            return "继续";
        }

        public static string Preview(string text, int limit)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int nl = text.IndexOf('\n');
            string first = (nl >= 0 ? text.Substring(0, nl) : text).Trim();
            if (first.Length > limit) return first.Substring(0, limit) + "…";
            return first;
        }
    }
}
