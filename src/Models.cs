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
        public string ContinueFile = "continue.txt";
        public string ConversationKeyword = "Codex";
        public string CodexProcess = "ChatGPT.exe";
        public int WaitBeforeSwitchSec = 60;
        public int WaitAfterSwitchSec = 60;
        public int ExhaustedCooldownSec = 600;
        public int PollIntervalSec = 5;
        public int BusyPauseSec = 600;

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
                        string defaultJson =
                            "// CodexQuotaAutopilot 配置文件\r\n" +
                            "// 修改保存后，将看板顶部“自动”开关关闭再打开（或重启看板）即可生效。\r\n" +
                            "// 支持 // 与 /* */ 注释。\r\n" +
                            "{\r\n" +
                            "  \"continue_file\": \"continue.txt\",\r\n" +
                            "  \"conversation_keyword\": \"Codex\",\r\n" +
                            "  \"codex_process\": \"ChatGPT.exe\",\r\n" +
                            "  \"wait_before_switch_sec\": 60,\r\n" +
                            "  \"wait_after_switch_sec\": 60,\r\n" +
                            "  \"exhausted_cooldown_sec\": 600,\r\n" +
                            "  \"poll_interval_sec\": 5,\r\n" +
                            "  \"busy_pause_sec\": 600\r\n" +
                            "}\r\n";
                        File.WriteAllText(AppPaths.AutoConfigPath, defaultJson, new UTF8Encoding(false));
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
                s = JsonHelper.GetString(d, "continue_file");
                if (!string.IsNullOrEmpty(s)) cfg.ContinueFile = s.Trim();
                s = JsonHelper.GetString(d, "conversation_keyword");
                if (!string.IsNullOrEmpty(s)) cfg.ConversationKeyword = s.Trim();
                s = JsonHelper.GetString(d, "codex_process");
                if (!string.IsNullOrEmpty(s)) cfg.CodexProcess = s.Trim();
                if (JsonHelper.HasKey(d, "wait_before_switch_sec"))
                    cfg.WaitBeforeSwitchSec = Math.Max(0, (int)JsonHelper.GetLong(d, "wait_before_switch_sec"));
                if (JsonHelper.HasKey(d, "wait_after_switch_sec"))
                    cfg.WaitAfterSwitchSec = Math.Max(0, (int)JsonHelper.GetLong(d, "wait_after_switch_sec"));
                if (JsonHelper.HasKey(d, "exhausted_cooldown_sec"))
                    cfg.ExhaustedCooldownSec = Math.Max(0, (int)JsonHelper.GetLong(d, "exhausted_cooldown_sec"));
                if (JsonHelper.HasKey(d, "poll_interval_sec"))
                    cfg.PollIntervalSec = Math.Max(1, (int)JsonHelper.GetLong(d, "poll_interval_sec"));
                if (JsonHelper.HasKey(d, "busy_pause_sec"))
                    cfg.BusyPauseSec = Math.Max(10, (int)JsonHelper.GetLong(d, "busy_pause_sec"));
            }
            catch
            {
            }
            return cfg;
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
