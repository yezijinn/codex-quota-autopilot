using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CodexQuotaAutopilot
{
    internal static class CodexSessionStats
    {
        // 固定折算规则：每百万 Token 折合人民币 ¥13.40，美元按固定倍率 6.68 换算
        private const double CnyPerMillionTokens = 13.40;
        private const double UsdToCnyRate = 6.68;

        private static List<string> CollectAllSessionRoots()
        {
            List<string> roots = new List<string>();
            string defaultSessions = Path.Combine(AppPaths.CodexDir, "sessions");
            if (Directory.Exists(defaultSessions)) roots.Add(defaultSessions);

            try
            {
                string homesRoot = AppPaths.AccountHomesDir;
                if (Directory.Exists(homesRoot))
                {
                    foreach (string homeDir in Directory.GetDirectories(homesRoot))
                    {
                        string s = Path.Combine(homeDir, "sessions");
                        if (Directory.Exists(s)) roots.Add(s);
                    }
                }
            }
            catch { }
            return roots;
        }

        public static UsageStats ReadToday()
        {
            UsageStats stats = new UsageStats();
            try
            {
                List<string> roots = CollectAllSessionRoots();
                if (roots.Count == 0)
                {
                    stats.Ok = true;
                    return stats;
                }

                DateTime todayLocal = DateTime.Today;
                DateTime todayUtc = DateTime.UtcNow.Date;
                DateTime yesterdayUtc = todayUtc.AddDays(-1);
                List<string> dirs = new List<string>();
                foreach (string root in roots)
                {
                    AddDateDir(dirs, root, todayLocal);
                    AddDateDir(dirs, root, todayUtc);
                    AddDateDir(dirs, root, yesterdayUtc);
                }

                HashSet<string> seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalFreshInput = 0;
                long totalCachedInput = 0;
                long totalCacheWrite = 0;
                long totalOutput = 0;
                long requests = 0;

                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    string[] files;
                    try { files = Directory.GetFiles(dir, "*.jsonl"); }
                    catch { continue; }
                    foreach (string file in files)
                    {
                        if (!seenFiles.Add(file)) continue;
                        ScanFile(file, todayLocal, ref totalFreshInput, ref totalCachedInput, ref totalCacheWrite, ref totalOutput, ref requests);
                    }
                }

                stats.Requests = requests;
                stats.RealTokens = totalFreshInput + totalCachedInput + totalCacheWrite + totalOutput;
                stats.CostCny = (stats.RealTokens / 1000000.0) * CnyPerMillionTokens;
                stats.CostUsd = stats.CostCny / UsdToCnyRate;
                long cacheable = totalFreshInput + totalCachedInput + totalCacheWrite;
                stats.CacheHitRate = cacheable > 0 ? (double)totalCachedInput / (double)cacheable : 0.0;
                stats.Ok = true;
            }
            catch (Exception ex)
            {
                stats.Error = ex.Message;
            }
            return stats;
        }

        private static void AddDateDir(List<string> dirs, string root, DateTime date)
        {
            string d = Path.Combine(root, date.Year.ToString("0000"), date.Month.ToString("00"), date.Day.ToString("00"));
            if (!dirs.Contains(d)) dirs.Add(d);
        }

        public static bool TryReadLatestRateLimitsForHome(string codexHomeDir, out TierData fiveHour, out TierData weekly, out string planLabel)
        {
            fiveHour = null;
            weekly = null;
            planLabel = null;
            if (string.IsNullOrEmpty(codexHomeDir)) return false;
            try
            {
                string sessionsRoot = Path.Combine(codexHomeDir, "sessions");
                if (!Directory.Exists(sessionsRoot)) return false;

                DateTime todayLocal = DateTime.Today;
                DateTime todayUtc = DateTime.UtcNow.Date;
                DateTime yesterdayUtc = todayUtc.AddDays(-1);
                List<string> dirs = new List<string>();
                AddDateDir(dirs, sessionsRoot, todayLocal);
                AddDateDir(dirs, sessionsRoot, todayUtc);
                AddDateDir(dirs, sessionsRoot, yesterdayUtc);

                List<FileInfo> files = new List<FileInfo>();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    string[] paths;
                    try { paths = Directory.GetFiles(dir, "*.jsonl"); }
                    catch { continue; }
                    foreach (string p in paths)
                    {
                        if (!seen.Add(p)) continue;
                        try { files.Add(new FileInfo(p)); } catch { }
                    }
                }
                if (files.Count == 0) return false;
                files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });

                long nowUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                int checkedCount = Math.Min(3, files.Count);
                for (int i = 0; i < checkedCount; i++)
                {
                    string lastRlLine = ReadLastRateLimitLine(files[i].FullName);
                    if (string.IsNullOrEmpty(lastRlLine)) continue;
                    Dictionary<string, object> obj = JsonHelper.ParseObject(lastRlLine);
                    Dictionary<string, object> payload = JsonHelper.GetDict(obj, "payload");
                    Dictionary<string, object> rl = JsonHelper.GetDict(payload, "rate_limits");
                    if (rl == null) continue;

                    string planType = JsonHelper.GetString(rl, "plan_type");
                    if (!string.IsNullOrEmpty(planType)) planLabel = CodexQuotaClient.MapPlanLabel(planType);

                    Dictionary<string, object> primary = JsonHelper.GetDict(rl, "primary");
                    Dictionary<string, object> secondary = JsonHelper.GetDict(rl, "secondary");
                    Dictionary<string, object>[] windows = new Dictionary<string, object>[] { primary, secondary };
                    TierData fh = null;
                    TierData wk = null;
                    foreach (Dictionary<string, object> w in windows)
                    {
                        if (w == null) continue;
                        long mins = JsonHelper.GetLong(w, "window_minutes");
                        TierData parsed = ParseSessionWindow(w, nowUnix);
                        if (!parsed.HasData) continue;
                        if (mins == 300 || (mins > 0 && mins <= 360)) fh = parsed;
                        else if (mins >= 8640 && mins <= 11520) wk = parsed;
                    }
                    if (fh != null || wk != null)
                    {
                        fiveHour = fh;
                        weekly = wk;
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool TryReadLatestActiveRateLimits(out TierData fiveHour, out TierData weekly, out string planLabel)
        {
            return TryReadLatestRateLimitsForHome(AppPaths.CodexDir, out fiveHour, out weekly, out planLabel);
        }

        private static string ReadLastRateLimitLine(string path)
        {
            string last = null;
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length > 524288)
                    {
                        fs.Seek(-524288, SeekOrigin.End);
                    }
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (line.IndexOf("\"rate_limits\"", StringComparison.Ordinal) >= 0
                                && line.IndexOf("\"token_count\"", StringComparison.Ordinal) >= 0)
                            {
                                last = line;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return last;
        }

        private static TierData ParseSessionWindow(Dictionary<string, object> w, long nowUnix)
        {
            TierData t = new TierData();
            long resetUnix = JsonHelper.GetLong(w, "resets_at");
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

        private static void ScanFile(
            string path,
            DateTime todayLocal,
            ref long totalFreshInput,
            ref long totalCachedInput,
            ref long totalCacheWrite,
            ref long totalOutput,
            ref long requests)
        {
            bool hasPrev = false;
            long prevInput = 0, prevCached = 0, prevWrite = 0, prevOutput = 0;

            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0) continue;

                        Dictionary<string, object> obj = JsonHelper.ParseObject(line);
                        if (obj == null) continue;
                        Dictionary<string, object> payload = JsonHelper.GetDict(obj, "payload");
                        Dictionary<string, object> info = JsonHelper.GetDict(payload, "info");
                        if (info == null) continue;

                        Dictionary<string, object> totalUsage = JsonHelper.GetDict(info, "total_token_usage");
                        Dictionary<string, object> lastUsage = JsonHelper.GetDict(info, "last_token_usage");

                        long dInput = 0, dCached = 0, dWrite = 0, dOutput = 0;
                        if (totalUsage != null)
                        {
                            long cIn = JsonHelper.GetLong(totalUsage, "input_tokens");
                            long cCa = JsonHelper.GetLong(totalUsage, "cached_input_tokens");
                            long cWr = JsonHelper.GetLong(totalUsage, "cache_write_input_tokens");
                            long cOu = JsonHelper.GetLong(totalUsage, "output_tokens");

                            if (!hasPrev)
                            {
                                hasPrev = true;
                                dInput = cIn;
                                dCached = cCa;
                                dWrite = cWr;
                                dOutput = cOu;
                            }
                            else if (cIn >= prevInput && cCa >= prevCached && cWr >= prevWrite && cOu >= prevOutput)
                            {
                                dInput = cIn - prevInput;
                                dCached = cCa - prevCached;
                                dWrite = cWr - prevWrite;
                                dOutput = cOu - prevOutput;
                            }
                            else if (lastUsage != null)
                            {
                                dInput = JsonHelper.GetLong(lastUsage, "input_tokens");
                                dCached = JsonHelper.GetLong(lastUsage, "cached_input_tokens");
                                dWrite = JsonHelper.GetLong(lastUsage, "cache_write_input_tokens");
                                dOutput = JsonHelper.GetLong(lastUsage, "output_tokens");
                            }
                            prevInput = cIn;
                            prevCached = cCa;
                            prevWrite = cWr;
                            prevOutput = cOu;
                        }
                        else if (lastUsage != null)
                        {
                            dInput = JsonHelper.GetLong(lastUsage, "input_tokens");
                            dCached = JsonHelper.GetLong(lastUsage, "cached_input_tokens");
                            dWrite = JsonHelper.GetLong(lastUsage, "cache_write_input_tokens");
                            dOutput = JsonHelper.GetLong(lastUsage, "output_tokens");
                        }

                        if (dInput == 0 && dCached == 0 && dWrite == 0 && dOutput == 0) continue;

                        string tsRaw = JsonHelper.GetString(obj, "timestamp");
                        DateTime eventUtc;
                        if (!DateTime.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out eventUtc))
                            continue;
                        if (eventUtc.ToLocalTime() < todayLocal) continue;

                        long fresh = Math.Max(0, dInput - dCached - dWrite);
                        totalFreshInput += fresh;
                        totalCachedInput += dCached;
                        totalCacheWrite += dWrite;
                        totalOutput += dOutput;
                        requests++;
                    }
                }
            }
            catch
            {
            }
        }
    }
}
